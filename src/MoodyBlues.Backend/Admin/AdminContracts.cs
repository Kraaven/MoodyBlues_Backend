using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Admin;

// JSON contracts of /api/admin (camelCase). Sizes are bytes. A limit of 0 means unlimited.

/// <summary>One limit as the admin sees it: the global default, the account's override (null = none) and what is enforced.</summary>
public sealed record LimitValue(long Default, long? Override, long Effective);

/// <summary>Every per-account limit with its default, override and effective value.</summary>
public sealed record LimitsView(
    LimitValue StorageBytes,
    LimitValue MaxProjects,
    LimitValue MaxConcurrentRecordings,
    LimitValue MaxSessionsPerDay,
    LimitValue MaxRecordedBytesPerDay,
    LimitValue MaxSessionMinutes,
    LimitValue MaxSessionBytes,
    LimitValue MaxSceneUploadBytes,
    LimitValue MaxRevisionsPerScene,
    LimitValue RetentionDays);

/// <summary>
/// Body of <c>PUT /api/admin/users/{id}/limits</c>. Replaces the account's whole override set: a field that is
/// null or missing clears that override (the default applies again); 0 means unlimited. <c>Note</c> is the admin's reason.
/// </summary>
public sealed record SetLimitsRequest(
    long? StorageBytes,
    int? MaxProjects,
    int? MaxConcurrentRecordings,
    int? MaxSessionsPerDay,
    long? MaxRecordedBytesPerDay,
    int? MaxSessionMinutes,
    long? MaxSessionBytes,
    long? MaxSceneUploadBytes,
    int? MaxRevisionsPerScene,
    int? RetentionDays,
    string? Note);

public sealed record SuspendRequest(string? Reason);

/// <summary>Actions that destroy data or change every account's limits repeat the admin's password.</summary>
public sealed record PasswordRequest(string? Password);

public sealed record InviteRequest(string? Email);

public sealed record InviteResponse(Guid Id, string Email, DateTime CreatedAtUtc);

public sealed record AccountSummary(
    Guid Id,
    string Email,
    UserRole Role,
    DateTime CreatedAtUtc,
    DateTime? LastLoginAtUtc,
    DateTime? SuspendedAtUtc,
    string? SuspendedReason);

/// <summary>An account's row in the account table.</summary>
public sealed record AdminUserRow(
    Guid Id,
    string Email,
    UserRole Role,
    DateTime CreatedAtUtc,
    DateTime? LastLoginAtUtc,
    DateTime? SuspendedAtUtc,
    int Projects,
    int Scenes,
    int Uploads,
    int Sessions,
    long StorageBytes,
    long StorageLimitBytes,
    int SessionsLast24h,
    bool HasLimitOverrides);

public sealed record AdminUserListResponse(IReadOnlyList<AdminUserRow> Items, int Total, int Page, int PageSize);

public sealed record AccountUsageView(
    int Projects,
    int Scenes,
    int Uploads,
    int Sessions,
    long StorageBytes,
    long SceneBytes,
    long RawLogBytes,
    long ReplayBytes,
    int RecordingNow,
    int SessionsLast24h,
    long RecordedBytesLast24h);

public sealed record AdminProjectRow(
    Guid Id,
    string Name,
    DateTime CreatedAtUtc,
    bool RecordingPaused,
    int Scenes,
    int Uploads,
    int Sessions,
    long StorageBytes);

public sealed record AuditEntry(Guid Id, DateTime AtUtc, Guid? ActorUserId, string? ActorEmail, string Action, string Target, string Detail);

public sealed record AdminUserDetailResponse(
    AccountSummary User,
    AccountUsageView Usage,
    LimitsView Limits,
    string Note,
    DateTime? LimitsUpdatedAtUtc,
    IReadOnlyList<AdminProjectRow> Projects,
    IReadOnlyList<AuditEntry> RecentAudit);

/// <summary>The global defaults and the registration switch.</summary>
public sealed record AdminSettingsResponse(
    bool RegistrationOpen,
    long StorageBytes,
    int MaxProjects,
    int MaxConcurrentRecordings,
    int MaxSessionsPerDay,
    long MaxRecordedBytesPerDay,
    int MaxSessionMinutes,
    long MaxSessionBytes,
    long MaxSceneUploadBytes,
    int MaxRevisionsPerScene,
    int RetentionDays,
    long MinFreeDiskBytes,
    DateTime? UpdatedAtUtc,
    string? UpdatedByEmail);

/// <summary>
/// Body of <c>PUT /api/admin/settings</c>. A field that is null or missing is left unchanged. <c>Password</c> is the
/// admin's own password, required because the change applies to every account.
/// </summary>
public sealed record UpdateSettingsRequest(
    string? Password,
    bool? RegistrationOpen,
    long? StorageBytes,
    int? MaxProjects,
    int? MaxConcurrentRecordings,
    int? MaxSessionsPerDay,
    long? MaxRecordedBytesPerDay,
    int? MaxSessionMinutes,
    long? MaxSessionBytes,
    long? MaxSceneUploadBytes,
    int? MaxRevisionsPerScene,
    int? RetentionDays,
    long? MinFreeDiskBytes);

public sealed record StorageBreakdown(long TotalBytes, long SceneBytes, long RawLogBytes, long ReplayBytes);

/// <summary>The volume the data lives on (the one with less free space, when scenes and sessions are on different ones).</summary>
public sealed record DiskView(long? TotalBytes, long? FreeBytes, long MinFreeBytes);


public sealed record AccountCounts(int Total, int Suspended, int New7d, int New30d, int Active7d, int Active30d);

public sealed record QueueView(
    int Queued,
    int Compiling,
    int WaitingForScene,
    int FailedSessions,
    int ScenesPending,
    int ScenesProcessing,
    int ScenesFailed);

/// <summary>
/// One day of the 30-day charts. The storage figures come from the daily snapshots and are null for a day without one;
/// today's are live. Signups, sessions and uploads are counted from the data itself.
/// </summary>
public sealed record DailyPoint(
    DateOnly Day,
    long? StorageBytes,
    long? SceneBytes,
    long? RawLogBytes,
    long? ReplayBytes,
    int Signups,
    int Sessions,
    int Uploads);

public sealed record AdminOverviewResponse(
    StorageBreakdown Storage,
    DiskView Disk,
    AccountCounts Accounts,
    int Projects,
    int Scenes,
    int Uploads,
    int Sessions,
    int RecordingsLive,
    QueueView Queue,
    IReadOnlyList<DailyPoint> Daily,
    /// <summary>When the last successful backup finished, from the status file the backup job writes; null when unknown (no file configured, or never run).</summary>
    DateTime? LastBackupUtc);

public sealed record FailedSessionJob(
    Guid SessionId,
    Guid ProjectId,
    string ProjectName,
    string? OwnerEmail,
    string SceneId,
    DateTime CreatedAtUtc,
    long RawLogSizeBytes,
    string? ErrorMessage);

public sealed record FailedSceneJob(
    Guid ProjectId,
    string ProjectName,
    string? OwnerEmail,
    string SceneId,
    string Hash,
    int Version,
    DateTime CreatedAtUtc,
    bool RegistryReady,
    string? ErrorMessage);

public sealed record AdminJobsResponse(QueueView Queue, IReadOnlyList<FailedSessionJob> FailedSessions, IReadOnlyList<FailedSceneJob> FailedScenes);

public sealed record AuditListResponse(IReadOnlyList<AuditEntry> Items, int Total, int Page, int PageSize);
