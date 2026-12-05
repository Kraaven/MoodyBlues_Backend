namespace MoodyBlues.Backend.Data;

/// <summary>
/// A dashboard project belonging to a <see cref="User"/>. <see cref="Id"/> keys scenes, sessions
/// and storage paths, and appears in dashboard routes. Unity never sends it; its record or
/// upload key identifies the project instead.
/// </summary>
public sealed class Project
{
    public required Guid Id { get; set; }

    public required Guid UserId { get; set; }

    public required string Name { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>
    /// SHA-256 (hex) of the project's record key (<c>mbr_</c>). The key ships inside game builds and
    /// lets a client start sessions and stream into them, nothing else. This hash (unique, indexed) is how
    /// the project is found.
    /// </summary>
    public required string RecordKeyHash { get; set; }

    /// <summary>The record key itself, encrypted by <see cref="IngestKeyProtector"/>, so the dashboard can show the connection string at any time.</summary>
    public required string RecordKeyEncrypted { get; set; }

    /// <summary>The record key's first characters, so the dashboard can show which key is active.</summary>
    public required string RecordKeyPrefix { get; set; }

    public required DateTime RecordKeyCreatedAtUtc { get; set; }

    /// <summary>
    /// SHA-256 (hex) of the project's upload key (<c>mbu_</c>). It stays on developer machines and CI,
    /// never in a build, and is the only key that may upload scenes.
    /// </summary>
    public required string UploadKeyHash { get; set; }

    /// <summary>The upload key itself, encrypted by <see cref="IngestKeyProtector"/>.</summary>
    public required string UploadKeyEncrypted { get; set; }

    public required string UploadKeyPrefix { get; set; }

    public required DateTime UploadKeyCreatedAtUtc { get; set; }

    /// <summary>
    /// The owner's kill switch for a leaked record key: while true, handshakes and new stream
    /// connections for this project are refused (live streams are closed when it is switched on).
    /// </summary>
    public bool RecordingPaused { get; set; }

    /// <summary>
    /// The project's template for share-viewer settings, an opaque JSON object owned by the frontend
    /// (<see cref="Sessions.ShareSettingsDocument"/> validates it). Null means the viewer's built-in default.
    /// A session that becomes public copies it; editing it never changes existing links.
    /// </summary>
    public string? ShareDefaultsJson { get; set; }

    /// <summary>First time a connection key of this project was used successfully (connection test, handshake, scene check or upload). Drives the getting-started checklist.</summary>
    public DateTime? FirstConnectionAtUtc { get; set; }

    /// <summary>Email the owner when a replay finishes: off, failures only, or every finished replay.</summary>
    public ReplayNotifyMode NotifyOnReplay { get; set; } = ReplayNotifyMode.Off;

    /// <summary>When the last replay notification email for this project was queued; at most one per <see cref="Compiler.ReplayNotifications.Debounce"/>.</summary>
    public DateTime? LastReplayNotifiedAtUtc { get; set; }
}

public enum ReplayNotifyMode
{
    Off = 0,
    Failures = 1,
    All = 2,
}
