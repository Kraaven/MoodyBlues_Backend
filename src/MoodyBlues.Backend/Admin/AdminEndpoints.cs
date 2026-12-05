using System.Security.Cryptography;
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
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Logging;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Admin;

/// <summary>
/// The admin API, <c>/api/admin</c>. The whole group requires the <see cref="AdminAccess.Policy"/> policy (the account is an
/// admin in the database right now, so a non-admin gets 403 on every route), is rate limited, and every change writes an
/// audit entry. Deleting an account and changing the global settings also need the admin's password in the body; a
/// wrong one answers 403 (not 401, which the dashboard treats as "sign in again").
/// </summary>
public static class AdminEndpoints
{
    public const string WrongPasswordMessage = Reauthentication.WrongPasswordMessage;

    public static void Map(WebApplication app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/admin")
            .RequireAuthorization(AdminAccess.Policy)
            .RequireRateLimiting(RateLimits.Admin);

        group.MapGet("/overview", OverviewAsync);
        group.MapGet("/users", ListUsersAsync);
        group.MapPost("/users", InviteAsync);
        group.MapPost("/users/{id:guid}/reinvite", ReinviteAsync);
        group.MapGet("/users/{id:guid}", GetUserAsync);
        group.MapPut("/users/{id:guid}/limits", SetLimitsAsync);
        group.MapPost("/users/{id:guid}/suspend", SuspendAsync);
        group.MapPost("/users/{id:guid}/unsuspend", UnsuspendAsync);
        group.MapPost("/users/{id:guid}/delete", DeleteUserAsync);
        group.MapGet("/settings", GetSettingsAsync);
        group.MapPut("/settings", UpdateSettingsAsync);
        group.MapGet("/jobs", JobsAsync);
        group.MapPost("/jobs/sessions/{id:guid}/retry", RetrySessionAsync);
        group.MapPost("/jobs/scenes/{projectId:guid}/{sceneId}/{hash}/retry", RetrySceneAsync);
        group.MapGet("/audit", AuditAsync);
    }

    private static Guid? ActorId(ClaimsPrincipal principal) => CurrentUser.TryGetUserId(principal, out Guid id) ? id : null;

    // ---- overview -----------------------------------------------------------------------------

    public static async Task<IResult> OverviewAsync(MoodyBluesDbContext db, IMemoryCache cache, ServerConfig config, ActiveConnections connections)
    {
        EffectiveLimits defaults = Limits.Resolve(await Limits.SettingsAsync(db, cache), null);
        return Results.Ok(await AdminMetrics.OverviewAsync(db, config, connections, defaults.MinFreeDiskBytes));
    }

    // ---- accounts -----------------------------------------------------------------------------

    /// <summary>
    /// Accounts with their usage. <c>sort</c> is one of email, createdAt, lastLogin, projects, scenes, uploads, sessions,
    /// storage, sessions24h (default createdAt, descending); <c>search</c> matches part of the email. Usage is aggregated
    /// for every account and sorted in memory, which is fine for the account counts this service has.
    /// </summary>
    public static async Task<IResult> ListUsersAsync(
        string? search, string? sort, string? dir, int? page, int? pageSize, MoodyBluesDbContext db, IMemoryCache cache)
    {
        int size = Math.Clamp(pageSize ?? 25, 1, 200);
        int pageNumber = Math.Max(1, page ?? 1);

        IQueryable<User> query = db.Users.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            string term = search.Trim().ToLowerInvariant();
            query = query.Where(u => u.Email.Contains(term));
        }

        List<User> users = await query.ToListAsync();
        Dictionary<Guid, ProjectStats> stats = await AdminMetrics.ProjectStatsAsync(db);
        Dictionary<Guid, List<Guid>> projectsByUser = (await db.Projects.AsNoTracking().Select(p => new { p.Id, p.UserId }).ToListAsync())
            .GroupBy(p => p.UserId).ToDictionary(g => g.Key, g => g.Select(p => p.Id).ToList());
        AppSettings settings = await Limits.SettingsAsync(db, cache);
        Dictionary<Guid, UserLimits> overrides = await db.UserLimits.AsNoTracking().ToDictionaryAsync(l => l.UserId);

