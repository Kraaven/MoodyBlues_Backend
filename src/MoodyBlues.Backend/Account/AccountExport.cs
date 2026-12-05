using System.IO.Compression;
using System.IO.Pipelines;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Logging;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Account;

/// <summary>
/// "Export my data": a zip with <c>account.json</c> (the account, its projects, scenes, versions and session metadata), every scene's
/// GLB (the optimized one when there is one) and every ready session's replay file, both decoded so the files are usable on their
/// own. Keys, share tokens and raw logs are not included. The archive is produced while it is sent: a worker thread writes the zip
/// into a bounded pipe and the response copies from the pipe, so memory stays small however much the account holds.
/// </summary>
public static class AccountExport
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>One file to put in the archive: where it goes, and where it is stored (decoded when written).</summary>
    public sealed record FileEntry(string ZipPath, string StoredFullPath);

    /// <summary>Everything the archive will contain, collected up front so the database is not touched while streaming.</summary>
    public sealed record Plan(byte[] AccountJson, IReadOnlyList<FileEntry> Files);

    public static async Task<Plan> BuildPlanAsync(MoodyBluesDbContext db, StoragePaths paths, User user)
    {
        List<Project> projects = await db.Projects.AsNoTracking().Where(p => p.UserId == user.Id).OrderBy(p => p.CreatedAtUtc).ToListAsync();
        List<Guid> projectIds = projects.Select(p => p.Id).ToList();
        List<Scene> scenes = await db.Scenes.AsNoTracking().Where(s => projectIds.Contains(s.ProjectId)).ToListAsync();
        List<SceneRevision> revisions = await db.SceneRevisions.AsNoTracking().Where(r => projectIds.Contains(r.ProjectId)).ToListAsync();
        List<Session> sessions = await db.Sessions.AsNoTracking().Where(s => projectIds.Contains(s.ProjectId)).OrderBy(s => s.CreatedAtUtc).ToListAsync();

        List<Guid> sessionIds = sessions.Select(s => s.Id).ToList();
        Dictionary<Guid, List<Note>> notes = (await db.Notes.AsNoTracking().Where(n => sessionIds.Contains(n.SessionId)).ToListAsync())
            .GroupBy(n => n.SessionId)
            .ToDictionary(g => g.Key, g => g.OrderBy(n => n.TimeSec).ThenBy(n => n.CreatedAtUtc).ToList());

        var files = new List<FileEntry>();

        object SceneJson(Scene scene)
        {
            var versions = revisions
                .Where(r => r.ProjectId == scene.ProjectId && r.SceneId == scene.SceneId)
                .OrderBy(r => r.Version)
                .Select(r =>
                {
                    string stored = r is { Status: SceneProcessingStatus.Ready, OptimizedGlbPath: not null } && File.Exists(paths.SceneFull(r.OptimizedGlbPath))
                        ? r.OptimizedGlbPath
                        : r.RawGlbPath;
                    string? file = null;
                    if (File.Exists(paths.SceneFull(stored)))
                    {
                        file = $"projects/{r.ProjectId:N}/scenes/{r.SceneId}/v{r.Version}.glb";
                        files.Add(new FileEntry(file, paths.SceneFull(stored)));
                    }

                    return new { r.Version, r.Hash, r.CreatedAtUtc, r.Status, r.TrackedObjectCount, File = file };
                })
                .ToList();
            return new { scene.SceneId, scene.DisplayName, scene.UnityName, scene.LatestHash, scene.CreatedAtUtc, scene.UpdatedAtUtc, Versions = versions };
        }

        object SessionJson(Session s)
        {
            string? file = null;
            if (s is { Status: SessionStatus.Ready, ReplayPath: not null } && File.Exists(paths.SessionFull(s.ReplayPath)))
            {
                file = $"projects/{s.ProjectId:N}/sessions/{s.Id:N}.mbr";
                files.Add(new FileEntry(file, paths.SessionFull(s.ReplayPath)));
            }

            return new
            {
                s.Id,
                s.SceneId,
                s.SceneHash,
                s.CreatedAtUtc,
                s.Status,
                s.EndedCleanly,
                s.DurationSeconds,
                s.ObjectCount,
                s.SpawnCount,
                s.KeyframeCount,
                s.InfoLogCount,
                s.WarningLogCount,
                s.ErrorLogCount,
                s.Pinned,
                s.IsPublic,
                s.ShareExpiresAtUtc,
                s.ErrorMessage,
                s.BuildVersion,
                s.Platform,
                s.UnityVersion,
                s.Label,
                s.Tags,
                s.ShareIncludeNotes,
                s.ShareAllowEmbed,
                Notes = notes.GetValueOrDefault(s.Id, []).Select(n => new { n.Id, n.TimeSec, n.Text, n.CreatedAtUtc, n.UpdatedAtUtc }).ToList(),
                ReplayFile = file,
            };
        }

        var document = new
        {
            ExportedAtUtc = DateTime.UtcNow,
            Account = new { user.Email, user.CreatedAtUtc, user.TermsAcceptedAtUtc },
            Projects = projects.Select(p => new
            {
                p.Id,
                p.Name,
                p.CreatedAtUtc,
                p.RecordingPaused,
                Scenes = scenes.Where(s => s.ProjectId == p.Id).OrderBy(s => s.CreatedAtUtc).Select(SceneJson).ToList(),
                Sessions = sessions.Where(s => s.ProjectId == p.Id).Select(SessionJson).ToList(),
            }).ToList(),
        };

        return new Plan(JsonSerializer.SerializeToUtf8Bytes(document, Json), files);
    }

    /// <summary>
    /// The zip as a stream the response copies from. The archive is written on a pool thread into a pipe that pauses it when the client
    /// reads slower than the disk, so nothing but a few buffers is held in memory. A failure while writing aborts the response.
    /// </summary>
    public static Stream Stream(Plan plan, CancellationToken cancellationToken, Action? onFinished = null)
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1 << 20, resumeWriterThreshold: 1 << 19, useSynchronizationContext: false));
        _ = Task.Run(
            () =>
            {
                try
                {
                    Write(plan, pipe.Writer, cancellationToken);
                }
                finally
                {
                    onFinished?.Invoke();
                }
            },
            CancellationToken.None);
        return pipe.Reader.AsStream();
    }

    private static void Write(Plan plan, PipeWriter writer, CancellationToken cancellationToken)
    {
        try
        {
            using Stream output = writer.AsStream(leaveOpen: true);
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                ZipArchiveEntry json = zip.CreateEntry("account.json", CompressionLevel.Optimal);
                using (Stream entry = json.Open())
                {
                    entry.Write(plan.AccountJson);
                }

                foreach (FileEntry file in plan.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!File.Exists(file.StoredFullPath))
                    {
                        continue; // deleted since the plan was made
                    }

                    ZipArchiveEntry entry = zip.CreateEntry(file.ZipPath, CompressionLevel.Fastest);
                    using Stream target = entry.Open();
                    using Stream source = OpenDecoded(file.StoredFullPath);
                    source.CopyTo(target);
                }
            }

            writer.Complete();
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                ConsoleLog.Error("Account export failed while streaming.", ex);
            }

            writer.Complete(ex);
        }
    }

    /// <summary>The decoded bytes of a stored scene (gzip or brotli) or replay (brotli) file.</summary>
    private static Stream OpenDecoded(string storedPath)
    {
        var file = new FileStream(storedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return storedPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(file, CompressionMode.Decompress)
            : new BrotliStream(file, CompressionMode.Decompress);
    }
}
