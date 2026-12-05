using System.Text.Json;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Scenes;

namespace MoodyBlues.Backend.Projects;

public sealed record CreateProjectRequest(string Name);

/// <summary>Body of <c>PATCH /api/projects/{id}</c>; the name follows the same rules as when creating.</summary>
public sealed record RenameProjectRequest(string Name);

/// <summary>Body of <c>POST /api/projects/{id}/delete</c>: the project's current name, typed by the user to confirm.</summary>
public sealed record DeleteProjectRequest(string ConfirmName);

/// <summary>
/// A project in the dashboard's list. The key prefixes identify the active keys; the connection strings
/// are only in the detail response.
/// </summary>
public sealed record ProjectSummaryResponse(
    Guid Id,
    string Name,
    DateTime CreatedAtUtc,
    int SceneCount,
    string RecordKeyPrefix,
    DateTime RecordKeyCreatedAtUtc,
    string UploadKeyPrefix,
    DateTime UploadKeyCreatedAtUtc,
    bool RecordingPaused);

/// <summary>
/// One project. The connection strings are what the user pastes into Unity
/// (<c>https://mbr_...@host</c> for builds, <c>https://mbu_...@host</c> for the editor and CI); each is null
/// only when its stored key cannot be decrypted (the server's JWT secret changed), in which case rotating
/// that key shows a new one.
/// </summary>
public sealed record ProjectDetailResponse(
    Guid Id,
    string Name,
    DateTime CreatedAtUtc,
    IReadOnlyList<SceneResponse> Scenes,
    string RecordKeyPrefix,
    DateTime RecordKeyCreatedAtUtc,
    string UploadKeyPrefix,
    DateTime UploadKeyCreatedAtUtc,
    string? RecordConnectionString,
    string? UploadConnectionString,
    bool RecordingPaused,
    /// <summary>The template new share links copy, an opaque JSON object the frontend owns; null = the viewer's built-in default.</summary>
    JsonElement? ShareDefaults,
    ProjectUsageResponse Usage);

/// <summary>
/// The getting-started checklist of <c>GET /api/projects/{id}/onboarding</c>. Each step has a flag and the time it was first seen.
/// </summary>
public sealed record OnboardingResponse(
    bool ClientConnected,
    DateTime? ClientConnectedAtUtc,
    bool ConnectionStringSet,
    DateTime? ConnectionStringSetAtUtc,
    bool FirstSceneUploaded,
    DateTime? FirstSceneUploadedAtUtc,
    bool FirstSessionRecorded,
    DateTime? FirstSessionRecordedAtUtc);

/// <summary>Body of <c>PUT /api/projects/{id}/notifications</c> and its response: <c>off</c>, <c>failures</c> or <c>all</c>.</summary>
public sealed record NotificationSettingsRequest(string? NotifyOnReplay);

public sealed record NotificationSettingsResponse(string NotifyOnReplay);

/// <summary>A newly created record or upload key. The previous key of that kind stops working immediately.</summary>
public sealed record ProjectKeyResponse(string ConnectionString, string KeyPrefix, DateTime KeyCreatedAtUtc);

/// <summary>Body of <c>PUT /api/projects/{id}/recording</c>.</summary>
public sealed record SetRecordingRequest(bool Paused);

public sealed record RecordingStateResponse(bool RecordingPaused);