        List<AdminUserRow> rows = users.Select(u =>
        {
            List<ProjectStats> mine = projectsByUser.GetValueOrDefault(u.Id, []).Select(id => stats.GetValueOrDefault(id) ?? ProjectStats.Empty(id)).ToList();
            overrides.TryGetValue(u.Id, out UserLimits? limits);
            return new AdminUserRow(
                u.Id, u.Email, u.Role, u.CreatedAtUtc, u.LastLoginAtUtc, u.SuspendedAtUtc,
                projectsByUser.GetValueOrDefault(u.Id, []).Count,
                mine.Sum(s => s.Scenes),
                mine.Sum(s => s.Uploads),
                mine.Sum(s => s.Sessions),
                mine.Sum(s => s.StorageBytes),
                Limits.Resolve(settings, limits).StorageBytes,
                mine.Sum(s => s.Sessions24h),
                limits is not null && HasAnyOverride(limits));
        }).ToList();

        bool descending = !string.Equals(dir, "asc", StringComparison.OrdinalIgnoreCase) &&
                          (string.Equals(dir, "desc", StringComparison.OrdinalIgnoreCase) || sort is null or "createdAt");
        Func<AdminUserRow, object?> key = (sort ?? "createdAt") switch
        {
            "email" => r => r.Email,
            "lastLogin" => r => r.LastLoginAtUtc ?? DateTime.MinValue,
            "projects" => r => r.Projects,
            "scenes" => r => r.Scenes,
            "uploads" => r => r.Uploads,
            "sessions" => r => r.Sessions,
            "storage" => r => r.StorageBytes,
            "sessions24h" => r => r.SessionsLast24h,
            "createdAt" => r => r.CreatedAtUtc,
            _ => r => r.CreatedAtUtc,
        };
        rows = (descending ? rows.OrderByDescending(key) : rows.OrderBy(key)).ThenBy(r => r.Email, StringComparer.Ordinal).ToList();

