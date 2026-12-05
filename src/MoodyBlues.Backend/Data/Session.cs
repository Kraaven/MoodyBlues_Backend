namespace MoodyBlues.Backend.Data;

/// <summary>Lifecycle of a recorded session.</summary>
public enum SessionStatus
{
    /// <summary>A Unity client is (or may still be) streaming. Reconnects append to the same session.</summary>
    Recording = 0,

    /// <summary>Recording is over; waiting for the compile worker (and for the scene registry, if not uploaded yet).</summary>
    Queued = 1,

    /// <summary>The compile worker is turning the raw log into a replay file.</summary>
    Compiling = 2,

    /// <summary>The replay file is available.</summary>
    Ready = 3,

    /// <summary>Compilation failed; see <see cref="Session.ErrorMessage"/>. The raw log is kept, so it can be recompiled.</summary>
    Failed = 4,

    /// <summary>
    /// Recording is over, but the scene version it was recorded in has not been uploaded. It waits
    /// indefinitely; uploading that version (from a build, the Unity menu, or the game) queues it.
    /// </summary>
    WaitingForScene = 5,
}

/// <summary>
/// One play session of a Unity game. Created by <c>POST /handshake</c>, filled by <c>/stream</c>
/// (raw wire bytes appended to <see cref="RawLogPath"/>), then compiled into a replay file
/// (<see cref="ReplayPath"/>) by the compile worker. The raw log is the source of truth: the replay
/// file can always be rebuilt from it.
/// </summary>
public sealed class Session
{
    public required Guid Id { get; set; }

    public required Guid ProjectId { get; set; }

    public required string SceneId { get; set; }

    /// <summary>Scene hash the client reported at handshake; selects the <see cref="SceneRevision"/> to replay against.</summary>
    public required string SceneHash { get; set; }

    /// <summary>The Unity client's per-run session GUID. A repeated handshake with the same value reuses this row.</summary>
    public required string ClientSessionId { get; set; }

    /// <summary>SHA-256 (hex) of the stream token the client sends in a header on the WebSocket upgrade. The token itself is never stored.</summary>
    public required string StreamTokenHash { get; set; }

    public SessionStatus Status { get; set; } = SessionStatus.Recording;

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>Last time a message arrived. Used to seal sessions whose client vanished without EndSession.</summary>
    public DateTime LastActivityUtc { get; set; }

    /// <summary>True once an EndSession event has been received. False means the recording was truncated.</summary>
    public bool EndedCleanly { get; set; }

    /// <summary>Number of WebSocket connections the client opened (1 + reconnects).</summary>
    public int ConnectionCount { get; set; }

    /// <summary>
    /// Path relative to SessionsDir of the raw wire log: the append-only plain file while recording,
    /// the brotli-compressed copy once the session has compiled.
    /// </summary>
    public required string RawLogPath { get; set; }

    public long RawLogSizeBytes { get; set; }

    /// <summary>Path relative to SessionsDir of the compiled, brotli-compressed replay file. Null until Ready.</summary>
    public string? ReplayPath { get; set; }

    /// <summary>Stored (compressed) size of the replay file.</summary>
    public long ReplaySizeBytes { get; set; }

    /// <summary>Size of the replay after decompression, sent as the decoded-length header so the dashboard can show download progress.</summary>
    public long ReplayDecodedSizeBytes { get; set; }

    public double DurationSeconds { get; set; }

    public int ObjectCount { get; set; }

    public int SpawnCount { get; set; }

    public long KeyframeCount { get; set; }

    /// <summary>Client-reported counters from EndSession (Unity Spec 6.1). HardClamps &gt; 0 means some transforms are wrong.</summary>
    public long DeltaPromotions { get; set; }

    public long HardClamps { get; set; }

    public long DroppedEvents { get; set; }

    /// <summary>Rotation channels the client had to widen from a narrower encoding (Unity Spec 6.1).</summary>
    public long RotationWidenings { get; set; }

    /// <summary>Developer logs in the compiled replay, per level (Unity Spec 6.7). 0 until compiled.</summary>
    public int InfoLogCount { get; set; }

    public int WarningLogCount { get; set; }

    public int ErrorLogCount { get; set; }

    /// <summary>
    /// The session's activity glyph (<see cref="Compiler.SessionActivity"/>) as JSON, computed by the
    /// compiler. Null until the session is Ready.
    /// </summary>
    public string? ActivityJson { get; set; }

    public int CompilerVersion { get; set; }

    public DateTime? CompiledAtUtc { get; set; }

    public string? ErrorMessage { get; set; }

    /// <summary>True while anyone holding <see cref="ShareToken"/> may view this session without signing in.</summary>
    public bool IsPublic { get; set; }

    /// <summary>
    /// Secret in the public share link (32 random bytes, base64url). Created when the session is first
    /// made public, kept when it is made private again (the link just stops working), replaced on reset.
    /// </summary>
    public string? ShareToken { get; set; }

    /// <summary>
    /// This link's share-viewer settings, an opaque JSON object owned by the frontend. Copied from the
    /// project's template when the session first becomes public; null until then, or when the template had none.
    /// </summary>
    public string? ShareSettingsJson { get; set; }

    /// <summary>When the public link stops working. Null: never. An expired link answers 404 like a disabled one; <see cref="IsPublic"/> stays as the owner set it.</summary>
    public DateTime? ShareExpiresAtUtc { get; set; }

    /// <summary>The owner's "Keep": a pinned session is never deleted by the retention job.</summary>
    public bool Pinned { get; set; }

    /// <summary>When the owner was emailed that this session is about to be deleted by retention; null until then. Makes the warning go out once.</summary>
    public DateTime? RetentionWarnedAtUtc { get; set; }

    /// <summary>Whether the share link also serves the session's timeline notes.</summary>
    public bool ShareIncludeNotes { get; set; }

    /// <summary>Whether the share link may be shown in an iframe (the frontend's /embed route refuses when false).</summary>
    public bool ShareAllowEmbed { get; set; }

    /// <summary>The game's build version as the client reported it at handshake (at most <see cref="SessionMetadata.MaxTextLength"/> characters).</summary>
    public string? BuildVersion { get; set; }

    /// <summary>The runtime platform the client reported (e.g. WindowsPlayer).</summary>
    public string? Platform { get; set; }

    public string? UnityVersion { get; set; }

    /// <summary>A free label the game set from code.</summary>
    public string? Label { get; set; }

    /// <summary>Developer tags set from game code: lowercase, trimmed, distinct, at most <see cref="SessionMetadata.MaxTags"/>.</summary>
    public string[] Tags { get; set; } = [];

    /// <summary>True from the moment the session finished building until the owner was told (see <see cref="Compiler.ReplayNotifications"/>).</summary>
    public bool NotificationPending { get; set; }
}

/// <summary>A note an owner pinned to a moment of a session's replay.</summary>
public sealed class Note
{
    public required Guid Id { get; set; }

    public required Guid SessionId { get; set; }

    public required Guid AuthorUserId { get; set; }

    /// <summary>Replay time the note is attached to, in seconds.</summary>
    public double TimeSec { get; set; }

    public required string Text { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}
