using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Logging;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Sessions;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Ingest;

/// <summary>
/// <c>POST /handshake</c>: a Unity client starting a play session. Creates (or, for a retried
/// handshake with the same client session id, reuses) the <see cref="Session"/> row, and tells
/// the client where to stream and whether the server lacks this scene revision. Needs the record key.
/// Everything a leaked record key could abuse is capped here: paused projects, a suspended owner, a full disk or
/// account storage, the number of concurrent and daily sessions, and the bytes recorded per day. The limits are the owning
/// account's (<see cref="Limits"/>), counted across all its projects.
/// </summary>
public static class HandshakeEndpoints
{
    public const string RecordingPausedMessage = "Recording is paused for this project.";

    public const string StorageFullMessage =
        "This account has reached its storage limit. Delete archived versions or old sessions in the dashboard.";

    public static void Map(WebApplication app)
    {
        app.MapPost("/handshake", HandleAsync).RequireRateLimiting(RateLimits.Ingest);
    }

    /// <summary>Public so tests can call it directly against an in-memory database.</summary>
    public static async Task<IResult> HandleAsync(HandshakeRequest request, HttpRequest httpRequest, MoodyBluesDbContext db, ServerConfig config, IMemoryCache cache)
    {
        if (IngestScenes.Validate(request.SceneId, request.SceneHash) is { } invalid)
        {
            return invalid;
        }

        if (!PathSegments.IsSafe(request.SessionId))
        {
            return Results.BadRequest("sessionId is required and may only contain letters, digits, '-' and '_'.");
        }

        (SessionMetadata.Cleaned? metadata, string? metadataError) = SessionMetadata.Clean(
            request.BuildVersion, request.Platform, request.UnityVersion, request.Label, request.Tags);
        if (metadataError is not null)
        {
            return Results.BadRequest(metadataError);
        }

        (IngestProject? project, IResult? denied) = await IngestAccess.ResolveAsync(db, httpRequest, ProjectKeyKind.Record);
        if (denied is not null)
        {
            return denied;
        }

        Guid projectId = project!.ProjectId;

        if (project.RecordingPaused)
        {
            return Results.Json(RecordingPausedMessage, statusCode: StatusCodes.Status403Forbidden);
        }

        EffectiveLimits limits = await Limits.ForUserAsync(db, cache, project.UserId);
        if (DiskSpace.IsLow(config, limits.MinFreeDiskBytes))
        {
            return Results.Problem(DiskSpace.LowDiskMessage, statusCode: StatusCodes.Status507InsufficientStorage);
        }

        AccountUsage usage = await ProjectUsage.ForUserAsync(db, project.UserId);
        if (limits.StorageBytes > 0 && usage.StorageBytes >= limits.StorageBytes)
        {
            return Results.Problem(StorageFullMessage, statusCode: StatusCodes.Status507InsufficientStorage);
        }

        // A retried handshake (same client run) reuses the session; a fresh token is issued and
        // the old one stops working, so only the latest token the client was given is valid.
        string token = StreamTokens.NewToken();
        Session? session = await db.Sessions.FirstOrDefaultAsync(s =>
            s.ProjectId == projectId && s.ClientSessionId == request.SessionId);

        if (session is null)
        {
            if (limits.MaxConcurrentRecordings > 0 && usage.RecordingSessions >= limits.MaxConcurrentRecordings)
            {
                return Results.Problem(
                    $"This account already has {limits.MaxConcurrentRecordings} recordings in progress.",
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (limits.MaxSessionsPerDay > 0 && usage.SessionsToday >= limits.MaxSessionsPerDay)
            {
                return Results.Problem(
                    $"This account has started {limits.MaxSessionsPerDay} sessions in the last 24 hours, its daily limit.",
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (limits.MaxRecordedBytesPerDay > 0 && usage.RecordedBytesToday >= limits.MaxRecordedBytesPerDay)
            {
                return Results.Problem(
                    "This account has recorded its daily data limit in the last 24 hours.",
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            var id = Guid.NewGuid();
            DateTime now = DateTime.UtcNow;
            session = new Session
            {
                Id = id,
                ProjectId = projectId,
                SceneId = request.SceneId,
                SceneHash = request.SceneHash,
                ClientSessionId = request.SessionId,
                StreamTokenHash = Hashing.Sha256Hex(token),
                Status = SessionStatus.Recording,
                CreatedAtUtc = now,
                LastActivityUtc = now,
                RawLogPath = Path.Combine(StoragePaths.SessionDir(projectId, id), StoragePaths.RawLogFile),
                BuildVersion = metadata!.BuildVersion,
                Platform = metadata.Platform,
                UnityVersion = metadata.UnityVersion,
                Label = metadata.Label,
                Tags = metadata.Tags,
            };
            db.Sessions.Add(session);
        }
        else if (session.Status != SessionStatus.Recording)
        {
            return Results.Conflict("This session has already ended. Start a new play session.");
        }
        else
        {
            session.StreamTokenHash = Hashing.Sha256Hex(token);
            session.LastActivityUtc = DateTime.UtcNow;
            // A retry carries the same run's metadata, possibly updated by the game since; only what is sent replaces what is stored.
            session.BuildVersion = metadata!.BuildVersion ?? session.BuildVersion;
            session.Platform = metadata.Platform ?? session.Platform;
            session.UnityVersion = metadata.UnityVersion ?? session.UnityVersion;
            session.Label = metadata.Label ?? session.Label;
            if (metadata.Tags.Length > 0)
            {
                session.Tags = metadata.Tags;
            }
        }

        await db.SaveChangesAsync();

        bool sceneMissing = !await SceneRevisions.ExistsAsync(db, projectId, request.SceneId, request.SceneHash);

        // The stream token travels in a header (StreamServer.TokenHeader), not the URL, so it never
        // lands in proxy access logs.
        string hostAndPort = config.PublicHostAndPort();
        string webSocketUrl = $"{(config.IsHttps ? "wss" : "ws")}://{hostAndPort}/stream";
        ConsoleLog.Info(
            $"Handshake: project={projectId} scene={request.SceneId} session={session.Id} " +
            $"sceneMissing={sceneMissing}");

        return Results.Ok(new HandshakeResponse(webSocketUrl, token, sceneMissing));
    }
}