        return Results.Ok(new AdminUserListResponse(rows.Skip((pageNumber - 1) * size).Take(size).ToList(), rows.Count, pageNumber, size));
    }

    public static async Task<IResult> GetUserAsync(Guid id, MoodyBluesDbContext db, IMemoryCache cache)
    {
        User? user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
        return user is null ? Results.NotFound() : Results.Ok(await BuildDetailAsync(db, cache, user));
    }

    private static async Task<AdminUserDetailResponse> BuildDetailAsync(MoodyBluesDbContext db, IMemoryCache cache, User user)
    {
        List<Project> projects = await db.Projects.AsNoTracking().Where(p => p.UserId == user.Id).OrderBy(p => p.CreatedAtUtc).ToListAsync();
        List<Guid> ids = projects.Select(p => p.Id).ToList();
        Dictionary<Guid, ProjectStats> stats = await AdminMetrics.ProjectStatsAsync(db, ids);
        List<ProjectStats> mine = ids.Select(i => stats.GetValueOrDefault(i) ?? ProjectStats.Empty(i)).ToList();
        UserLimits? limits = await db.UserLimits.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == user.Id);

        var usage = new AccountUsageView(
            projects.Count, mine.Sum(s => s.Scenes), mine.Sum(s => s.Uploads), mine.Sum(s => s.Sessions),
            mine.Sum(s => s.StorageBytes), mine.Sum(s => s.SceneBytes), mine.Sum(s => s.RawLogBytes), mine.Sum(s => s.ReplayBytes),
            mine.Sum(s => s.Recording), mine.Sum(s => s.Sessions24h), mine.Sum(s => s.Recorded24h));

        List<AdminProjectRow> projectRows = projects.Select(p =>
        {
            ProjectStats s = stats.GetValueOrDefault(p.Id) ?? ProjectStats.Empty(p.Id);
            return new AdminProjectRow(p.Id, p.Name, p.CreatedAtUtc, p.RecordingPaused, s.Scenes, s.Uploads, s.Sessions, s.StorageBytes);
        }).ToList();

        return new AdminUserDetailResponse(
            Summary(user),
            usage,
            LimitsViewOf(await Limits.SettingsAsync(db, cache), limits),
            limits?.Note ?? string.Empty,
            limits?.UpdatedAtUtc,
            projectRows,
            (await QueryAuditAsync(db, actor: null, action: null, account: user.Id, from: null, to: null, skip: 0, take: 20)).Items);
    }

    private static AccountSummary Summary(User u) =>
        new(u.Id, u.Email, u.Role, u.CreatedAtUtc, u.LastLoginAtUtc, u.SuspendedAtUtc, u.SuspendedReason);

    private static bool HasAnyOverride(UserLimits l) =>
        l.StorageBytes is not null || l.MaxProjects is not null || l.MaxConcurrentRecordings is not null || l.MaxSessionsPerDay is not null ||
        l.MaxRecordedBytesPerDay is not null || l.MaxSessionMinutes is not null || l.MaxSessionBytes is not null ||
        l.MaxSceneUploadBytes is not null || l.MaxRevisionsPerScene is not null || l.RetentionDays is not null;

    private static LimitsView LimitsViewOf(AppSettings d, UserLimits? o)
    {
        static LimitValue V(long def, long? over) => new(def, over, over ?? def);
        return new LimitsView(
            V(d.StorageBytes, o?.StorageBytes),
            V(d.MaxProjects, o?.MaxProjects),
            V(d.MaxConcurrentRecordings, o?.MaxConcurrentRecordings),
            V(d.MaxSessionsPerDay, o?.MaxSessionsPerDay),
            V(d.MaxRecordedBytesPerDay, o?.MaxRecordedBytesPerDay),
            V(d.MaxSessionMinutes, o?.MaxSessionMinutes),
            V(d.MaxSessionBytes, o?.MaxSessionBytes),
            V(d.MaxSceneUploadBytes, o?.MaxSceneUploadBytes),
            V(d.MaxRevisionsPerScene, o?.MaxRevisionsPerScene),
            V(d.RetentionDays, o?.RetentionDays));
    }

    /// <summary>
    /// Creates an account for the address with a random, unusable password and emails an invitation carrying a 72-hour invite
    /// code: the person chooses their password and accepts the terms through <c>POST /auth/invite/accept</c>. Works while registration is closed.
    /// </summary>
    public static async Task<IResult> InviteAsync(
        InviteRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db, EmailQueue emails, ServerConfig config)
    {
        if (!AuthEndpoints.TryNormalizeEmail(request.Email, out string email))
        {
            return Results.BadRequest("A valid email is required.");
        }

        if (await db.Users.AnyAsync(u => u.Email == email))
        {
            return Results.Conflict("An account with this email already exists.");
        }

        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = email,
            // Nobody knows it, so the account can only be entered by setting a new password with the emailed code.
            PasswordHash = PasswordHasher.Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.Users.Add(user);
        AuditLog.Add(db, ActorId(principal), AuditLog.AdminUserInvite, user.Id.ToString(), $"invited {email}");
        await db.SaveChangesAsync();

        string? code = await EmailCodes.IssueAsync(db, config, email, EmailCodePurpose.Invite);
        if (code is not null)
        {
            emails.Enqueue(EmailTemplates.Invite(email, code));
        }

        return Results.Created($"/api/admin/users/{user.Id}", new InviteResponse(user.Id, user.Email, user.CreatedAtUtc));
    }

    /// <summary>
    /// Issues a fresh 72-hour invitation code to an account that never accepted the terms (an invitation nobody answered), and emails it. The
    /// older codes stop working. 404 for an unknown account; 409 once the account accepted the terms (it has a password of its own) or for
    /// the admin account.
    /// </summary>
    public static async Task<IResult> ReinviteAsync(
        Guid id, ClaimsPrincipal principal, MoodyBluesDbContext db, EmailQueue emails, ServerConfig config)
    {
        User? user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
        if (user is null)
        {
            return Results.NotFound();
        }

        if (user.TermsAcceptedAtUtc is not null || user.IsAdmin)
        {
            return Results.Conflict("This account has already accepted its invitation.");
        }

        string? code = await EmailCodes.IssueAsync(db, config, user.Email, EmailCodePurpose.Invite);
        if (code is null)
        {
            return Results.Json("An invitation was sent to this address a moment ago, or too many were sent today. Try again later.", statusCode: StatusCodes.Status429TooManyRequests);
        }

        AuditLog.Add(db, ActorId(principal), AuditLog.AdminUserReinvite, user.Id.ToString(), $"re-sent the invitation to {user.Email}");
        await db.SaveChangesAsync();
        emails.Enqueue(EmailTemplates.Invite(user.Email, code));
        return Results.Ok(new InviteResponse(user.Id, user.Email, user.CreatedAtUtc));
    }

    public static async Task<IResult> SetLimitsAsync(
        Guid id, SetLimitsRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db, IMemoryCache cache)
    {
        User? user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
        if (user is null)
        {
            return Results.NotFound();
        }

        long?[] values =
        [
            request.StorageBytes, request.MaxProjects, request.MaxConcurrentRecordings, request.MaxSessionsPerDay, request.MaxRecordedBytesPerDay,
            request.MaxSessionMinutes, request.MaxSessionBytes, request.MaxSceneUploadBytes, request.MaxRevisionsPerScene, request.RetentionDays,
        ];
        if (values.Any(v => v < 0))
        {
            return Results.BadRequest("Limits cannot be negative. Use 0 for unlimited, or leave a field empty to use the default.");
        }

        string note = request.Note?.Trim() ?? string.Empty;
        if (note.Length > 1000)
        {
            return Results.BadRequest("The note can be at most 1000 characters.");
        }

        UserLimits? row = await db.UserLimits.FirstOrDefaultAsync(l => l.UserId == id);
        UserLimits before = row is null ? new UserLimits { UserId = id } : Clone(row);
        if (row is null)
        {
            row = new UserLimits { UserId = id };
            db.UserLimits.Add(row);
        }

        row.StorageBytes = request.StorageBytes;
        row.MaxProjects = request.MaxProjects;
        row.MaxConcurrentRecordings = request.MaxConcurrentRecordings;
        row.MaxSessionsPerDay = request.MaxSessionsPerDay;
        row.MaxRecordedBytesPerDay = request.MaxRecordedBytesPerDay;
        row.MaxSessionMinutes = request.MaxSessionMinutes;
        row.MaxSessionBytes = request.MaxSessionBytes;
        row.MaxSceneUploadBytes = request.MaxSceneUploadBytes;
        row.MaxRevisionsPerScene = request.MaxRevisionsPerScene;
        row.RetentionDays = request.RetentionDays;
        row.Note = note;
        row.UpdatedAtUtc = DateTime.UtcNow;
        row.UpdatedByUserId = ActorId(principal);

        string diff = Diff(
            ("storageBytes", before.StorageBytes, row.StorageBytes),
            ("maxProjects", before.MaxProjects, row.MaxProjects),
            ("maxConcurrentRecordings", before.MaxConcurrentRecordings, row.MaxConcurrentRecordings),
            ("maxSessionsPerDay", before.MaxSessionsPerDay, row.MaxSessionsPerDay),
            ("maxRecordedBytesPerDay", before.MaxRecordedBytesPerDay, row.MaxRecordedBytesPerDay),
            ("maxSessionMinutes", before.MaxSessionMinutes, row.MaxSessionMinutes),
            ("maxSessionBytes", before.MaxSessionBytes, row.MaxSessionBytes),
            ("maxSceneUploadBytes", before.MaxSceneUploadBytes, row.MaxSceneUploadBytes),
            ("maxRevisionsPerScene", before.MaxRevisionsPerScene, row.MaxRevisionsPerScene),
            ("retentionDays", before.RetentionDays, row.RetentionDays));
        if (before.Note != note)
        {
            diff += (diff.Length > 0 ? "; " : "") + "note updated";
        }

        AuditLog.Add(db, ActorId(principal), AuditLog.AdminUserLimits, id.ToString(), $"{user.Email}: {(diff.Length > 0 ? diff : "no change")}");
        await db.SaveChangesAsync();
        Limits.Invalidate(cache);

        return Results.Ok(await BuildDetailAsync(db, cache, user));
    }

    private static UserLimits Clone(UserLimits l) => new()
    {
        UserId = l.UserId,
        StorageBytes = l.StorageBytes,
        MaxProjects = l.MaxProjects,
        MaxConcurrentRecordings = l.MaxConcurrentRecordings,
        MaxSessionsPerDay = l.MaxSessionsPerDay,
        MaxRecordedBytesPerDay = l.MaxRecordedBytesPerDay,
        MaxSessionMinutes = l.MaxSessionMinutes,
        MaxSessionBytes = l.MaxSessionBytes,
        MaxSceneUploadBytes = l.MaxSceneUploadBytes,
        MaxRevisionsPerScene = l.MaxRevisionsPerScene,
        RetentionDays = l.RetentionDays,
        Note = l.Note,
    };

    /// <summary>"name: old -> new" for each changed value, with "default" for none.</summary>
    private static string Diff(params (string Name, long? Old, long? New)[] fields) =>
        string.Join("; ", fields.Where(f => f.Old != f.New).Select(f => $"{f.Name}: {f.Old?.ToString() ?? "default"} -> {f.New?.ToString() ?? "default"}"));

    // ---- suspension and deletion --------------------------------------------------------------

    public static async Task<IResult> SuspendAsync(
        Guid id, SuspendRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db, IMemoryCache cache, ActiveConnections connections)
    {
        User? user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null)
        {
            return Results.NotFound();
        }

        if (user.IsAdmin || id == ActorId(principal))
        {
            return Results.Conflict("The admin account cannot be suspended.");
        }

        string reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length is 0 or > 500)
        {
            return Results.BadRequest("A reason of 1-500 characters is required.");
        }

        user.SuspendedAtUtc = DateTime.UtcNow;
        user.SuspendedReason = reason;
        AuditLog.Add(db, ActorId(principal), AuditLog.AdminUserSuspend, id.ToString(), $"suspended {user.Email}: {reason}");

        // The new stamp ends the account's access tokens at once; the refresh tokens go with them.
        await SecurityStamps.RotateAsync(db, cache, id);
        await RefreshTokens.RevokeAllAsync(db, id);

        List<Guid> live = await db.Sessions
            .Where(s => s.Status == SessionStatus.Recording && db.Projects.Any(p => p.Id == s.ProjectId && p.UserId == id))
            .Select(s => s.Id)
            .ToListAsync();
        connections.Abort(live);

        return Results.Ok(Summary(user));
    }

    public static async Task<IResult> UnsuspendAsync(Guid id, ClaimsPrincipal principal, MoodyBluesDbContext db, IMemoryCache cache)
    {
        User? user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null)
        {
            return Results.NotFound();
        }

        user.SuspendedAtUtc = null;
        user.SuspendedReason = null;
        AuditLog.Add(db, ActorId(principal), AuditLog.AdminUserUnsuspend, id.ToString(), $"restored {user.Email}");
        await SecurityStamps.RotateAsync(db, cache, id);
        await RefreshTokens.RevokeAllAsync(db, id);
        return Results.Ok(Summary(user));
    }

    /// <summary>Deletes the account and everything it owns. Needs the admin's password. The admin account cannot be deleted.</summary>
    public static async Task<IResult> DeleteUserAsync(
        Guid id,
        PasswordRequest request,
        HttpContext httpContext,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db,
        IMemoryCache cache,
        StoragePaths paths,
        ActiveConnections connections,
        ServerConfig config,
        LoginThrottle throttle)
    {
        if (await ReauthenticateAsync(request.Password, httpContext, principal, db, config, throttle) is { } denied)
        {
            return denied;
        }

        User? user = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (user is null)
        {
            return Results.NotFound();
        }

        if (user.IsAdmin || id == ActorId(principal))
        {
            return Results.Conflict("The admin account cannot be deleted.");
        }

        DeletionResult result = await AccountDeletion.DeleteAsync(db, cache, paths, connections, user, ActorId(principal)!.Value);
        return Results.Ok(result);
    }

    /// <summary>
    /// Re-checks the signed-in admin's password for a destructive action, with the sign-in throttle. Returns the error
    /// to answer with, or null when the password is right. Wrong is 403, because 401 makes the dashboard sign out.
    /// </summary>
    private static async Task<IResult?> ReauthenticateAsync(
        string? password, HttpContext httpContext, ClaimsPrincipal principal, MoodyBluesDbContext db, ServerConfig config, LoginThrottle throttle)
    {
        Guid? actor = ActorId(principal);
        User? admin = actor is null ? null : await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == actor);
        return admin is null ? Results.Unauthorized() : Reauthentication.Check(password, httpContext, admin, config, throttle);
    }

    // ---- settings -----------------------------------------------------------------------------

    public static async Task<IResult> GetSettingsAsync(MoodyBluesDbContext db, IMemoryCache cache) =>
        Results.Ok(await SettingsResponseAsync(db, cache));

    private static async Task<AdminSettingsResponse> SettingsResponseAsync(MoodyBluesDbContext db, IMemoryCache cache)
    {
        AppSettings s = await Limits.SettingsAsync(db, cache);
        string? by = s.UpdatedByUserId is { } uid ? await db.Users.Where(u => u.Id == uid).Select(u => u.Email).FirstOrDefaultAsync() : null;
        return new AdminSettingsResponse(
            s.RegistrationOpen, s.StorageBytes, s.MaxProjects, s.MaxConcurrentRecordings, s.MaxSessionsPerDay, s.MaxRecordedBytesPerDay,
            s.MaxSessionMinutes, s.MaxSessionBytes, s.MaxSceneUploadBytes, s.MaxRevisionsPerScene, s.RetentionDays, s.MinFreeDiskBytes,
            s.UpdatedAtUtc == default ? null : s.UpdatedAtUtc, by);
    }

    /// <summary>Changes the global defaults and the registration switch. Fields left out stay as they are. Needs the admin's password.</summary>
    public static async Task<IResult> UpdateSettingsAsync(
        UpdateSettingsRequest request,
        HttpContext httpContext,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db,
        IMemoryCache cache,
        ServerConfig config,
        LoginThrottle throttle)
    {
        if (await ReauthenticateAsync(request.Password, httpContext, principal, db, config, throttle) is { } denied)
        {
            return denied;
        }

        long?[] numbers =
        [
            request.StorageBytes, request.MaxProjects, request.MaxConcurrentRecordings, request.MaxSessionsPerDay, request.MaxRecordedBytesPerDay,
            request.MaxSessionMinutes, request.MaxSessionBytes, request.MaxSceneUploadBytes, request.MaxRevisionsPerScene, request.RetentionDays, request.MinFreeDiskBytes,
        ];
        if (numbers.Any(v => v < 0))
        {
            return Results.BadRequest("Limits cannot be negative. Use 0 for unlimited.");
        }

        AppSettings? row = await db.AppSettings.FirstOrDefaultAsync();
        if (row is null)
        {
            row = new AppSettings();
            db.AppSettings.Add(row);
        }

        var changes = new List<string>();
        void Set<T>(string name, T? value, T current, Action<T> apply) where T : struct, IEquatable<T>
        {
            if (value is { } v && !v.Equals(current))
            {
                changes.Add($"{name}: {current} -> {v}");
                apply(v);
            }
        }

        Set("registrationOpen", request.RegistrationOpen, row.RegistrationOpen, v => row.RegistrationOpen = v);
        Set("storageBytes", request.StorageBytes, row.StorageBytes, v => row.StorageBytes = v);
        Set("maxProjects", request.MaxProjects, row.MaxProjects, v => row.MaxProjects = v);
        Set("maxConcurrentRecordings", request.MaxConcurrentRecordings, row.MaxConcurrentRecordings, v => row.MaxConcurrentRecordings = v);
        Set("maxSessionsPerDay", request.MaxSessionsPerDay, row.MaxSessionsPerDay, v => row.MaxSessionsPerDay = v);
        Set("maxRecordedBytesPerDay", request.MaxRecordedBytesPerDay, row.MaxRecordedBytesPerDay, v => row.MaxRecordedBytesPerDay = v);
        Set("maxSessionMinutes", request.MaxSessionMinutes, row.MaxSessionMinutes, v => row.MaxSessionMinutes = v);
        Set("maxSessionBytes", request.MaxSessionBytes, row.MaxSessionBytes, v => row.MaxSessionBytes = v);
        Set("maxSceneUploadBytes", request.MaxSceneUploadBytes, row.MaxSceneUploadBytes, v => row.MaxSceneUploadBytes = v);
        Set("maxRevisionsPerScene", request.MaxRevisionsPerScene, row.MaxRevisionsPerScene, v => row.MaxRevisionsPerScene = v);
        Set("retentionDays", request.RetentionDays, row.RetentionDays, v => row.RetentionDays = v);
        Set("minFreeDiskBytes", request.MinFreeDiskBytes, row.MinFreeDiskBytes, v => row.MinFreeDiskBytes = v);

        row.UpdatedAtUtc = DateTime.UtcNow;
        row.UpdatedByUserId = ActorId(principal);
        AuditLog.Add(db, ActorId(principal), AuditLog.AdminSettings, "settings", changes.Count > 0 ? string.Join("; ", changes) : "no change");
        await db.SaveChangesAsync();
        Limits.Invalidate(cache);

        return Results.Ok(await SettingsResponseAsync(db, cache));
    }

    // ---- jobs ---------------------------------------------------------------------------------

    public static async Task<IResult> JobsAsync(MoodyBluesDbContext db)
    {
        var failedSessions = await db.Sessions.AsNoTracking()
            .Where(s => s.Status == SessionStatus.Failed)
            .OrderByDescending(s => s.CreatedAtUtc)
            .Take(100)
            .ToListAsync();
        var failedScenes = await db.SceneRevisions.AsNoTracking()
            .Where(r => r.Status == SceneProcessingStatus.Failed)
            .OrderByDescending(r => r.CreatedAtUtc)
            .Take(100)
            .ToListAsync();

        List<Guid> projectIds = failedSessions.Select(s => s.ProjectId).Concat(failedScenes.Select(r => r.ProjectId)).Distinct().ToList();
        var projects = await db.Projects.AsNoTracking().Where(p => projectIds.Contains(p.Id)).Select(p => new { p.Id, p.Name, p.UserId }).ToListAsync();
        List<Guid> ownerIds = projects.Select(p => p.UserId).Distinct().ToList();
        Dictionary<Guid, string> emails = await db.Users.AsNoTracking().Where(u => ownerIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Email);
        string? Owner(Guid projectId) => projects.FirstOrDefault(p => p.Id == projectId) is { } p ? emails.GetValueOrDefault(p.UserId) : null;
        string Name(Guid projectId) => projects.FirstOrDefault(p => p.Id == projectId)?.Name ?? string.Empty;

        return Results.Ok(new AdminJobsResponse(
            await AdminMetrics.QueueAsync(db),
            failedSessions.Select(s => new FailedSessionJob(s.Id, s.ProjectId, Name(s.ProjectId), Owner(s.ProjectId), s.SceneId, s.CreatedAtUtc, s.RawLogSizeBytes, s.ErrorMessage)).ToList(),
            failedScenes.Select(r => new FailedSceneJob(r.ProjectId, Name(r.ProjectId), Owner(r.ProjectId), r.SceneId, r.Hash, r.Version, r.CreatedAtUtc, r.RegistryReady, r.ErrorMessage)).ToList()));
    }

    /// <summary>Queues a failed session for another compile.</summary>
    public static async Task<IResult> RetrySessionAsync(Guid id, ClaimsPrincipal principal, MoodyBluesDbContext db, CompileWorkSignal signal)
    {
        Session? session = await db.Sessions.FirstOrDefaultAsync(s => s.Id == id);
        if (session is null)
        {
            return Results.NotFound();
        }

        if (session.Status != SessionStatus.Failed)
        {
            return Results.Conflict("Only a failed session can be retried.");
        }

        session.Status = SessionStatus.Queued;
        session.ErrorMessage = null;
        AuditLog.Add(db, ActorId(principal), AuditLog.AdminJobRetry, id.ToString(), $"requeued failed session of project {session.ProjectId}");
        await db.SaveChangesAsync();
        signal.Signal.Notify();
        return Results.Accepted();
    }

    /// <summary>Puts a scene version whose processing failed back in the queue.</summary>
    public static async Task<IResult> RetrySceneAsync(
        Guid projectId, string sceneId, string hash, ClaimsPrincipal principal, MoodyBluesDbContext db, SceneWorkSignal signal)
    {
        SceneRevision? revision = await db.SceneRevisions.FirstOrDefaultAsync(r => r.ProjectId == projectId && r.SceneId == sceneId && r.Hash == hash);
        if (revision is null)
        {
            return Results.NotFound();
        }

        if (revision.Status != SceneProcessingStatus.Failed)
        {
            return Results.Conflict("Only a scene version whose processing failed can be retried.");
        }

        revision.Status = SceneProcessingStatus.Pending;
        revision.ErrorMessage = null;
        AuditLog.Add(db, ActorId(principal), AuditLog.AdminJobRetry, $"{projectId}/{sceneId}", $"requeued failed scene version v{revision.Version}");
        await db.SaveChangesAsync();
        signal.Signal.Notify();
        return Results.Accepted();
    }

    // ---- audit --------------------------------------------------------------------------------

    /// <summary>
    /// The audit log, newest first. <c>actor</c> is the account that acted, <c>account</c> the account it concerns (entries about
    /// it, its projects or by it), <c>action</c> an exact action name; <c>from</c>/<c>to</c> bound the time.
    /// </summary>
    public static async Task<IResult> AuditAsync(
        Guid? actor, string? action, Guid? account, DateTime? from, DateTime? to, int? page, int? pageSize, MoodyBluesDbContext db)
    {
        int size = Math.Clamp(pageSize ?? 50, 1, 200);
        int pageNumber = Math.Max(1, page ?? 1);
        AuditListResponse result = await QueryAuditAsync(db, actor, action, account, from, to, (pageNumber - 1) * size, size);
        return Results.Ok(result with { Page = pageNumber, PageSize = size });
    }

    private static async Task<AuditListResponse> QueryAuditAsync(
        MoodyBluesDbContext db, Guid? actor, string? action, Guid? account, DateTime? from, DateTime? to, int skip, int take)
    {
        IQueryable<AuditEvent> query = db.AuditEvents.AsNoTracking();
        if (actor is { } a)
        {
            query = query.Where(e => e.UserId == a);
        }

        if (!string.IsNullOrWhiteSpace(action))
        {
            string name = action.Trim();
            query = query.Where(e => e.Action == name);
        }

        if (account is { } acct)
        {
            List<string> ids = await db.Projects.Where(p => p.UserId == acct).Select(p => p.Id.ToString()).ToListAsync();
            ids.Add(acct.ToString());
            query = query.Where(e => e.UserId == acct || (e.Target.Length >= 36 && ids.Contains(e.Target.Substring(0, 36))));
        }

        if (from is { } f)
        {
            DateTime start = UtcTime.Normalize(f);
            query = query.Where(e => e.AtUtc >= start);
        }

        if (to is { } t)
        {
            DateTime end = UtcTime.Normalize(t);
            query = query.Where(e => e.AtUtc <= end);
        }

        int total = await query.CountAsync();
        List<AuditEvent> events = await query.OrderByDescending(e => e.AtUtc).Skip(skip).Take(take).ToListAsync();
        List<Guid> actorIds = events.Where(e => e.UserId is not null).Select(e => e.UserId!.Value).Distinct().ToList();
        Dictionary<Guid, string> emails = await db.Users.AsNoTracking().Where(u => actorIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Email);

        return new AuditListResponse(
            events.Select(e => new AuditEntry(e.Id, e.AtUtc, e.UserId, e.UserId is { } u ? emails.GetValueOrDefault(u) : null, e.Action, e.Target, e.Detail)).ToList(),
            total,
            1,
            take);
    }
}
