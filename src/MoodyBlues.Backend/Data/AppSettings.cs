namespace MoodyBlues.Backend.Data;

/// <summary>
/// The server-wide settings an admin edits at runtime (one row, <see cref="SingletonId"/>): whether new accounts may be
/// created, the default limit every account gets, and the free-disk reserve. Everything that used to be a
/// <c>MOODYBLUES_MAX_*</c> environment variable lives here. A limit of 0 means unlimited. Per-account overrides are
/// <see cref="UserLimits"/>; <see cref="Common.Limits"/> resolves the two. A missing row behaves as a row holding these defaults.
/// </summary>
public sealed class AppSettings
{
    public const int SingletonId = 1;

    private const long Mb = 1024L * 1024;
    private const long Gb = 1024L * Mb;

    public int Id { get; set; } = SingletonId;

    /// <summary>Whether anyone may register. Closed by default: accounts then come from an admin's invitation.</summary>
    public bool RegistrationOpen { get; set; }

    /// <summary>All scene and session files of one account, across all its projects.</summary>
    public long StorageBytes { get; set; } = 5 * Gb;

    /// <summary>Projects one account may own.</summary>
    public int MaxProjects { get; set; } = 10;

    /// <summary>Recordings in progress at the same time, across the account's projects.</summary>
    public int MaxConcurrentRecordings { get; set; } = 20;

    /// <summary>Sessions an account may start in any rolling 24 hours.</summary>
    public int MaxSessionsPerDay { get; set; } = 2000;

    /// <summary>Raw log bytes recorded by the sessions an account created in the last 24 hours.</summary>
    public long MaxRecordedBytesPerDay { get; set; } = 5 * Gb;

    /// <summary>Wall-clock length of one session, from its handshake.</summary>
    public int MaxSessionMinutes { get; set; } = 360;

    /// <summary>Raw log size of one session; the stream is closed once it is reached.</summary>
    public long MaxSessionBytes { get; set; } = 512 * Mb;

    /// <summary>One scene upload, measured after gzip decompression.</summary>
    public long MaxSceneUploadBytes { get; set; } = 512 * Mb;

    /// <summary>Stored versions of one scene, current and archived together.</summary>
    public int MaxRevisionsPerScene { get; set; } = 200;

    /// <summary>Days after which an unpinned, finished session (Ready or Failed) is deleted by the retention job. 0 keeps sessions forever.</summary>
    public int RetentionDays { get; set; }

    /// <summary>Server-wide: free space the data volumes keep. Below it uploads and recordings are refused. 0 disables the guard.</summary>
    public long MinFreeDiskBytes { get; set; } = 2 * Gb;

    public DateTime UpdatedAtUtc { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}
