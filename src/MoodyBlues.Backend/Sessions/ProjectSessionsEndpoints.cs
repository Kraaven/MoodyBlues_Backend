using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Projects;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Sessions;

/// <summary>
/// Every session of one project in one filterable, sortable, paged list (the recordings table), and bulk delete. Owner only (404 otherwise).
/// </summary>
public static class ProjectSessionsEndpoints
{
    public const int MaxPageSize = 200;

    public const int DefaultPageSize = 50;

    /// <summary>The most ids one bulk delete accepts.</summary>
    public const int MaxBulkDelete = 200;

    private static readonly string[] SortKeys = ["created", "duration", "warnings", "errors", "label", "build"];

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/projects/{projectId:guid}/sessions").RequireAuthorization();
        group.MapGet("/", ListAsync);
        group.MapPost("/delete", BulkDeleteAsync);
    }

    /// <summary>
    /// The query string of the list. <c>sceneId</c> limits to one scene; <c>hash</c> limits to the recordings made in one scene version (its scene hash);
    /// <c>waiting=true</c> limits to recordings whose scene hash has no uploaded version yet ("waiting for upload"), and cannot be combined with
    /// <c>hash</c> (400). <c>from</c>/<c>to</c> bound the recording time (inclusive); the duration bounds are in seconds; <c>shared</c> means the public
    /// link is on; <c>hasIssues</c> means at least one warning or error log; <c>tag</c> matches one tag exactly (case-insensitive). Failed recordings are
    /// never listed. <c>sort</c> is one of created (default), duration, warnings, errors, label, build; <c>dir</c> is asc or desc (default desc).
    /// </summary>
    public sealed record Query(
        string? SceneId = null,
        string? Hash = null,
        bool? Waiting = null,
        DateTime? From = null,
        DateTime? To = null,
        double? MinDurationSec = null,
        double? MaxDurationSec = null,
        bool? Shared = null,
        bool? HasIssues = null,
        string? Tag = null,
        string? Sort = null,
        string? Dir = null,
        int? Page = null,
        int? PageSize = null);

    public static async Task<IResult> ListAsync(
        Guid projectId, [AsParameters] Query q, ClaimsPrincipal principal, MoodyBluesDbContext db, IMemoryCache cache)
    {
        (IResult? error, Project? project) = await ProjectAccess.FindOwnedAsync(db, principal, projectId);
        if (error is not null)
        {
            return error;
        }

        if (!string.IsNullOrWhiteSpace(q.Hash) && q.Waiting == true)
        {
            return Results.BadRequest("hash and waiting cannot be combined.");
        }

        string sort = (q.Sort ?? "created").ToLowerInvariant();
        if (!SortKeys.Contains(sort))
        {
            return Results.BadRequest($"sort must be one of: {string.Join(", ", SortKeys)}.");
        }

        string dir = (q.Dir ?? "desc").ToLowerInvariant();
        if (dir is not ("asc" or "desc"))
        {
            return Results.BadRequest("dir must be asc or desc.");
        }

        int page = Math.Max(1, q.Page ?? 1);
        int pageSize = Math.Clamp(q.PageSize ?? DefaultPageSize, 1, MaxPageSize);
        bool desc = dir == "desc";

        IQueryable<Session> query = db.Sessions.AsNoTracking().Where(s => s.ProjectId == projectId && s.Status != SessionStatus.Failed);

        if (!string.IsNullOrWhiteSpace(q.SceneId))
        {
            string sceneId = q.SceneId;
            query = query.Where(s => s.SceneId == sceneId);
        }

        if (!string.IsNullOrWhiteSpace(q.Hash))
        {
            string hash = q.Hash;
            query = query.Where(s => s.SceneHash == hash);
        }
        else if (q.Waiting == true)
        {
            query = query.Where(s => !db.SceneRevisions.Any(r => r.ProjectId == s.ProjectId && r.SceneId == s.SceneId && r.Hash == s.SceneHash));
        }

        if (q.From is { } from)
        {
            DateTime fromUtc = UtcTime.Normalize(from);
            query = query.Where(s => s.CreatedAtUtc >= fromUtc);
        }

        if (q.To is { } to)
        {
            DateTime toUtc = UtcTime.Normalize(to);
            query = query.Where(s => s.CreatedAtUtc <= toUtc);
        }

        if (q.MinDurationSec is { } min)
        {
            query = query.Where(s => s.DurationSeconds >= min);
        }

        if (q.MaxDurationSec is { } max)
        {
            query = query.Where(s => s.DurationSeconds <= max);
        }

        if (q.Shared is { } shared)
        {
            query = query.Where(s => s.IsPublic == shared);
        }

        if (q.HasIssues is { } hasIssues)
        {
            query = hasIssues
                ? query.Where(s => s.WarningLogCount > 0 || s.ErrorLogCount > 0)
                : query.Where(s => s.WarningLogCount == 0 && s.ErrorLogCount == 0);
        }

        if (!string.IsNullOrWhiteSpace(q.Tag))
        {
            string tag = q.Tag.Trim().ToLowerInvariant();
            query = query.Where(s => s.Tags.Contains(tag));
        }

        int total = await query.CountAsync();

        IOrderedQueryable<Session> ordered = sort switch
        {
            "duration" => desc ? query.OrderByDescending(s => s.DurationSeconds) : query.OrderBy(s => s.DurationSeconds),
            "warnings" => desc ? query.OrderByDescending(s => s.WarningLogCount) : query.OrderBy(s => s.WarningLogCount),
            "errors" => desc ? query.OrderByDescending(s => s.ErrorLogCount) : query.OrderBy(s => s.ErrorLogCount),
            "label" => desc ? query.OrderByDescending(s => s.Label) : query.OrderBy(s => s.Label),
            "build" => desc ? query.OrderByDescending(s => s.BuildVersion) : query.OrderBy(s => s.BuildVersion),
            _ => desc ? query.OrderByDescending(s => s.CreatedAtUtc) : query.OrderBy(s => s.CreatedAtUtc),
        };

        // A stable tie-break, so paging never repeats or skips a row.
        var rows = await ordered
            .ThenBy(s => s.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(s => new
            {
                Session = s,
                SceneName = db.Scenes
                    .Where(sc => sc.ProjectId == s.ProjectId && sc.SceneId == s.SceneId)
                    .Select(sc => sc.DisplayName ?? sc.UnityName)
                    .FirstOrDefault(),
                SceneVersion = db.SceneRevisions
                    .Where(r => r.ProjectId == s.ProjectId && r.SceneId == s.SceneId && r.Hash == s.SceneHash)
                    .Select(r => (int?)r.Version)
                    .FirstOrDefault(),
                NoteCount = db.Notes.Count(n => n.SessionId == s.Id),
            })
            .ToListAsync();

        int retentionDays = (await Limits.ForUserAsync(db, cache, project!.UserId)).RetentionDays;
        List<ProjectSessionItem> items = rows
            .Select(x => new ProjectSessionItem(
                x.Session.Id, x.Session.SceneId, string.IsNullOrWhiteSpace(x.SceneName) ? x.Session.SceneId : x.SceneName, x.SceneVersion,
                x.Session.CreatedAtUtc, x.Session.Status, x.Session.EndedCleanly, x.Session.DurationSeconds,
                x.Session.ReplaySizeBytes, x.Session.RawLogSizeBytes, x.Session.InfoLogCount, x.Session.WarningLogCount, x.Session.ErrorLogCount,
                x.Session.ErrorMessage, x.Session.IsPublic, x.Session.Pinned, Retention.DeleteAfterUtc(x.Session, retentionDays),
                x.NoteCount, SessionEndpoints.MetadataOf(x.Session)))
            .ToList();

        return Results.Ok(new ProjectSessionPage(items, total, page, pageSize));
    }

    /// <summary>
    /// Deletes the listed sessions of the project one by one through <see cref="SessionDeletion"/>. A session that is recording or compiling is
    /// left alone and reported, and so is an id that is not one of this project's sessions; the rest are deleted. Always 200 when the request
    /// itself is valid, so the caller sees exactly what happened.
    /// </summary>
    public static async Task<IResult> BulkDeleteAsync(
        Guid projectId, BulkDeleteSessionsRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db, StoragePaths paths)
    {
        (IResult? error, Project? _) = await ProjectAccess.FindOwnedAsync(db, principal, projectId);
        if (error is not null)
        {
            return error;
        }

        List<Guid> ids = request.SessionIds?.Distinct().ToList() ?? [];
        if (ids.Count == 0)
        {
            return Results.BadRequest("sessionIds must list at least one session.");
        }

        if (ids.Count > MaxBulkDelete)
        {
            return Results.BadRequest($"At most {MaxBulkDelete} sessions can be deleted at once.");
        }

        Dictionary<Guid, Session> found = await db.Sessions
            .Where(s => s.ProjectId == projectId && ids.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id);

        Guid? userId = CurrentUser.TryGetUserId(principal, out Guid id) ? id : null;
        var deleted = new List<Guid>();
        var skipped = new List<SkippedSession>();
        foreach (Guid sessionId in ids)
        {
            if (!found.TryGetValue(sessionId, out Session? session))
            {
                skipped.Add(new SkippedSession(sessionId, "notFound"));
            }
            else if (session.Status is SessionStatus.Recording or SessionStatus.Compiling)
            {
                skipped.Add(new SkippedSession(sessionId, "recordingOrCompiling"));
            }
            else
            {
                await SessionDeletion.DeleteAsync(db, paths, session, userId, AuditLog.SessionDelete, "bulk");
                deleted.Add(sessionId);
            }
        }

        return Results.Ok(new BulkDeleteSessionsResponse(deleted, skipped));
    }
}
