namespace MoodyBlues.Backend.Ingest;

/// <summary>
/// Body of <c>POST /handshake</c> (Unity Spec 13.1). camelCase JSON; field names must match the
/// Unity client's <c>HandshakeContracts.cs</c> exactly. The project comes from the record key.
/// </summary>
/// <remarks>
/// The optional fields describe the run: <c>buildVersion</c>, <c>platform</c>, <c>unityVersion</c> and <c>label</c> are strings of at most 100
/// characters, <c>tags</c> holds at most 20 strings of at most 40 characters. Sending them again on a retried handshake replaces what was stored.
/// </remarks>
public sealed record HandshakeRequest(
    string SceneId,
    string SceneHash,
    string SessionId,
    string? BuildVersion = null,
    string? Platform = null,
    string? UnityVersion = null,
    string? Label = null,
    string[]? Tags = null);

/// <summary>
/// Response of <c>POST /handshake</c>. <c>webSocketUrl</c> is opaque to the client, which opens it
/// with <c>streamToken</c> in the <c>X-MoodyBlues-Stream-Token</c> header. <c>sceneMissing</c> means the
/// server has no copy of this scene version: recording still works, and the replay waits until the
/// version is uploaded from the Editor (the record key cannot upload).
/// </summary>
public sealed record HandshakeResponse(string WebSocketUrl, string StreamToken, bool SceneMissing);

/// <summary>
/// Body of <c>POST /scenes/check</c> (Unity Spec 13). Field names must match the Unity client's
/// <c>SceneCheckRequest</c>.
/// </summary>
public sealed record SceneCheckRequest(string SceneId, string SceneHash);

/// <summary>Response of <c>POST /scenes/check</c>. <c>sceneUploadUrl</c> is set only when an upload is needed.</summary>
public sealed record SceneCheckResponse(bool SceneUploadRequired, string? SceneUploadUrl);

/// <summary>Response of <c>GET /connection</c>: the project the key belongs to and which kind of key it is.</summary>
public sealed record ConnectionResponse(string ProjectName, string KeyKind);
