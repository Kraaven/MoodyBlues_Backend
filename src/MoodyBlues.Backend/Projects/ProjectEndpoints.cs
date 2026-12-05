using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Logging;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Sessions;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Projects;

/// <summary>
/// Dashboard-facing project routes -- <c>/api/projects</c>. Every route requires a signed-in user
/// (see <see cref="Auth.AuthEndpoints"/>) and only ever operates on the caller's own projects.
/// </summary>
public static class ProjectEndpoints
{
    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/projects").RequireAuthorization();

        group.MapGet("/", ListAsync);
        group.MapPost("/", CreateAsync);
        group.MapGet("/{id:guid}", GetAsync);
        group.MapPatch("/{id:guid}", RenameAsync);
        group.MapPost("/{id:guid}/delete", DeleteAsync);
        group.MapPost("/{id:guid}/record-key", RotateRecordKeyAsync);
        group.MapPost("/{id:guid}/upload-key", RotateUploadKeyAsync);
        group.MapPut("/{id:guid}/recording", SetRecordingAsync);
        group.MapPut("/{id:guid}/share-defaults", SetShareDefaultsAsync);
        group.MapGet("/{id:guid}/onboarding", OnboardingAsync);
        group.MapGet("/{id:guid}/notifications", GetNotificationsAsync);
        group.MapPut("/{id:guid}/notifications", SetNotificationsAsync);
    }

    /// <summary>
    /// The getting-started checklist, computed from what the server has seen. <c>clientConnected</c> and <c>connectionStringSet</c> both come from the first
    /// successful use of either project key (<see cref="Project.FirstConnectionAtUtc"/>: connection test, handshake, scene check or upload), the only
    /// signal the server has that a connection string was pasted; <c>firstSceneUploaded</c> and <c>firstSessionRecorded</c> are the earliest scene and
    /// session still in the project. Each flag carries the time it happened (null while it has not).
    /// </summary>
    public static async Task<IResult> OnboardingAsync(Guid id, ClaimsPrincipal principal, MoodyBluesDbContext db)
    {
        (IResult? error, Project? project) = await ProjectAccess.FindOwnedAsync(db, principal, id);
        if (error is not null)
        {
            return error;
        }

        DateTime? firstScene = await db.Scenes.Where(s => s.ProjectId == id).MinAsync(s => (DateTime?)s.CreatedAtUtc);
        DateTime? firstSession = await db.Sessions.Where(s => s.ProjectId == id).MinAsync(s => (DateTime?)s.CreatedAtUtc);
        DateTime? connected = project!.FirstConnectionAtUtc;
        return Results.Ok(new OnboardingResponse(
            connected is not null, connected,
            connected is not null, connected,
            firstScene is not null, firstScene,
            firstSession is not null, firstSession));
    }

    public static async Task<IResult> GetNotificationsAsync(Guid id, ClaimsPrincipal principal, MoodyBluesDbContext db)
    {
        (IResult? error, Project? project) = await ProjectAccess.FindOwnedAsync(db, principal, id);
        return error ?? Results.Ok(new NotificationSettingsResponse(ModeName(project!.NotifyOnReplay)));
    }

    /// <summary>Sets when the owner is emailed about replays of this project: <c>off</c>, <c>failures</c> or <c>all</c>.</summary>
    public static async Task<IResult> SetNotificationsAsync(
        Guid id, NotificationSettingsRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db)
    {
        (IResult? error, Project? project) = await ProjectAccess.FindOwnedAsync(db, principal, id);
        if (error is not null)
        {
            return error;
        }

        ReplayNotifyMode? mode = request.NotifyOnReplay?.Trim().ToLowerInvariant() switch
        {
            "off" => ReplayNotifyMode.Off,
            "failures" => ReplayNotifyMode.Failures,
            "all" => ReplayNotifyMode.All,
            _ => null,
        };
        if (mode is null)
        {
            return Results.BadRequest("notifyOnReplay must be off, failures or all.");
        }

        project!.NotifyOnReplay = mode.Value;
        AuditLog.Add(
            db,
            CurrentUser.TryGetUserId(principal, out Guid userId) ? userId : null,
            AuditLog.ProjectNotifications,
            project.Id.ToString(),
            $"replay notifications: {ModeName(mode.Value)}");
        await db.SaveChangesAsync();
        return Results.Ok(new NotificationSettingsResponse(ModeName(mode.Value)));
    }

    private static string ModeName(ReplayNotifyMode mode) => mode.ToString().ToLowerInvariant();

    /// <summary>Public so it can be exercised directly in tests without a live Postgres.</summary>
    public static async Task<IResult> ListAsync(ClaimsPrincipal principal, MoodyBluesDbContext db)
    {
        if (!CurrentUser.TryGetUserId(principal, out Guid userId))
        {
            return Results.Unauthorized();
        }

        List<Project> projects = await db.Projects
            .Where(p => p.UserId == userId)
            .OrderByDescending(p => p.CreatedAtUtc)
            .ToListAsync();

        List<Guid> projectIds = projects.Select(p => p.Id).ToList();
        Dictionary<Guid, int> sceneCounts = await db.Scenes
            .Where(s => projectIds.Contains(s.ProjectId))
            .GroupBy(s => s.ProjectId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count);

        var responses = projects
            .Select(p => new ProjectSummaryResponse(
                p.Id, p.Name, p.CreatedAtUtc, sceneCounts.GetValueOrDefault(p.Id),
                p.RecordKeyPrefix, p.RecordKeyCreatedAtUtc, p.UploadKeyPrefix, p.UploadKeyCreatedAtUtc, p.RecordingPaused))
            .ToList();

        return Results.Ok(responses);
    }

    /// <summary>
    /// Creates a project with its first record key and upload key. The project page shows the connection
    /// strings built from them (<see cref="GetAsync"/>). A user may own at most
    /// <see cref="EffectiveLimits.MaxProjects"/> projects (409 beyond that).
    /// </summary>
    public static async Task<IResult> CreateAsync(
        CreateProjectRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db, IngestKeyProtector protector, IMemoryCache cache)
    {
        if (!CurrentUser.TryGetUserId(principal, out Guid userId))
        {
            return Results.Unauthorized();
        }

        if (ValidName(request.Name) is not { } name)
        {
            return Results.BadRequest(NameRuleMessage);
        }

        EffectiveLimits limits = await Limits.ForUserAsync(db, cache, userId);
        if (limits.MaxProjects > 0 && await db.Projects.CountAsync(p => p.UserId == userId) >= limits.MaxProjects)
        {
            return Results.Conflict($"You already have {limits.MaxProjects} projects, the most one account may own. Delete a project you no longer need.");
        }

        var id = Guid.NewGuid();
        DateTime now = DateTime.UtcNow;
        ProjectKeyMaterial record = ProjectKeyMaterial.Create(protector, id, ProjectKeyKind.Record);
        ProjectKeyMaterial upload = ProjectKeyMaterial.Create(protector, id, ProjectKeyKind.Upload);
        var project = new Project
        {
            Id = id,
            UserId = userId,
            Name = name,
            CreatedAtUtc = now,
            RecordKeyHash = record.Hash,
            RecordKeyEncrypted = record.Encrypted,
            RecordKeyPrefix = record.Prefix,
            RecordKeyCreatedAtUtc = now,
            UploadKeyHash = upload.Hash,
            UploadKeyEncrypted = upload.Encrypted,
            UploadKeyPrefix = upload.Prefix,
            UploadKeyCreatedAtUtc = now,
        };

        db.Projects.Add(project);
        await db.SaveChangesAsync();

        ConsoleLog.Info($"Created project '{project.Name}' ({project.Id}) for user={userId}");

        return Results.Ok(new ProjectSummaryResponse(
            project.Id, project.Name, project.CreatedAtUtc, SceneCount: 0,
            project.RecordKeyPrefix, project.RecordKeyCreatedAtUtc, project.UploadKeyPrefix, project.UploadKeyCreatedAtUtc,
            project.RecordingPaused));
    }

    /// <summary>The same name rule for creating and renaming: 1-200 characters, trimmed. Null when it is not acceptable.</summary>
    private static string? ValidName(string? raw)
    {
        string name = raw?.Trim() ?? string.Empty;
        return string.IsNullOrWhiteSpace(name) || name.Length > 200 ? null : name;
    }

    private const string NameRuleMessage = "A project name of 1-200 characters is required.";

    /// <summary>Renames the project. Names are not unique and appear nowhere in paths or keys, so nothing else changes.</summary>
    public static async Task<IResult> RenameAsync(Guid id, RenameProjectRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db)
    {
        (IResult? error, Project? project) = await ProjectAccess.FindOwnedAsync(db, principal, id);
        if (error is not null)
        {
            return error;
        }

        if (ValidName(request.Name) is not { } name)
        {
            return Results.BadRequest(NameRuleMessage);
        }

        string old = project!.Name;
        project.Name = name;
        AuditLog.Add(db, CurrentUser.TryGetUserId(principal, out Guid userId) ? userId : null, AuditLog.ProjectRename, project.Id.ToString(), $"'{old}' -> '{name}'");
        await db.SaveChangesAsync();

        return Results.Ok(new ProjectSummaryResponse(
            project.Id, project.Name, project.CreatedAtUtc, await db.Scenes.CountAsync(s => s.ProjectId == id),
            project.RecordKeyPrefix, project.RecordKeyCreatedAtUtc, project.UploadKeyPrefix, project.UploadKeyCreatedAtUtc,
            project.RecordingPaused));
    }

    /// <summary>
    /// Deletes the project, its scenes, sessions and files (<see cref="ProjectDeletion"/>). The body must repeat the project's name, so a
    /// click on the wrong project cannot do it (400 otherwise); 409 while any of its sessions is recording or compiling.
    /// </summary>
    public static async Task<IResult> DeleteAsync(
        Guid id, DeleteProjectRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db, StoragePaths paths, ActiveConnections connections)
    {
        (IResult? error, Project? project) = await ProjectAccess.FindOwnedAsync(db, principal, id);
        if (error is not null)
        {
            return error;
        }

        if (!string.Equals(request.ConfirmName?.Trim(), project!.Name, StringComparison.Ordinal))
        {
            return Results.BadRequest("Type the project's name to confirm its deletion.");
        }

        if (await ProjectDeletion.HasActiveSessionsAsync(db, id))
        {
            return Results.Conflict("A session of this project is recording or compiling. Wait for it to finish, then delete the project.");
        }

        DeletionResult result = await ProjectDeletion.DeleteAsync(
            db, paths, connections, project, CurrentUser.TryGetUserId(principal, out Guid userId) ? userId : null, AuditLog.ProjectDelete);
        return Results.Ok(new DeleteResponse(result.Versions, result.Sessions, result.Bytes));
    }

    /// <summary>Public so it can be exercised directly in tests without a live Postgres.</summary>
    public static async Task<IResult> GetAsync(
        Guid id, ClaimsPrincipal principal, MoodyBluesDbContext db, ServerConfig config, IngestKeyProtector protector, IMemoryCache cache)
    {
        (IResult? error, Project? project) = await ProjectAccess.FindOwnedAsync(db, principal, id);
        if (error is not null)
        {
            return error;
        }

        List<Scene> scenes = await db.Scenes
            .Where(s => s.ProjectId == id)
            .OrderByDescending(s => s.UpdatedAtUtc)
            .ToListAsync();

        // One query for every scene's current revision, not one per scene.
        Dictionary<string, SceneRevision> latest = await db.Scenes
            .Where(s => s.ProjectId == id)
            .Join(
                db.SceneRevisions,
                s => new { s.ProjectId, s.SceneId, Hash = s.LatestHash },
                r => new { r.ProjectId, r.SceneId, r.Hash },
                (s, r) => r)
            .ToDictionaryAsync(r => r.SceneId, StringComparer.Ordinal);

        List<SceneResponse> sceneResponses = scenes
            .Select(scene => SceneEndpoints.ToResponse(scene, latest.GetValueOrDefault(scene.SceneId)))
            .ToList();

        string? recordKey = protector.TryUnprotect(project!.RecordKeyEncrypted, project.Id, ProjectKeyKind.Record);
        string? uploadKey = protector.TryUnprotect(project.UploadKeyEncrypted, project.Id, ProjectKeyKind.Upload);

        return Results.Ok(new ProjectDetailResponse(
            project.Id, project.Name, project.CreatedAtUtc, sceneResponses,
            project.RecordKeyPrefix, project.RecordKeyCreatedAtUtc, project.UploadKeyPrefix, project.UploadKeyCreatedAtUtc,
            recordKey is null ? null : IngestAccess.ConnectionString(config, recordKey),
            uploadKey is null ? null : IngestAccess.ConnectionString(config, uploadKey),
            project.RecordingPaused,
            ShareSettingsDocument.ToElement(project.ShareDefaultsJson),
            await ProjectUsage.GetAsync(db, await Limits.ForUserAsync(db, cache, project.UserId), project.UserId, project.Id)));
    }

    /// <summary>
    /// Replaces (or, with null, clears) the template that new share links copy. Existing links keep the
    /// settings they already have.
    /// </summary>
    public static async Task<IResult> SetShareDefaultsAsync(
        Guid id, ShareSettingsRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db)
    {
        (IResult? error, Project? project) = await ProjectAccess.FindOwnedAsync(db, principal, id);
        if (error is not null)
        {
            return error;
        }

        (string? json, string? invalid) = ShareSettingsDocument.Validate(request.Settings);
        if (invalid is not null)
        {
            return Results.BadRequest(invalid);
        }

        project!.ShareDefaultsJson = json;
        AuditLog.Add(
            db,
            CurrentUser.TryGetUserId(principal, out Guid userId) ? userId : null,
            AuditLog.ProjectShareDefaults,
            project.Id.ToString(),
            json is null ? "cleared" : $"updated ({json.Length} chars)");
        await db.SaveChangesAsync();

        return Results.Ok(new ShareSettingsResponse(ShareSettingsDocument.ToElement(json)));
    }

    /// <summary>
    /// Replaces the project's record key (the one inside game builds) and returns the new connection
    /// string. The previous key stops working immediately, so every build using it needs the new one.
    /// </summary>
    public static Task<IResult> RotateRecordKeyAsync(
        Guid id, ClaimsPrincipal principal, MoodyBluesDbContext db, ServerConfig config, IngestKeyProtector protector) =>
        RotateKeyAsync(ProjectKeyKind.Record, id, principal, db, config, protector);

    /// <summary>
    /// Replaces the project's upload key (the one on developer machines and CI) and returns the new
    /// connection string. The previous key stops working immediately.
    /// </summary>
    public static Task<IResult> RotateUploadKeyAsync(
        Guid id, ClaimsPrincipal principal, MoodyBluesDbContext db, ServerConfig config, IngestKeyProtector protector) =>
        RotateKeyAsync(ProjectKeyKind.Upload, id, principal, db, config, protector);

    private static async Task<IResult> RotateKeyAsync(
        ProjectKeyKind kind, Guid id, ClaimsPrincipal principal, MoodyBluesDbContext db, ServerConfig config, IngestKeyProtector protector)
    {
        (IResult? error, Project? project) = await ProjectAccess.FindOwnedAsync(db, principal, id);
        if (error is not null)
        {
            return error;
        }

        DateTime now = DateTime.UtcNow;
        ProjectKeyMaterial key = ProjectKeyMaterial.Create(protector, project!.Id, kind);
        key.ApplyTo(project, kind, now);
        AuditLog.Add(
            db,
            CurrentUser.TryGetUserId(principal, out Guid userId) ? userId : null,
            kind == ProjectKeyKind.Record ? AuditLog.RecordKeyRotate : AuditLog.UploadKeyRotate,
            project.Id.ToString(),
            $"replaced the {(kind == ProjectKeyKind.Record ? "record" : "upload")} key; new key starts {key.Prefix}");
        await db.SaveChangesAsync();

        return Results.Ok(new ProjectKeyResponse(IngestAccess.ConnectionString(config, key.Key), key.Prefix, now));
    }

    /// <summary>
    /// Pauses or resumes recording for the project: the kill switch for a leaked record key. While paused,
    /// handshakes and new stream connections are refused, and pausing closes the project's live streams.
    /// </summary>
    public static async Task<IResult> SetRecordingAsync(
        Guid id, SetRecordingRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db, ActiveConnections connections)
    {
        (IResult? error, Project? project) = await ProjectAccess.FindOwnedAsync(db, principal, id);
        if (error is not null)
        {
            return error;
        }

        project!.RecordingPaused = request.Paused;
        AuditLog.Add(
            db,
            CurrentUser.TryGetUserId(principal, out Guid userId) ? userId : null,
            request.Paused ? AuditLog.ProjectRecordingPause : AuditLog.ProjectRecordingResume,
            project.Id.ToString(),
            request.Paused ? "paused recording" : "resumed recording");
        await db.SaveChangesAsync();

        if (request.Paused)
        {
            List<Guid> live = await db.Sessions
                .Where(s => s.ProjectId == id && s.Status == SessionStatus.Recording)
                .Select(s => s.Id)
                .ToListAsync();
            connections.Abort(live);
        }

        return Results.Ok(new RecordingStateResponse(project.RecordingPaused));
    }
}
