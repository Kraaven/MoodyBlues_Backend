namespace MoodyBlues.Backend.Data;

/// <summary>
/// One account's limit overrides, set by an admin. Each property is either null (the account uses the
/// <see cref="AppSettings"/> default) or a value that replaces it; 0 means unlimited. One row per account that has any
/// override or a note.
/// </summary>
public sealed class UserLimits
{
    public required Guid UserId { get; set; }

    public long? StorageBytes { get; set; }

    public int? MaxProjects { get; set; }

    public int? MaxConcurrentRecordings { get; set; }

    public int? MaxSessionsPerDay { get; set; }

    public long? MaxRecordedBytesPerDay { get; set; }

    public int? MaxSessionMinutes { get; set; }

    public long? MaxSessionBytes { get; set; }

    public long? MaxSceneUploadBytes { get; set; }

    public int? MaxRevisionsPerScene { get; set; }

    public int? RetentionDays { get; set; }

    /// <summary>Why the account has these overrides; only admins see it.</summary>
    public string Note { get; set; } = string.Empty;

    public DateTime UpdatedAtUtc { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}
