using MoodyBlues.Backend.Common;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Monitoring;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Admin;

/// <summary>What one project holds and has recorded; the building block of every per-account figure.</summary>
public sealed record ProjectStats(
    Guid ProjectId,
    int Scenes,
    int Uploads,
    int Sessions,
    long SceneBytes,
    long RawLogBytes,
    long ReplayBytes,
    int Sessions24h,
    long Recorded24h,
    int Recording)
{
    public long StorageBytes => SceneBytes + RawLogBytes + ReplayBytes;

    public static ProjectStats Empty(Guid projectId) => new(projectId, 0, 0, 0, 0, 0, 0, 0, 0, 0);
}

/// <summary>The service-wide totals, shared by the overview and the daily snapshot.</summary>
public sealed record Totals(long SceneBytes, long RawLogBytes, long ReplayBytes, int Accounts, int Projects, int Scenes, int Uploads, int Sessions);

/// <summary>Queries behind the admin dashboard. Sizes come from the database, not from walking the disk.</summary>
public static class AdminMetrics
{
    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    /// <summary>Per-project statistics, for the given projects or (null) for all of them. Projects without data are absent.</summary>
    public static async Task<Dictionary<Guid, ProjectStats>> ProjectStatsAsync(MoodyBluesDbContext db, IReadOnlyCollection<Guid>? projectIds = null)
    {
        DateTime since = DateTime.UtcNow - Day;
        IQueryable<Scene> scenes = db.Scenes;
        IQueryable<SceneRevision> revisions = db.SceneRevisions;
        IQueryable<Session> sessions = db.Sessions;
        if (projectIds is not null)
        {
            scenes = scenes.Where(s => projectIds.Contains(s.ProjectId));
            revisions = revisions.Where(r => projectIds.Contains(r.ProjectId));
            sessions = sessions.Where(s => projectIds.Contains(s.ProjectId));
        }

        var sceneRows = await scenes.GroupBy(s => s.ProjectId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var revisionRows = await revisions.GroupBy(r => r.ProjectId)
            .Select(g => new { g.Key, Count = g.Count(), Bytes = g.Sum(r => r.RawSizeBytes + (r.OptimizedSizeBytes ?? 0)) })
            .ToListAsync();
        var sessionRows = await sessions.GroupBy(s => s.ProjectId)
            .Select(g => new
            {
                g.Key,
                Count = g.Count(),
                Raw = g.Sum(s => s.RawLogSizeBytes),
                Replay = g.Sum(s => s.ReplaySizeBytes),
                Today = g.Count(s => s.CreatedAtUtc > since),
                RecordedToday = g.Sum(s => s.CreatedAtUtc > since ? s.RawLogSizeBytes : 0),
                Recording = g.Count(s => s.Status == SessionStatus.Recording),
            })
            .ToListAsync();

        var result = new Dictionary<Guid, ProjectStats>();
        ProjectStats Get(Guid id) => result.TryGetValue(id, out ProjectStats? s) ? s : ProjectStats.Empty(id);
        foreach (var row in sceneRows)
        {
            result[row.Key] = Get(row.Key) with { Scenes = row.Count };
        }

        foreach (var row in revisionRows)
        {
            result[row.Key] = Get(row.Key) with { Uploads = row.Count, SceneBytes = row.Bytes };
        }

        foreach (var row in sessionRows)
        {
            result[row.Key] = Get(row.Key) with
            {
                Sessions = row.Count,
                RawLogBytes = row.Raw,
                ReplayBytes = row.Replay,
                Sessions24h = row.Today,
                Recorded24h = row.RecordedToday,
                Recording = row.Recording,
            };
        }

        return result;
    }

    public static async Task<Totals> TotalsAsync(MoodyBluesDbContext db)
    {
        long sceneBytes = await db.SceneRevisions.SumAsync(r => r.RawSizeBytes + (r.OptimizedSizeBytes ?? 0));
        long rawBytes = await db.Sessions.SumAsync(s => s.RawLogSizeBytes);
        long replayBytes = await db.Sessions.SumAsync(s => s.ReplaySizeBytes);
        return new Totals(
            sceneBytes,
            rawBytes,
            replayBytes,
            await db.Users.CountAsync(),
            await db.Projects.CountAsync(),
            await db.Scenes.CountAsync(),
            await db.SceneRevisions.CountAsync(),
            await db.Sessions.CountAsync());
    }

    public static async Task<QueueView> QueueAsync(MoodyBluesDbContext db) => new(
        await db.Sessions.CountAsync(s => s.Status == SessionStatus.Queued),
        await db.Sessions.CountAsync(s => s.Status == SessionStatus.Compiling),
        await db.Sessions.CountAsync(s => s.Status == SessionStatus.WaitingForScene),
        await db.Sessions.CountAsync(s => s.Status == SessionStatus.Failed),
        await db.SceneRevisions.CountAsync(r => r.Status == SceneProcessingStatus.Pending),
        await db.SceneRevisions.CountAsync(r => r.Status == SceneProcessingStatus.Processing),
        await db.SceneRevisions.CountAsync(r => r.Status == SceneProcessingStatus.Failed));

    public static DiskView Disk(ServerConfig config, long minFreeBytes)
    {
        DriveInfo?[] drives = [DiskSpace.Measure(config.ScenesDir), DiskSpace.Measure(config.SessionsDir)];
        DriveInfo? tightest = drives.Where(d => d is not null).OrderBy(d => d!.AvailableFreeSpace).FirstOrDefault();
        return new DiskView(tightest?.TotalSize, tightest?.AvailableFreeSpace, minFreeBytes);
    }

    public static async Task<AdminOverviewResponse> OverviewAsync(MoodyBluesDbContext db, ServerConfig config, ActiveConnections connections, long minFreeBytes)
    {
        DateTime now = DateTime.UtcNow;
        Totals totals = await TotalsAsync(db);
        DateTime d7 = now.AddDays(-7), d30 = now.AddDays(-30);
        var accounts = new AccountCounts(
            totals.Accounts,
            await db.Users.CountAsync(u => u.SuspendedAtUtc != null),
            await db.Users.CountAsync(u => u.CreatedAtUtc > d7),
            await db.Users.CountAsync(u => u.CreatedAtUtc > d30),
            await db.Users.CountAsync(u => u.LastLoginAtUtc > d7),
            await db.Users.CountAsync(u => u.LastLoginAtUtc > d30));

        return new AdminOverviewResponse(
            new StorageBreakdown(totals.SceneBytes + totals.RawLogBytes + totals.ReplayBytes, totals.SceneBytes, totals.RawLogBytes, totals.ReplayBytes),
            Disk(config, minFreeBytes),
            accounts,
            totals.Projects,
            totals.Scenes,
            totals.Uploads,
            totals.Sessions,
            connections.OpenSessionCount,
            await QueueAsync(db),
            await DailyAsync(db, totals, now),
            BackupStatus.LastBackupUtc(config));
    }

    /// <summary>The last 30 days (today included), oldest first.</summary>
    private static async Task<IReadOnlyList<DailyPoint>> DailyAsync(MoodyBluesDbContext db, Totals totals, DateTime now)
    {
        DateOnly today = DateOnly.FromDateTime(now);
        DateOnly first = today.AddDays(-29);
        DateTime from = UtcTime.StartOfDay(first);

        Dictionary<DateOnly, UsageSnapshot> snapshots = (await db.UsageSnapshots.Where(u => u.Day >= first).ToListAsync()).ToDictionary(u => u.Day);
        Dictionary<DateOnly, int> signups = Count((await db.Users.Where(u => u.CreatedAtUtc >= from).Select(u => u.CreatedAtUtc).ToListAsync()));
        Dictionary<DateOnly, int> sessions = Count((await db.Sessions.Where(s => s.CreatedAtUtc >= from).Select(s => s.CreatedAtUtc).ToListAsync()));
        Dictionary<DateOnly, int> uploads = Count((await db.SceneRevisions.Where(r => r.CreatedAtUtc >= from).Select(r => r.CreatedAtUtc).ToListAsync()));

        var points = new List<DailyPoint>(30);
        for (DateOnly day = first; day <= today; day = day.AddDays(1))
        {
            long? scene = null, raw = null, replay = null;
            if (day == today)
            {
                (scene, raw, replay) = (totals.SceneBytes, totals.RawLogBytes, totals.ReplayBytes);
            }
            else if (snapshots.TryGetValue(day, out UsageSnapshot? snapshot))
            {
                (scene, raw, replay) = (snapshot.SceneBytes, snapshot.RawLogBytes, snapshot.ReplayBytes);
            }

            points.Add(new DailyPoint(
                day,
                scene is null ? null : scene + raw + replay,
                scene,
                raw,
                replay,
                signups.GetValueOrDefault(day),
                sessions.GetValueOrDefault(day),
                uploads.GetValueOrDefault(day)));
        }

        return points;
    }

    private static Dictionary<DateOnly, int> Count(List<DateTime> times) =>
        times.GroupBy(t => DateOnly.FromDateTime(t)).ToDictionary(g => g.Key, g => g.Count());
}
