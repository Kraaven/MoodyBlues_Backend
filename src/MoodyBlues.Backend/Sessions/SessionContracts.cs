using System.Text.Json;
using MoodyBlues.Backend.Compiler;
using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Sessions;

public sealed record SessionSummaryResponse(
    Guid Id,
    string SceneId,
    string SceneHash,
    DateTime CreatedAtUtc,
    SessionStatus Status,
    bool EndedCleanly,
    double DurationSeconds,
    int ObjectCount,
    int SpawnCount,
    long KeyframeCount,
    long ReplaySizeBytes,
    long RawLogSizeBytes,
    /// <summary>The scene version the session was recorded in, or null while that version has not been uploaded.</summary>
    int? SceneVersion,
    string? ErrorMessage,
    int InfoLogCount,
    int WarningLogCount,
    int ErrorLogCount,
    /// <summary>The session's activity glyph; null until the session is Ready.</summary>
    SessionActivity? Activity,
    bool IsPublic,
    string? ShareToken,
    /// <summary>When the public link stops working; null = never. A link past this time answers 404.</summary>
    DateTime? ShareExpiresAtUtc,
    /// <summary>The owner's "Keep": a pinned session is never deleted by retention.</summary>
    bool Pinned,
    /// <summary>When retention will delete the session; null when it is kept forever (retention off, pinned, or not finished).</summary>
    DateTime? DeleteAfterUtc,
    SessionMetadataView Metadata);

/// <summary>What the game said about the run at handshake. Every field may be null / empty.</summary>
public sealed record SessionMetadataView(string? BuildVersion, string? Platform, string? UnityVersion, string? Label, IReadOnlyList<string> Tags);

public sealed record SessionDetailResponse(
    Guid Id,
    Guid ProjectId,
    string SceneId,
    string SceneHash,
    DateTime CreatedAtUtc,
    DateTime LastActivityUtc,
    SessionStatus Status,
    bool EndedCleanly,
    int ConnectionCount,
    double DurationSeconds,
    int ObjectCount,
    int SpawnCount,
    long KeyframeCount,
    long ReplaySizeBytes,
    long RawLogSizeBytes,
    long DeltaPromotions,
    long HardClamps,
    long DroppedEvents,
    long RotationWidenings,
    int CompilerVersion,
    DateTime? CompiledAtUtc,
    string? ErrorMessage,
    int InfoLogCount,
    int WarningLogCount,
    int ErrorLogCount,
    SessionActivity? Activity,
    bool IsPublic,
    string? ShareToken,
    /// <summary>This link's viewer settings, an opaque JSON object the frontend owns; null until set.</summary>
    JsonElement? ShareSettings,
    DateTime? ShareExpiresAtUtc,
    bool Pinned,
    DateTime? DeleteAfterUtc,
    SessionMetadataView Metadata,
    bool ShareIncludeNotes,
    bool ShareAllowEmbed);

/// <summary>
/// The session as an anonymous visitor sees it: <see cref="SessionDetailResponse"/> without the internal
/// project id, the public flag, the share token and the compiler version.
/// </summary>
public sealed record SharedSessionDetail(
    Guid Id,
    string SceneId,
    string SceneHash,
    DateTime CreatedAtUtc,
    DateTime LastActivityUtc,
    SessionStatus Status,
    bool EndedCleanly,
    int ConnectionCount,
    double DurationSeconds,
    int ObjectCount,
    int SpawnCount,
    long KeyframeCount,
    long ReplaySizeBytes,
    long RawLogSizeBytes,
    long DeltaPromotions,
    long HardClamps,
    long DroppedEvents,
    long RotationWidenings,
    DateTime? CompiledAtUtc,
    string? ErrorMessage,
    int InfoLogCount,
    int WarningLogCount,
    int ErrorLogCount,
    SessionActivity? Activity,
    SessionMetadataView Metadata);

/// <summary>
/// Body of <c>PUT /api/sessions/{id}/sharing</c>. <c>ExpiresInDays</c> is 7, 30 or null (never); it only applies when <c>IsPublic</c> is true,
/// and sending it again while public sets a new expiry counted from now. <c>IncludeNotes</c> and <c>AllowEmbed</c> keep their stored value when omitted (null).
/// </summary>
public sealed record SharingRequest(bool IsPublic, int? ExpiresInDays = null, bool? IncludeNotes = null, bool? AllowEmbed = null);

public sealed record SharingResponse(bool IsPublic, string? ShareToken, DateTime? ShareExpiresAtUtc, bool IncludeNotes, bool AllowEmbed);

/// <summary>Body of <c>PUT /api/sessions/{id}/pin</c>.</summary>
public sealed record PinRequest(bool Pinned);

public sealed record PinResponse(bool Pinned, DateTime? DeleteAfterUtc);

/// <summary>Body of the settings PUTs: a JSON object, or null to clear.</summary>
public sealed record ShareSettingsRequest(JsonElement? Settings);

public sealed record ShareSettingsResponse(JsonElement? Settings);

/// <summary>
/// What the anonymous share page needs: the session plus the names it displays, and the viewer
/// settings in force (the link's own, else the project's defaults, else null for the built-in default).
/// </summary>
public sealed record SharedSessionResponse(
    SharedSessionDetail Session,
    string ProjectName,
    string SceneName,
    int? SceneVersion,
    JsonElement? Settings,
    /// <summary>True when the owner allows this link to be framed; the frontend's /embed route refuses otherwise.</summary>
    bool AllowEmbed,
    /// <summary>The timeline notes when the owner chose to share them (possibly empty); null when notes are not shared.</summary>
    IReadOnlyList<SharedNote>? Notes);

/// <summary>A note as an anonymous viewer sees it: no author.</summary>
public sealed record SharedNote(Guid Id, double TimeSec, string Text, DateTime CreatedAtUtc);

/// <summary>A timeline note as its owner sees it.</summary>
public sealed record NoteResponse(Guid Id, Guid SessionId, double TimeSec, string Text, DateTime CreatedAtUtc, DateTime UpdatedAtUtc);

/// <summary>Body of <c>POST</c> and <c>PUT /api/sessions/{id}/notes</c>: where in the replay, and what (1-2000 characters).</summary>
public sealed record NoteRequest(double TimeSec, string? Text);

/// <summary>One row of the project-wide recordings table.</summary>
public sealed record ProjectSessionItem(
    Guid Id,
    string SceneId,
    string SceneName,
    int? SceneVersion,
    DateTime CreatedAtUtc,
    SessionStatus Status,
    bool EndedCleanly,
    double DurationSeconds,
    long ReplaySizeBytes,
    long RawLogSizeBytes,
    int InfoLogCount,
    int WarningLogCount,
    int ErrorLogCount,
    string? ErrorMessage,
    bool IsPublic,
    bool Pinned,
    DateTime? DeleteAfterUtc,
    int NoteCount,
    SessionMetadataView Metadata);

public sealed record ProjectSessionPage(IReadOnlyList<ProjectSessionItem> Items, int Total, int Page, int PageSize);

/// <summary>Body of <c>POST /api/projects/{id}/sessions/delete</c>.</summary>
public sealed record BulkDeleteSessionsRequest(IReadOnlyList<Guid>? SessionIds);

public sealed record SkippedSession(Guid Id, string Reason);

/// <summary><c>Deleted</c> are gone; <c>Skipped</c> were left alone: reason <c>recordingOrCompiling</c> or <c>notFound</c> (unknown, or not in this project).</summary>
public sealed record BulkDeleteSessionsResponse(IReadOnlyList<Guid> Deleted, IReadOnlyList<SkippedSession> Skipped);
