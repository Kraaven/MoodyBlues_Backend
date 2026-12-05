using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Ingest;

namespace MoodyBlues.Backend.Data;

/// <summary>The two keys a project has. They differ in where they live and what they may do.</summary>
public enum ProjectKeyKind
{
    /// <summary>
    /// <c>mbr_</c>: ships inside game builds. Starts sessions (<c>POST /handshake</c>) and streams into them;
    /// cannot upload scenes.
    /// </summary>
    Record = 0,

    /// <summary>
    /// <c>mbu_</c>: stays on developer machines and CI. Uploads scenes (<c>POST /scenes/check</c>,
    /// <c>POST /scenes/{sceneId}</c>); cannot start sessions.
    /// </summary>
    Upload = 1,
}

/// <summary>
/// Who may use the Unity-facing endpoints (<c>/connection</c>, <c>/handshake</c>,
/// <c>/scenes/check</c>, scene upload). The caller sends one of the project's two keys in the
/// <see cref="HeaderName"/> header, and the key alone identifies the project and what the caller may do:
/// the Unity client never sends a project ID. Each endpoint demands one kind (<see cref="ResolveAsync"/>);
/// the right key of the wrong kind gets a 403 that names the key needed.
///
/// No dashboard route accepts either key. The record key ships inside game builds, so the account's
/// limits (<see cref="Common.Limits"/>) and the project's pause switch bound what a leaked one can cost,
/// and the dashboard can replace it at any time (<c>POST /api/projects/{id}/record-key</c>). The upload
/// key (<c>POST /api/projects/{id}/upload-key</c>) never leaves developer machines.
/// </summary>
public static class IngestAccess
{
    public const string HeaderName = "X-MoodyBlues-Ingest-Key";

    /// <summary>Record keys start with this, so a leaked one is recognisable in logs and scanners.</summary>
    public const string RecordKeyPrefix = "mbr_";

    /// <summary>Upload keys start with this.</summary>
    public const string UploadKeyPrefix = "mbu_";

    public const string MissingKeyMessage =
        "No connection key was sent. Paste the project's connection string from the MoodyBlues dashboard into MoodyBlues > Settings in Unity.";

    public const string UnknownKeyMessage =
        "This connection key is not valid; it may have been rotated. Copy the current connection string from the project page of the MoodyBlues dashboard into MoodyBlues > Settings in Unity.";

    public const string NeedsRecordKeyMessage =
        "This endpoint needs the project's record key (mbr_...), but an upload key (mbu_...) was sent. Builds use the record key; only the Unity editor and CI use the upload key.";

    public const string NeedsUploadKeyMessage =
        "This endpoint needs the project's upload key (mbu_...), but a record key (mbr_...) was sent. Scenes are uploaded from the Unity editor or CI with the upload key, never from a build.";

    public const string AccountSuspendedMessage =
        "The account that owns this project has been suspended, so its connection keys are refused. Contact the administrator of this MoodyBlues server.";

    public static string Prefix(ProjectKeyKind kind) => kind == ProjectKeyKind.Record ? RecordKeyPrefix : UploadKeyPrefix;

    /// <summary>A new key: the kind's prefix plus 256 random bits, base64url.</summary>
    public static string NewKey(ProjectKeyKind kind) => Prefix(kind) + StreamTokens.NewToken();

    /// <summary>The part of a key the dashboard shows to identify it: the prefix plus 6 characters.</summary>
    public static string DisplayPrefix(string key) => key[..Math.Min(key.Length, RecordKeyPrefix.Length + 6)];

    /// <summary>
    /// What the user pastes into Unity: the backend's public address with the key as its user
    /// part, e.g. <c>https://mbr_...@moodyblues.example.com</c>. The Unity client splits it into
    /// the base URL and the key, and never sends the key anywhere but that host.
    /// </summary>
    public static string ConnectionString(ServerConfig config, string key) =>
        $"{(config.IsHttps ? "https" : "http")}://{key}@{config.PublicHostAndPort()}";

    /// <summary>
    /// The project and key kind of the request's key, or the error to return: 401 when the key is
    /// missing or matches no project, 403 when it is valid but not of the <paramref name="required"/> kind
    /// (null accepts either). The lookup is by the key's SHA-256 in the column that fits its prefix,
    /// which is indexed and unique.
    /// </summary>
    public static async Task<(IngestProject? Project, IResult? Denied)> ResolveAsync(
        MoodyBluesDbContext db, HttpRequest request, ProjectKeyKind? required)
    {
        string? key = request.Headers[HeaderName];
        if (string.IsNullOrEmpty(key))
        {
            return (null, Results.Json(MissingKeyMessage, statusCode: StatusCodes.Status401Unauthorized));
        }

        ProjectKeyKind kind;
        if (key.Length > 128)
        {
            return (null, Results.Json(UnknownKeyMessage, statusCode: StatusCodes.Status401Unauthorized));
        }
        else if (key.StartsWith(RecordKeyPrefix, StringComparison.Ordinal))
        {
            kind = ProjectKeyKind.Record;
        }
        else if (key.StartsWith(UploadKeyPrefix, StringComparison.Ordinal))
        {
            kind = ProjectKeyKind.Upload;
        }
        else
        {
            return (null, Results.Json(UnknownKeyMessage, statusCode: StatusCodes.Status401Unauthorized));
        }

        string hash = Hashing.Sha256Hex(key);
        IQueryable<Project> projects = kind == ProjectKeyKind.Record
            ? db.Projects.Where(p => p.RecordKeyHash == hash)
            : db.Projects.Where(p => p.UploadKeyHash == hash);
        var found = await projects
            .Select(p => new
            {
                Project = new IngestProject(p.Id, p.Name, kind, p.RecordingPaused, p.UserId),
                p.FirstConnectionAtUtc,
                OwnerSuspended = db.Users.Any(u => u.Id == p.UserId && u.SuspendedAtUtc != null),
            })
            .FirstOrDefaultAsync();

        if (found is null)
        {
            return (null, Results.Json(UnknownKeyMessage, statusCode: StatusCodes.Status401Unauthorized));
        }

        // Checked before the key's kind, so a suspended account learns nothing else about its keys.
        if (found.OwnerSuspended)
        {
            return (null, Results.Json(AccountSuspendedMessage, statusCode: StatusCodes.Status403Forbidden));
        }

        IngestProject project = found.Project;

        if (found.FirstConnectionAtUtc is null)
        {
            // The first time any of this project's keys is accepted: ticks "client connected" on the getting-started checklist.
            Project? row = await db.Projects.FirstOrDefaultAsync(p => p.Id == project.ProjectId);
            if (row is not null && row.FirstConnectionAtUtc is null)
            {
                row.FirstConnectionAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync();
            }
        }

        if (required is { } needed && needed != kind)
        {
            string message = needed == ProjectKeyKind.Record ? NeedsRecordKeyMessage : NeedsUploadKeyMessage;
            return (null, Results.Json(message, statusCode: StatusCodes.Status403Forbidden));
        }

        return (project, null);
    }
}

/// <summary>The project an ingest request writes to, which of its keys was used, and the account whose limits apply.</summary>
public sealed record IngestProject(Guid ProjectId, string Name, ProjectKeyKind Kind, bool RecordingPaused, Guid UserId);
