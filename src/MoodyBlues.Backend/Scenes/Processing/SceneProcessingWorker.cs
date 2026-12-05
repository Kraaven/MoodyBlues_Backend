using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Logging;
using MoodyBlues.Backend.Monitoring;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Scenes.Processing;

/// <summary>
/// Processes uploaded scene revisions one at a time, in upload order. The database is the queue:
/// a revision in <see cref="SceneProcessingStatus.Pending"/> is work to do, and on startup any
/// revision left in Processing by a crash is put back to Pending.
///
/// Two steps, in this order:
/// <list type="number">
/// <item>Build the object registry from the raw GLB. This is fast and is all the session compiler
///   needs, so it is done first and signals the compile worker straight away.</item>
/// <item>Optimize the GLB for the dashboard. Slow (texture compression), and followed by storing its output brotli-compressed; failure only means the
///   uploaded file is served instead.</item>
/// </list>
/// </summary>
public sealed class SceneProcessingWorker(
    IServiceScopeFactory scopeFactory,
    StoragePaths paths,
    SceneWorkSignal signal,
    CompileWorkSignal compileSignal) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                bool didWork = await ProcessNextAsync(stoppingToken);
                if (didWork)
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ConsoleLog.Error("Scene processing: unexpected failure.", ex);
            }

            try
            {
                await signal.Signal.WaitAsync(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task RecoverAsync(CancellationToken cancellationToken)
    {
        using IServiceScope scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MoodyBluesDbContext>();
        List<SceneRevision> stuck = await db.SceneRevisions
            .Where(r => r.Status == SceneProcessingStatus.Processing)
            .ToListAsync(cancellationToken);
        foreach (SceneRevision r in stuck)
        {
            r.Status = SceneProcessingStatus.Pending;
        }

        if (stuck.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            ConsoleLog.Info($"Scene processing: re-queued {stuck.Count} revision(s) interrupted by a restart.");
        }
    }

    /// <summary>Processes the oldest pending revision, if any. Public for tests.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        using IServiceScope scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MoodyBluesDbContext>();
        var optimizer = scope.ServiceProvider.GetRequiredService<IGltfOptimizer>();
        var alerts = scope.ServiceProvider.GetService<AlertService>();

        SceneRevision? revision = await db.SceneRevisions
            .Where(r => r.Status == SceneProcessingStatus.Pending)
            .OrderBy(r => r.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (revision is null)
        {
            return false;
        }

        try
        {
            await ProcessAsync(revision, db, optimizer, cancellationToken, alerts);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The version (or its scene) was deleted while it was processed; drop what was written.
            SceneDeletion.TryDeleteDirectory(paths.SceneFull(StoragePaths.SceneRevisionDir(revision.ProjectId, revision.SceneId, revision.Hash)));
            ConsoleLog.Info($"Scene processing: {revision.ProjectId}/{revision.SceneId} v{revision.Version} was deleted while processing.");
        }

        return true;
    }

    public async Task ProcessAsync(
        SceneRevision revision, MoodyBluesDbContext db, IGltfOptimizer optimizer, CancellationToken cancellationToken, AlertService? alerts = null)
    {
        string label = $"project={revision.ProjectId} scene={revision.SceneId} hash={revision.Hash[..8]}";
        revision.Status = SceneProcessingStatus.Processing;
        await db.SaveChangesAsync(cancellationToken);

        string dir = StoragePaths.SceneRevisionDir(revision.ProjectId, revision.SceneId, revision.Hash);

        // The upload is stored compressed; the registry reader and the optimizer need the plain GLB, so it is unpacked into a
        // temporary file that is always removed again.
        string plainFull = paths.SceneFull(Path.Combine(dir, $".plain-{Guid.NewGuid():N}.glb"));
        string optimizedPlainFull = paths.SceneFull(Path.Combine(dir, $".optimized-{Guid.NewGuid():N}.glb"));
        try
        {
            try
            {
                await GlbStorage.DecompressToFileAsync(paths.SceneFull(revision.RawGlbPath), plainFull, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                revision.Status = SceneProcessingStatus.Failed;
                revision.ErrorMessage = "The stored upload could not be read.";
                await db.SaveChangesAsync(cancellationToken);
                compileSignal.Signal.Notify();
                ConsoleLog.Error($"Scene processing: {label} stored upload unreadable.", ex);
                alerts?.Report(AlertKind.SceneProcessingFailed, "A scene could not be processed", $"{label}: the stored upload could not be read ({ex.Message}).");
                return;
            }

            await ProcessPlainAsync(revision, db, optimizer, label, dir, plainFull, optimizedPlainFull, alerts, cancellationToken);
        }
        finally
        {
            TryDelete(plainFull);
            TryDelete(optimizedPlainFull);
        }
    }

    private async Task ProcessPlainAsync(
        SceneRevision revision,
        MoodyBluesDbContext db,
        IGltfOptimizer optimizer,
        string label,
        string dir,
        string rawFull,
        string optimizedPlainFull,
        AlertService? alerts,
        CancellationToken cancellationToken)
    {
        // Step 1: registry
        if (!revision.RegistryReady)
        {
            try
            {
                SceneRegistry registry = await Task.Run(() => SceneRegistry.BuildFromGlb(rawFull), cancellationToken);
                string registryRelative = Path.Combine(dir, StoragePaths.RegistryFile);
                await registry.SaveAsync(paths.SceneFull(registryRelative), cancellationToken);
                revision.RegistryPath = registryRelative;
                revision.RegistryReady = true;
                revision.TrackedObjectCount = registry.Objects.Count;
                await db.SaveChangesAsync(cancellationToken);
                compileSignal.Signal.Notify();
                ConsoleLog.Info($"Scene processing: {label} registry built ({registry.Objects.Count} tracked objects).");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                revision.Status = SceneProcessingStatus.Failed;
                revision.ErrorMessage = $"Could not read the GLB: {ex.Message}";
                await db.SaveChangesAsync(cancellationToken);
                compileSignal.Signal.Notify(); // sessions waiting on this revision can now fail fast
                ConsoleLog.Warn($"Scene processing: {label} is not a readable GLB: {ex.Message}");
                alerts?.Report(AlertKind.SceneProcessingFailed, "A scene could not be processed", $"{label}: the uploaded GLB is not readable ({ex.Message}).");
                return;
            }
        }

        // Step 2: optimization, then the one compressed copy that is kept
        string optimizedRelative = Path.Combine(dir, StoragePaths.OptimizedGlbCompressedFile);
        bool ok = await optimizer.OptimizeAsync(rawFull, optimizedPlainFull, cancellationToken);
        if (ok)
        {
            try
            {
                revision.OptimizedSizeBytes = await GlbStorage.CompressOptimizedAsync(optimizedPlainFull, paths.SceneFull(optimizedRelative), cancellationToken);
                revision.OptimizedDecodedSizeBytes = new FileInfo(optimizedPlainFull).Length;
                revision.OptimizedGlbPath = optimizedRelative;
                revision.Status = SceneProcessingStatus.Ready;
                revision.ErrorMessage = null;
                ConsoleLog.Info(
                    $"Scene processing: {label} optimized ({revision.RawDecodedSizeBytes} -> {revision.OptimizedDecodedSizeBytes} bytes, " +
                    $"stored {revision.RawSizeBytes} + {revision.OptimizedSizeBytes}).");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ok = false;
                ConsoleLog.Warn($"Scene processing: {label} could not store the optimized GLB: {ex.Message}");
            }
        }

        if (!ok)
        {
            revision.Status = SceneProcessingStatus.Failed;
            revision.ErrorMessage = "Optimization failed; the original upload is served instead.";
            ConsoleLog.Warn($"Scene processing: {label} optimization failed; serving the original upload.");
            alerts?.Report(AlertKind.SceneProcessingFailed, "A scene could not be optimized", $"{label}: optimization failed. See the server log.");
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static void TryDelete(string fullPath)
    {
        try
        {
            File.Delete(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConsoleLog.Warn($"Scene processing: could not delete {fullPath}: {ex.Message}");
        }
    }
}
