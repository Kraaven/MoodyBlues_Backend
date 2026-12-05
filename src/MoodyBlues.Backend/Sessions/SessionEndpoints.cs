using System.Globalization;
using System.IO.Compression;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Net.Http.Headers;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Compiler;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Projects;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Sessions;

/// <summary>
/// Dashboard session operations. Every route needs a JWT and checks the caller owns the session's
/// project (<see cref="ProjectAccess"/>; 404 otherwise).
/// </summary>
public static class SessionEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGroup("/api/projects/{projectId:guid}/scenes/{sceneId}")
            .RequireAuthorization()
            .MapGet("/sessions", ListAsync);

        var group = app.MapGroup("/api/sessions/{sessionId}").RequireAuthorization();
        group.MapGet("/", GetAsync);
        group.MapGet("/replay", DownloadReplayAsync);
        group.MapPut("/sharing", SetSharingAsync);
        group.MapPut("/pin", SetPinAsync);
        group.MapPost("/sharing/reset", ResetSharingAsync);
        group.MapPut("/share-settings", SetShareSettingsAsync);
        group.MapPost("/recompile", RecompileAsync);
        group.MapDelete("/", DeleteAsync);
        NoteEndpoints.Map(group);
    }

    public static async Task<IResult> ListAsync(
        Guid projectId,
        string sceneId,
        int? version,
        bool? awaitingScene,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db,
        IMemoryCache cache)
    {
        (IResult? error, Project? project) = await ProjectAccess.FindOwnedAsync(db, principal, projectId);
        if (error is not null)
        {
            return error;
        }

        int retentionDays = (await Limits.ForUserAsync(db, cache, project!.UserId)).RetentionDays;

        if (!PathSegments.IsSafe(sceneId))
        {
            return Results.BadRequest("Invalid sceneId.");
        }

        IQueryable<Session> query = db.Sessions.Where(s => s.ProjectId == projectId && s.SceneId == sceneId);

        if (version is { } v)
        {
            // ?version=N: sessions recorded in that version (the current one, or one in the archive).
            string? hash = await db.SceneRevisions
                .Where(r => r.ProjectId == projectId && r.SceneId == sceneId && r.Version == v)
                .Select(r => r.Hash)
                .FirstOrDefaultAsync();
            if (hash is null)
            {
                return Results.NotFound("That version does not exist.");
            }

            query = query.Where(s => s.SceneHash == hash);
        }
        else if (awaitingScene == true)
        {
            // ?awaitingScene=true: sessions recorded in a version that has not been uploaded yet.
            query = query.Where(s => !db.SceneRevisions.Any(r => r.ProjectId == s.ProjectId && r.SceneId == s.SceneId && r.Hash == s.SceneHash));
        }

        // The activity is stored as JSON text; it is parsed after the query, not inside it.
        var rows = await query
            .OrderByDescending(s => s.CreatedAtUtc)
            .Select(s => new
            {
                Session = s,
                SceneVersion = db.SceneRevisions
                    .Where(r => r.ProjectId == s.ProjectId && r.SceneId == s.SceneId && r.Hash == s.SceneHash)
                    .Select(r => (int?)r.Version)
                    .FirstOrDefault(),
            })
            .ToListAsync();

        List<SessionSummaryResponse> sessions = rows
            .Select(x => new SessionSummaryResponse(
                x.Session.Id, x.Session.SceneId, x.Session.SceneHash, x.Session.CreatedAtUtc, x.Session.Status,
                x.Session.EndedCleanly, x.Session.DurationSeconds, x.Session.ObjectCount, x.Session.SpawnCount,
                x.Session.KeyframeCount, x.Session.ReplaySizeBytes, x.Session.RawLogSizeBytes, x.SceneVersion,
                x.Session.ErrorMessage, x.Session.InfoLogCount, x.Session.WarningLogCount, x.Session.ErrorLogCount,
                SessionActivity.FromJson(x.Session.ActivityJson), x.Session.IsPublic, x.Session.ShareToken,
                x.Session.ShareExpiresAtUtc, x.Session.Pinned, Retention.DeleteAfterUtc(x.Session, retentionDays),
                MetadataOf(x.Session)))
            .ToList();

        return Results.Ok(sessions);
    }

    public static async Task<IResult> GetAsync(string sessionId, ClaimsPrincipal principal, MoodyBluesDbContext db, IMemoryCache cache)
    {
        (IResult? error, Session? s) = await CheckOwnershipAsync(sessionId, principal, db);
        if (error is not null)
        {
            return error;
        }

        Guid ownerId = await db.Projects.Where(p => p.Id == s!.ProjectId).Select(p => p.UserId).FirstAsync();
        return Results.Ok(ToDetail(s!, (await Limits.ForUserAsync(db, cache, ownerId)).RetentionDays));
    }

    internal static SessionDetailResponse ToDetail(Session s, int retentionDays) => new(
        s.Id, s.ProjectId, s.SceneId, s.SceneHash, s.CreatedAtUtc, s.LastActivityUtc, s.Status, s.EndedCleanly,
        s.ConnectionCount, s.DurationSeconds, s.ObjectCount, s.SpawnCount, s.KeyframeCount,
        s.ReplaySizeBytes, s.RawLogSizeBytes, s.DeltaPromotions, s.HardClamps, s.DroppedEvents, s.RotationWidenings,
        s.CompilerVersion, s.CompiledAtUtc, s.ErrorMessage, s.InfoLogCount, s.WarningLogCount, s.ErrorLogCount,
        SessionActivity.FromJson(s.ActivityJson), s.IsPublic, s.ShareToken, ShareSettingsDocument.ToElement(s.ShareSettingsJson),
        s.ShareExpiresAtUtc, s.Pinned, Retention.DeleteAfterUtc(s, retentionDays),
        MetadataOf(s), s.ShareIncludeNotes, s.ShareAllowEmbed);

    internal static SessionMetadataView MetadataOf(Session s) => new(s.BuildVersion, s.Platform, s.UnityVersion, s.Label, s.Tags);

    /// <summary>The anonymous view of a session: no project id, public flag or token.</summary>
    internal static SharedSessionDetail ToSharedDetail(Session s) => new(
        s.Id, s.SceneId, s.SceneHash, s.CreatedAtUtc, s.LastActivityUtc, s.Status, s.EndedCleanly,
        s.ConnectionCount, s.DurationSeconds, s.ObjectCount, s.SpawnCount, s.KeyframeCount,
        s.ReplaySizeBytes, s.RawLogSizeBytes, s.DeltaPromotions, s.HardClamps, s.DroppedEvents, s.RotationWidenings,
        s.CompiledAtUtc, s.ErrorMessage, s.InfoLogCount, s.WarningLogCount, s.ErrorLogCount,
        SessionActivity.FromJson(s.ActivityJson), MetadataOf(s));

    /// <summary>
    /// Turns public sharing on or off. The token is created on first use and kept while private. A session
    /// that goes public with no settings yet gets a copy of the project's share defaults (possibly none), so
    /// later edits to the defaults never change existing links.
    /// </summary>
    public static async Task<IResult> SetSharingAsync(
        string sessionId,
        SharingRequest request,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db)
    {
        (IResult? error, Session? session) = await CheckOwnershipAsync(sessionId, principal, db);
        if (error is not null)
        {
            return error;
        }

        if (request.ExpiresInDays is not (null or 7 or 30))
        {
            return Results.BadRequest("expiresInDays must be 7, 30 or null (never).");
        }

        session!.IsPublic = request.IsPublic;
        session.ShareIncludeNotes = request.IncludeNotes ?? session.ShareIncludeNotes;
        session.ShareAllowEmbed = request.AllowEmbed ?? session.ShareAllowEmbed;
        // A link that is switched off has no expiry to keep: turning it on again asks for one.
        session.ShareExpiresAtUtc = request.IsPublic && request.ExpiresInDays is { } days ? DateTime.UtcNow.AddDays(days) : null;
        if (request.IsPublic && session.ShareToken is null)
        {
            session.ShareToken = ShareTokens.Create();
        }

        if (request.IsPublic && session.ShareSettingsJson is null)
        {
            session.ShareSettingsJson = await db.Projects
                .Where(p => p.Id == session.ProjectId)
                .Select(p => p.ShareDefaultsJson)
                .FirstOrDefaultAsync();
        }

        AuditLog.Add(db, UserIdOf(principal), AuditLog.SessionShare, session.Id.ToString(), (request.IsPublic ? (request.ExpiresInDays is { } d ? $"public, expires in {d} days" : "public") : "private") + $", notes {(session.ShareIncludeNotes ? "shared" : "private")}, embed {(session.ShareAllowEmbed ? "allowed" : "off")}");
        await db.SaveChangesAsync();
        return Results.Ok(new SharingResponse(session.IsPublic, session.ShareToken, session.ShareExpiresAtUtc, session.ShareIncludeNotes, session.ShareAllowEmbed));
    }

    /// <summary>Replaces (or, with null, clears) this link's viewer settings.</summary>
    public static async Task<IResult> SetShareSettingsAsync(
        string sessionId,
        ShareSettingsRequest request,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db)
    {
        (IResult? error, Session? session) = await CheckOwnershipAsync(sessionId, principal, db);
        if (error is not null)
        {
            return error;
        }

        (string? json, string? invalid) = ShareSettingsDocument.Validate(request.Settings);
        if (invalid is not null)
        {
            return Results.BadRequest(invalid);
        }

        session!.ShareSettingsJson = json;
        AuditLog.Add(db, UserIdOf(principal), AuditLog.SessionShareSettings, session.Id.ToString(), json is null ? "cleared" : $"updated ({json.Length} chars)");
        await db.SaveChangesAsync();
        return Results.Ok(new ShareSettingsResponse(ShareSettingsDocument.ToElement(json)));
    }

    /// <summary>Issues a new share token (even while private), which invalidates the old link.</summary>
    public static async Task<IResult> ResetSharingAsync(string sessionId, ClaimsPrincipal principal, MoodyBluesDbContext db)
    {
        (IResult? error, Session? session) = await CheckOwnershipAsync(sessionId, principal, db);
        if (error is not null)
        {
            return error;
        }

        session!.ShareToken = ShareTokens.Create();
        AuditLog.Add(db, UserIdOf(principal), AuditLog.SessionShareReset, session.Id.ToString(), session.IsPublic ? "public" : "private");
        await db.SaveChangesAsync();
        return Results.Ok(new SharingResponse(session.IsPublic, session.ShareToken, session.ShareExpiresAtUtc, session.ShareIncludeNotes, session.ShareAllowEmbed));
    }

    /// <summary>The owner's "Keep": pins a session so retention never deletes it, or unpins it.</summary>
    public static async Task<IResult> SetPinAsync(
        string sessionId, PinRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db, IMemoryCache cache)
    {
        (IResult? error, Session? session) = await CheckOwnershipAsync(sessionId, principal, db);
        if (error is not null)
        {
            return error;
        }

        session!.Pinned = request.Pinned;
        AuditLog.Add(db, UserIdOf(principal), AuditLog.SessionPin, session.Id.ToString(), request.Pinned ? "pinned" : "unpinned");
        await db.SaveChangesAsync();

        Guid ownerId = await db.Projects.Where(p => p.Id == session.ProjectId).Select(p => p.UserId).FirstAsync();
        int retentionDays = (await Limits.ForUserAsync(db, cache, ownerId)).RetentionDays;
        return Results.Ok(new PinResponse(session.Pinned, Retention.DeleteAfterUtc(session, retentionDays)));
    }

    internal static Guid? UserIdOf(ClaimsPrincipal principal) => CurrentUser.TryGetUserId(principal, out Guid id) ? id : null;

    /// <summary>
    /// The compiled replay file. Stored brotli-compressed and sent with <c>Content-Encoding: br</c>,
    /// so the browser hands the viewer the uncompressed bytes.
    /// </summary>
    public static async Task<IResult> DownloadReplayAsync(
        string sessionId,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db,
        StoragePaths paths,
        HttpContext httpContext)
    {
        (IResult? error, Session? session) = await CheckOwnershipAsync(sessionId, principal, db);
        if (error is not null)
        {
            return error;
        }

        return ServeReplay(session!, paths, httpContext);
    }

    /// <summary>Streams a Ready session's replay file; shared by the owner and the public share routes.</summary>
    internal static IResult ServeReplay(Session session, StoragePaths paths, HttpContext httpContext)
    {
        if (session.Status != SessionStatus.Ready || session.ReplayPath is null)
        {
            return Results.NotFound("The replay is not ready yet.");
        }

        string fullPath = paths.SessionFull(session.ReplayPath);
        if (!File.Exists(fullPath))
        {
            return Results.NotFound("The replay file is not on disk.");
        }

        // no-cache lets the browser keep the file but makes it revalidate; the ETag turns that revalidation
        // into a bodyless 304 for as long as the session has not been recompiled.
        bool brotli = AcceptEncoding.Accepts(httpContext.Request, "br");
        string etag = ReplayETag(session, brotli);
        httpContext.Response.Headers.CacheControl = "private, no-cache";
        httpContext.Response.Headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
        httpContext.Response.Headers.ETag = etag;
        if (MatchesIfNoneMatch(httpContext.Request, etag))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        if (session.ReplayDecodedSizeBytes > 0)
        {
            // Content-Length is the compressed size (or absent when decompressing on the fly), so
            // the viewer reads the real size here for its download progress.
            httpContext.Response.Headers[SceneEndpoints.DecodedLengthHeader] =
                session.ReplayDecodedSizeBytes.ToString(CultureInfo.InvariantCulture);
        }

        string downloadName = $"{session.Id:N}.mbr";
        if (brotli)
        {
            httpContext.Response.Headers.ContentEncoding = "br";
            return Results.File(fullPath, "application/octet-stream", downloadName);
        }

        // A client that cannot decode brotli gets the plain bytes, decompressed as they are sent.
        var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        return Results.Stream(new BrotliStream(file, CompressionMode.Decompress), "application/octet-stream", downloadName);
    }

    /// <summary>
    /// A strong validator for the replay as it would be sent: it changes when the session is recompiled (new
    /// compile time, compiler version or size) and differs between the brotli and the decompressed
    /// representation, since those are different bytes behind the same URL (<c>Vary: Accept-Encoding</c>).
    /// </summary>
    internal static string ReplayETag(Session session, bool brotli)
    {
        string identity = string.Create(
            CultureInfo.InvariantCulture,
            $"{session.Id:N}|{session.CompilerVersion}|{session.CompiledAtUtc?.Ticks}|{session.ReplaySizeBytes}|{session.ReplayDecodedSizeBytes}");
        return $"\"{Hashing.Sha256Hex(identity)[..24]}{(brotli ? "-br" : "")}\"";
    }

    /// <summary>True when If-None-Match lists <paramref name="etag"/> (weak comparison, as RFC 9110 requires for GET) or is "*".</summary>
    private static bool MatchesIfNoneMatch(HttpRequest request, string etag)
    {
        IList<EntityTagHeaderValue>? candidates = request.GetTypedHeaders().IfNoneMatch;
        if (candidates is null || candidates.Count == 0)
        {
            return false;
        }

        var current = new EntityTagHeaderValue(etag);
        return candidates.Any(c => c == EntityTagHeaderValue.Any || c.Compare(current, useStrongComparison: false));
    }

    /// <summary>Rebuilds the replay of a failed build; any other session is not rebuilt.</summary>
    public static async Task<IResult> RecompileAsync(
        string sessionId,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db,
        CompileWorkSignal signal)
    {
        (IResult? error, Session? session) = await CheckOwnershipAsync(sessionId, principal, db);
        if (error is not null)
        {
            return error;
        }

        if (session!.Status != SessionStatus.Failed)
        {
            return Results.Conflict("Only a failed build can be rebuilt.");
        }

        session.Status = SessionStatus.Queued;
        session.ErrorMessage = null;
        await db.SaveChangesAsync();
        signal.Signal.Notify();
        return Results.Accepted();
    }

    public static async Task<IResult> DeleteAsync(
        string sessionId,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db,
        StoragePaths paths)
    {
        (IResult? error, Session? session) = await CheckOwnershipAsync(sessionId, principal, db);
        if (error is not null)
        {
            return error;
        }

        if (session!.Status is SessionStatus.Recording or SessionStatus.Compiling)
        {
            return Results.Conflict("The session is still recording or compiling.");
        }

        await SessionDeletion.DeleteAsync(db, paths, session, UserIdOf(principal), AuditLog.SessionDelete);
        return Results.NoContent();
    }

    internal static async Task<(IResult? Error, Session? Session)> CheckOwnershipAsync(
        string sessionId,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db)
    {
        if (!Guid.TryParse(sessionId, out Guid id))
        {
            return (Results.NotFound(), null);
        }

        Session? session = await db.Sessions.FindAsync(id);
        if (session is null)
        {
            return (Results.NotFound(), null);
        }

        (IResult? error, Project? _) = await ProjectAccess.FindOwnedAsync(db, principal, session.ProjectId);
        return error is not null ? (error, null) : (null, session);
    }
}
