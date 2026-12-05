using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Logging;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Scenes;

/// <summary>
/// <c>POST /scenes/{sceneId}?sceneHash=</c> (the project comes from the upload key): a Unity client or the Unity editor
/// uploading the GLB of a scene version the server does not have (Unity Spec 13.3). The body is
/// the .glb, usually gzip-encoded.
///
/// Versions are immutable: if this hash is already stored, the upload is accepted and ignored.
/// Each upload writes its own file, and only the upload whose database row is inserted keeps it,
/// so two concurrent uploads of the same hash can never leave a row pointing at the other's file.
/// A new version becomes the scene's current version; the previous ones move to the archive.
/// </summary>
public static class SceneUploadEndpoints
{
    private const int MaxVersionAttempts = 5;

    public static void Map(WebApplication app)
    {
        app.MapPost("/scenes/{sceneId}", HandleAsync).RequireRateLimiting(RateLimits.Ingest);
    }

    /// <summary>Public so tests can call it directly.</summary>
    public static async Task<IResult> HandleAsync(
        string sceneId,
        HttpRequest request,
        MoodyBluesDbContext db,
        ServerConfig config,
        StoragePaths paths,
        SceneWorkSignal signal,
        IMemoryCache cache)
    {
        string? sceneHash = request.Query["sceneHash"];

        if (IngestScenes.Validate(sceneId, sceneHash) is { } invalid)
        {
            return invalid;
        }

        (IngestProject? project, IResult? denied) = await IngestAccess.ResolveAsync(db, request, ProjectKeyKind.Upload);
        if (denied is not null)
        {
            return denied;
        }

        Guid projectId = project!.ProjectId;

        if (await SceneRevisions.ExistsAsync(db, projectId, sceneId, sceneHash!))
        {
            return Results.Ok(); // already have this version; versions never change
        }

        EffectiveLimits limits = await Limits.ForUserAsync(db, cache, project.UserId);

        if (limits.MaxRevisionsPerScene > 0 &&
            await db.SceneRevisions.CountAsync(r => r.ProjectId == projectId && r.SceneId == sceneId) >= limits.MaxRevisionsPerScene)
        {
            return Results.Problem(
                $"This scene already has {limits.MaxRevisionsPerScene} stored versions. Delete archived versions in the dashboard to upload more.",
                statusCode: StatusCodes.Status507InsufficientStorage);
        }

        if (DiskSpace.IsLow(config, limits.MinFreeDiskBytes))
        {
            return Results.Problem(DiskSpace.LowDiskMessage, statusCode: StatusCodes.Status507InsufficientStorage);
        }

        long usedBytes = await StorageQuota.UsedByUserAsync(db, project.UserId);
        if (limits.StorageBytes > 0 && usedBytes >= limits.StorageBytes)
        {
            return Results.Problem(HandshakeEndpoints.StorageFullMessage, statusCode: StatusCodes.Status507InsufficientStorage);
        }

        // The size cap is enforced on the decompressed stream we actually read, which is what
        // protects the disk from a gzip bomb. Kestrel's own limit is lifted for this request.
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeFeature)
        {
            sizeFeature.MaxRequestBodySize = null;
        }

        // A file per upload, so a concurrent upload of the same hash cannot replace this one. The body is written as a plain
        // temporary file first (the checks below read it), then replaced by its gzip copy, the only file kept.
        string dir = StoragePaths.SceneRevisionDir(projectId, sceneId, sceneHash!);
        string unique = Guid.NewGuid().ToString("N");
        string plainFull = paths.SceneFull(Path.Combine(dir, $".upload-{unique}.glb"));
        string rawRelative = Path.Combine(dir, $"raw-{unique}.glb.gz");
        string rawFull = paths.SceneFull(rawRelative);

