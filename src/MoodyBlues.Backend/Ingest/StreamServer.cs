using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Logging;
using MoodyBlues.Backend.Protocol;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Ingest;

/// <summary>
/// <c>GET /stream</c> with header <c>X-MoodyBlues-Stream-Token</c>: the Unity client's event
/// WebSocket (Unity Spec 2, 8).
///
/// The receive loop does as little as possible: it checks each message decodes (so garbage and
/// wrong protocol versions are refused at the door), appends the raw bytes to the session's
/// raw log, and re-arms the inactivity timer. No replay state is built here; that happens later
/// in the compile worker, so memory per connection is constant and a slow compile can never
/// back up a live connection.
/// </summary>
public sealed class StreamServer(
    ServerConfig config,
    StoragePaths paths,
    RawLogWriterRegistry writers,
    ActiveConnections connections,
    CompileWorkSignal compileSignal,
    IServiceScopeFactory scopeFactory)
{
    private static readonly TimeSpan ActivityWriteInterval = TimeSpan.FromSeconds(10);

    /// <summary>Header carrying the session's stream token (from the handshake) on the WebSocket upgrade.</summary>
    public const string TokenHeader = "X-MoodyBlues-Stream-Token";

    public static void Map(WebApplication app)
    {
        app.Map("/stream", async (HttpContext context, StreamServer server) => await server.HandleAsync(context))
            .RequireRateLimiting(RateLimits.Ingest);
    }

    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        string? token = context.Request.Headers[TokenHeader];
        if (string.IsNullOrEmpty(token) || token.Length > 128)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        Session? session;
        using (IServiceScope scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MoodyBluesDbContext>();
            string hash = Hashing.Sha256Hex(token);
            session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.StreamTokenHash == hash);
        }

        if (session is null || session.Status != SessionStatus.Recording)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Unknown or ended session; call POST /handshake first.");
            return;
        }

        // A paused project, a suspended owner, a full disk or a full account take no new connections (the handshake enforces the same).
        StreamCheck check = await CheckAsync(session.ProjectId, previous: null);
        if (check.Refusal is { } refusal)
        {
            context.Response.StatusCode = refusal.Status;
            await context.Response.WriteAsync(refusal.Message);
            return;
        }

        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
        await RunConnectionAsync(socket, session, check.Limits, context.RequestAborted);
    }

    private async Task RunConnectionAsync(WebSocket socket, Session session, EffectiveLimits limits, CancellationToken requestAborted)
    {
        Guid sessionId = session.Id;
        string rawLogFull = paths.SessionFull(session.RawLogPath);

        // Cancelled by scene deletion (ActiveConnections.Abort) or the server stopping.
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        using var inactivity = CancellationTokenSource.CreateLinkedTokenSource(abort.Token);
        using var sendLock = new SemaphoreSlim(1, 1);
        using var heartbeatStop = new CancellationTokenSource();

        RawLogWriter? writer = null;
        IDisposable? registration = null;
        Task heartbeat = Task.CompletedTask;
        uint connectionIndex = 0;
        bool opened = false;

        var decoder = new WireDecoder();
        var endDetector = new EndSessionDetector();
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();

        var closeReason = RawLogCloseReason.ClientClosed;
        long messages = 0, rejected = 0;
        DateTime lastActivityWrite = DateTime.UtcNow;

        try
        {
            // Everything acquired here is released in finally, whatever throws.
            registration = connections.Opened(sessionId, abort);

            // Re-checked now that the connection is registered: from here on nothing can seal the
            // session, so the plain raw log is still the file to append to. Without this, a
            // connection that passed the status check just before the session was sealed and
            // compiled would create a second plain log next to the compressed one.
            int index = await RecordConnectionOpenedAsync(sessionId);
            if (index < 0)
            {
                await CloseOutputAsync(socket, sendLock, WebSocketCloseStatus.PolicyViolation, "session ended");
                return;
            }

            connectionIndex = (uint)index;
            writer = writers.Acquire(rawLogFull);
            writer.AppendConnectionOpened(connectionIndex);
            opened = true;

            inactivity.CancelAfter(config.StreamInactivityTimeout);
            heartbeat = RunHeartbeatAsync(socket, sendLock, heartbeatStop.Token);

            while (socket.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                bool tooLarge = false;
                do
                {
                    result = await socket.ReceiveAsync(buffer, inactivity.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }

                    if (message.Length + result.Count > config.MaxStreamMessageBytes)
                    {
                        tooLarge = true;
                    }
                    else
                    {
                        message.Write(buffer, 0, result.Count);
                    }
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await CloseOutputAsync(socket, sendLock, WebSocketCloseStatus.NormalClosure, "closing");
                    break;
                }

                if (tooLarge)
                {
                    await CloseOutputAsync(socket, sendLock, WebSocketCloseStatus.MessageTooBig, "message too large");
                    closeReason = RawLogCloseReason.Error;
                    break;
                }

                if (result.MessageType != WebSocketMessageType.Binary)
                {
                    continue; // the protocol is binary-only; ignore anything else
                }

                var bytes = new ReadOnlyMemory<byte>(message.GetBuffer(), 0, (int)message.Length);
                try
                {
                    decoder.DecodeMessage(bytes.Span, endDetector);
                }
                catch (ProtocolException ex)
                {
                    rejected++;
                    if (!decoder.HasBegunSession)
                    {
                        // Wrong protocol version or not a MoodyBlues client: refuse the connection.
                        ConsoleLog.Warn($"Session {sessionId}: refusing connection: {ex.Message}");
                        await CloseOutputAsync(socket, sendLock, WebSocketCloseStatus.ProtocolError, Truncate(ex.Message));
                        closeReason = RawLogCloseReason.Error;
                        break;
                    }

                    // Only the first few are logged in full; a broken client can send thousands.
                    if (rejected <= 5)
                    {
                        ConsoleLog.Warn($"Session {sessionId}: rejected a {bytes.Length}-byte message: {ex.Message}");
                    }

                    writer.Append(RawLogRecordKind.RejectedMessage, bytes.Span, connectionIndex);
                    continue;
                }

                writer.Append(RawLogRecordKind.Message, bytes.Span, connectionIndex);
                messages++;
                inactivity.CancelAfter(config.StreamInactivityTimeout);

                if (QuotaExceeded(writer.Length, session.CreatedAtUtc, limits) is { } quotaMessage)
                {
                    ConsoleLog.Warn($"Session {sessionId}: {quotaMessage}; closing the connection.");
                    await CloseOutputAsync(socket, sendLock, WebSocketCloseStatus.PolicyViolation, quotaMessage);
                    closeReason = RawLogCloseReason.Error;
                    break;
                }

                if (DateTime.UtcNow - lastActivityWrite > ActivityWriteInterval)
                {
                    lastActivityWrite = DateTime.UtcNow;
                    await TouchAsync(sessionId, writer.Length, endedCleanly: false);

                    // Checked here, after the session's size is stored, and not per message: a recording
                    // that fills the account's storage or the disk is stopped within seconds, and a suspension
                    // or a changed limit applies to recordings already running.
                    StreamCheck recheck = await CheckAsync(session.ProjectId, limits);
                    limits = recheck.Limits;
                    if (recheck.Refusal is { } stop)
                    {
                        ConsoleLog.Warn($"Session {sessionId}: {stop.Message} Closing the connection.");
                        await CloseOutputAsync(socket, sendLock, WebSocketCloseStatus.PolicyViolation, Truncate(stop.Message));
                        closeReason = RawLogCloseReason.Error;
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            closeReason = abort.IsCancellationRequested ? RawLogCloseReason.ServerShutdown : RawLogCloseReason.InactivityTimeout;
        }
        catch (WebSocketException)
        {
            closeReason = RawLogCloseReason.Error; // peer vanished
        }
        catch (Exception ex)
        {
            closeReason = RawLogCloseReason.Error;
            ConsoleLog.Error($"Session {sessionId}: connection failed.", ex);
        }
        finally
        {
            heartbeatStop.Cancel();
            await heartbeat; // never throws; see RunHeartbeatAsync

            long size = 0;
            if (writer is not null)
            {
                try
                {
                    if (opened) writer.AppendConnectionClosed(closeReason, connectionIndex);
                    size = writer.Length;
                }
                catch (Exception ex)
                {
                    ConsoleLog.Error($"Session {sessionId}: could not write the connection-closed record.", ex);
                }
                finally
                {
                    writers.Release(rawLogFull);
                }
            }

            registration?.Dispose();

            if (opened)
            {
                await TouchAsync(sessionId, size, endDetector.Seen);
                if (endDetector.Seen)
                {
                    compileSignal.Signal.Notify();
                }
            }

            ConsoleLog.Info(
                $"Session {sessionId}: connection #{connectionIndex} closed ({closeReason}), " +
                $"{messages} message(s) stored, {rejected} rejected, endSession={endDetector.Seen}.");
        }
    }

    /// <summary>The outcome of <see cref="CheckAsync"/>: why the stream must stop (or null) and the owner's limits to apply.</summary>
    private sealed record StreamCheck((int Status, string Message)? Refusal, EffectiveLimits Limits);

    /// <summary>
    /// Why the project may not stream right now (recording paused, owner suspended, disk low, account storage full), or null,
    /// with the owner's effective limits. A failed lookup is not a refusal: a database hiccup must not cut a recording, and
    /// the limits of the last good lookup (or the defaults) stay in force.
    /// </summary>
    private async Task<StreamCheck> CheckAsync(Guid projectId, EffectiveLimits? previous)
    {
        EffectiveLimits limits = previous ?? Limits.Resolve(new AppSettings(), null);
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MoodyBluesDbContext>();
            var cache = scope.ServiceProvider.GetRequiredService<IMemoryCache>();

            var project = await db.Projects
                .Where(p => p.Id == projectId)
                .Select(p => new
                {
                    p.RecordingPaused,
                    p.UserId,
                    OwnerSuspended = db.Users.Any(u => u.Id == p.UserId && u.SuspendedAtUtc != null),
                })
                .FirstOrDefaultAsync();
            if (project is null)
            {
                return new StreamCheck(null, limits);
            }

            limits = await Limits.ForUserAsync(db, cache, project.UserId);

            if (project.OwnerSuspended)
            {
                return new StreamCheck((StatusCodes.Status403Forbidden, IngestAccess.AccountSuspendedMessage), limits);
            }

            if (DiskSpace.IsLow(config, limits.MinFreeDiskBytes))
            {
                return new StreamCheck((StatusCodes.Status507InsufficientStorage, DiskSpace.LowDiskMessage), limits);
            }

            if (project.RecordingPaused)
            {
                return new StreamCheck((StatusCodes.Status403Forbidden, HandshakeEndpoints.RecordingPausedMessage), limits);
            }

            if (limits.StorageBytes > 0 && await StorageQuota.UsedByUserAsync(db, project.UserId) >= limits.StorageBytes)
            {
                return new StreamCheck((StatusCodes.Status507InsufficientStorage, HandshakeEndpoints.StorageFullMessage), limits);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ConsoleLog.Error($"Project {projectId}: could not check its recording limits.", ex);
        }

        return new StreamCheck(null, limits);
    }

    /// <summary>The reason the session has to stop, or null while it is within its limits.</summary>
    private static string? QuotaExceeded(long rawLogBytes, DateTime sessionStartedUtc, EffectiveLimits limits)
    {
        if (limits.MaxSessionBytes > 0 && rawLogBytes >= limits.MaxSessionBytes)
        {
            return "session size limit reached";
        }

        return limits.MaxSessionMinutes > 0 && DateTime.UtcNow >= sessionStartedUtc + limits.MaxSessionDuration
            ? "session duration limit reached"
            : null;
    }

    /// <summary>The new connection's index, or -1 when the session is gone or no longer Recording.</summary>
    private async Task<int> RecordConnectionOpenedAsync(Guid sessionId)
    {
        using IServiceScope scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MoodyBluesDbContext>();
        Session? session = await db.Sessions.FindAsync(sessionId);
        if (session is null || session.Status != SessionStatus.Recording)
        {
            return -1;
        }

        int index = session.ConnectionCount;
        session.ConnectionCount++;
        session.LastActivityUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return index;
    }

    /// <summary>Updates activity and size; on a clean end, queues the session for compilation.</summary>
    private async Task TouchAsync(Guid sessionId, long rawLogSize, bool endedCleanly)
    {
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MoodyBluesDbContext>();
            Session? session = await db.Sessions.FindAsync(sessionId);
            if (session is null)
            {
                return;
            }

            session.LastActivityUtc = DateTime.UtcNow;
            session.RawLogSizeBytes = rawLogSize;
            if (endedCleanly && session.Status == SessionStatus.Recording && !connections.IsOpen(sessionId))
            {
                session.EndedCleanly = true;
                session.Status = SessionStatus.Queued;
                ConsoleLog.Info($"Session {sessionId}: ended cleanly, queued for compile.");
            }

            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            ConsoleLog.Error($"Session {sessionId}: could not update session row.", ex);
        }
    }

    private static string Truncate(string s) => s.Length <= 120 ? s : s[..120];

    /// <summary>
    /// Sends a one-byte KeepAlive (the same event the client sends) every
    /// <see cref="ServerConfig.StreamHeartbeatInterval"/> until the connection ends. Without it the
    /// origin side of the connection is silent, and Cloudflare in front of the backend resets
    /// such connections after about 60 s even while the client is streaming. The client discards
    /// whatever the server sends. Never throws.
    /// </summary>
    private async Task RunHeartbeatAsync(WebSocket socket, SemaphoreSlim sendLock, CancellationToken cancellationToken)
    {
        byte[] keepAlive = [(byte)EventType.KeepAlive];
        try
        {
            using var timer = new PeriodicTimer(config.StreamHeartbeatInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await sendLock.WaitAsync(cancellationToken);
                try
                {
                    if (socket.State != WebSocketState.Open)
                    {
                        return;
                    }

                    await socket.SendAsync(keepAlive, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);
                }
                finally
                {
                    sendLock.Release();
                }
            }
        }
        catch (OperationCanceledException) { /* connection ended */ }
        catch (WebSocketException) { /* peer vanished; the receive loop reports it */ }
        catch (ObjectDisposedException) { /* connection ended */ }
    }

    /// <summary>Close reply, serialized with the heartbeat's sends.</summary>
    private static async Task CloseOutputAsync(WebSocket socket, SemaphoreSlim sendLock, WebSocketCloseStatus status, string description)
    {
        await sendLock.WaitAsync();
        try
        {
            await socket.CloseOutputAsync(status, description, CancellationToken.None);
        }
        finally
        {
            sendLock.Release();
        }
    }

    /// <summary>Notices EndSession during validation-decode without keeping any other state.</summary>
    private sealed class EndSessionDetector : WireEventSinkBase
    {
        public bool Seen { get; private set; }

        public override void OnEndSession(in EndSessionInfo info) => Seen = true;
    }
}
