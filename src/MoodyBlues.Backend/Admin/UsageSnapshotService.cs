using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Logging;

namespace MoodyBlues.Backend.Admin;

/// <summary>
/// Writes the day's <see cref="UsageSnapshot"/> for the admin dashboard's growth charts: once at startup and then every
/// hour, each time replacing the same row for the current UTC day, so the last value of a day is its closing figure and
/// a server that was down at midnight still leaves a row for that day.
/// </summary>
public sealed class UsageSnapshotService(IServiceScopeFactory scopeFactory) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                await CaptureAsync(scope.ServiceProvider.GetRequiredService<MoodyBluesDbContext>(), DateTime.UtcNow, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ConsoleLog.Error("Usage snapshot failed.", ex);
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken token)
    {
        try
        {
            return await timer.WaitForNextTickAsync(token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Creates or refreshes the row of <paramref name="nowUtc"/>'s day. Public for tests.</summary>
    public static async Task CaptureAsync(MoodyBluesDbContext db, DateTime nowUtc, CancellationToken cancellationToken = default)
    {
        Totals totals = await AdminMetrics.TotalsAsync(db);
        DateOnly day = DateOnly.FromDateTime(nowUtc);
        UsageSnapshot? row = await db.UsageSnapshots.FirstOrDefaultAsync(u => u.Day == day, cancellationToken);
        if (row is null)
        {
            row = new UsageSnapshot { Day = day };
            db.UsageSnapshots.Add(row);
        }

        row.SceneBytes = totals.SceneBytes;
        row.RawLogBytes = totals.RawLogBytes;
        row.ReplayBytes = totals.ReplayBytes;
        row.Accounts = totals.Accounts;
        row.Projects = totals.Projects;
        row.Scenes = totals.Scenes;
        row.SceneRevisions = totals.Uploads;
        row.Sessions = totals.Sessions;
        row.UpdatedAtUtc = nowUtc;
        await db.SaveChangesAsync(cancellationToken);
    }
}