        long written = 0;
        bool tooLarge = false, notGlb = false;
        try
        {
            await StoragePaths.WriteAtomicAsync(plainFull, async output =>
            {
                var buffer = new byte[81920];
                var magic = new byte[4];
                int magicRead = 0;
                int read;
                while ((read = await request.Body.ReadAsync(buffer)) > 0)
                {
                    // Collect the first four bytes across reads: a decompressing stream may hand
                    // them over in several pieces.
                    for (int i = 0; i < read && magicRead < 4; i++)
                    {
                        magic[magicRead++] = buffer[i];
                    }

                    if (magicRead == 4 && written < 4 && !magic.AsSpan().SequenceEqual("glTF"u8))
                    {
                        notGlb = true;
                        throw new InvalidDataException("not a GLB");
                    }

                    written += read;
                    if (limits.MaxSceneUploadBytes > 0 && written > limits.MaxSceneUploadBytes)
                    {
                        tooLarge = true;
                        throw new InvalidDataException("too large");
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read));
                }

                if (magicRead < 4)
                {
                    notGlb = true;
                    throw new InvalidDataException("empty");
                }
            });
        }
        catch (InvalidDataException) when (tooLarge)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        catch (InvalidDataException) when (notGlb)
        {
            return Results.BadRequest("The body is not a binary glTF (.glb) file.");
        }

        // The file is on disk now, so its real size is known: the account's storage limit counts it too, or one upload could
        // overshoot the limit by the whole size cap.
        if (limits.StorageBytes > 0 && usedBytes + written > limits.StorageBytes)
        {
            TryDelete(plainFull);
            return Results.Problem(HandshakeEndpoints.StorageFullMessage, statusCode: StatusCodes.Status507InsufficientStorage);
        }

        // Nothing may point outside the file: the optimizer and the registry reader would otherwise load
        // whatever file a buffer or image URI names, and embed it in the stored scene.
        if (GlbExternalReferences.FindProblem(plainFull) is { } problem)
        {
            TryDelete(plainFull);
            return Results.BadRequest(problem);
        }

        // Best effort: a GLB without a readable scene name is still a valid upload.
        string? unityName = GlbSceneName.TryReadFile(plainFull);

        long stored;
        try
        {
            stored = await GlbStorage.CompressRawAsync(plainFull, rawFull);
        }
        finally
        {
            TryDelete(plainFull);
        }

        for (int attempt = 0; attempt < MaxVersionAttempts; attempt++)
        {
            DateTime now = DateTime.UtcNow;
            int version = 1 + (await db.SceneRevisions
                .Where(r => r.ProjectId == projectId && r.SceneId == sceneId)
                .Select(r => (int?)r.Version)
                .MaxAsync() ?? 0);

            Scene? scene = await db.Scenes.FindAsync(projectId, sceneId);
            if (scene is null)
            {
                db.Scenes.Add(new Scene
                {
                    ProjectId = projectId,
                    SceneId = sceneId,
                    LatestHash = sceneHash!,
                    UnityName = unityName,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                });
            }
            else
            {
                scene.LatestHash = sceneHash!;
                scene.UnityName = unityName ?? scene.UnityName;
                scene.UpdatedAtUtc = now;
            }

            db.SceneRevisions.Add(new SceneRevision
            {
                ProjectId = projectId,
                SceneId = sceneId,
                Hash = sceneHash!,
                Version = version,
                RawGlbPath = rawRelative,
                RawSizeBytes = stored,
                RawDecodedSizeBytes = written,
                Status = SceneProcessingStatus.Pending,
                CreatedAtUtc = now,
            });

            // Sessions recorded before this version arrived can now compile.
            List<Session> waiting = await db.Sessions
                .Where(s => s.ProjectId == projectId && s.SceneId == sceneId && s.SceneHash == sceneHash &&
                            s.Status == SessionStatus.WaitingForScene)
                .ToListAsync();
            foreach (Session s in waiting)
            {
                s.Status = SessionStatus.Queued;
            }

            try
            {
                await db.SaveChangesAsync();
                signal.Signal.Notify();
                ConsoleLog.Info(
                    $"Scene upload: project={projectId} scene={sceneId} v{version} hash={sceneHash![..8]} bytes={written}" +
                    (waiting.Count > 0 ? $", {waiting.Count} waiting session(s) queued" : ""));
                return Results.Ok();
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                if (await SceneRevisions.ExistsAsync(db, projectId, sceneId, sceneHash!))
                {
                    // A concurrent upload of the same hash won; it keeps its own file.
                    TryDelete(rawFull);
                    return Results.Ok();
                }

                // Lost the race for the version number; try the next one.
            }
        }

        TryDelete(rawFull);
        return Results.Problem("Could not store the scene version; try again.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static void TryDelete(string fullPath)
    {
        try
        {
            File.Delete(fullPath);
        }
        catch (IOException)
        {
            // Left behind; harmless, it is not referenced by any row.
        }
    }
}
