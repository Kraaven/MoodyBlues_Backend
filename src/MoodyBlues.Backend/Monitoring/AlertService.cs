using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Caching.Memory;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Logging;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Monitoring;

public enum AlertKind
{
    DiskLow,
    CompileFailed,
    SceneProcessingFailed,
    BackupStale,
}

/// <summary>
/// Emails the admin (<see cref="ServerConfig.AdminEmail"/>) when something needs attention: free disk below twice the reserve, a
/// failed compile or scene processing, a backup that stopped. Each kind is sent at most once per <see cref="Debounce"/>, in memory:
/// a restart may repeat an alert, which is acceptable, and a burst of failed compiles must not become a burst of emails. Without
/// an admin address nothing is sent.
/// </summary>
public sealed class AlertService(EmailQueue emails, ServerConfig config, TimeProvider? time = null)
{
    public static readonly TimeSpan Debounce = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<AlertKind, DateTime> _lastSent = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Queues the alert unless one of this kind went out in the last <see cref="Debounce"/>. Returns whether it was queued.</summary>
    public bool Report(AlertKind kind, string subject, string detail)
    {
        if (string.IsNullOrEmpty(config.AdminEmail))
        {
            return false;
        }

        DateTime now = _time.GetUtcNow().UtcDateTime;
        bool send = false;
        _lastSent.AddOrUpdate(
            kind,
            _ =>
            {
                send = true;
                return now;
            },
            (_, last) =>
            {
                if (now - last < Debounce)
                {
                    return last;
                }

                send = true;
                return now;
            });

        if (send)
        {
            emails.Enqueue(EmailTemplates.Alert(config.AdminEmail, subject, detail));
            ConsoleLog.Warn($"Alert sent to the admin: {subject}");
        }

        return send;
    }
}

/// <summary>
/// Every few minutes checks what no request would notice: the free disk (against twice the reserve, the admin setting) and the
/// age of the last backup, and reports them through <see cref="AlertService"/>.
/// </summary>
public sealed class AlertMonitorService(IServiceScopeFactory scopeFactory, ServerConfig config, AlertService alerts) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                await CheckAsync(
                    scope.ServiceProvider.GetRequiredService<MoodyBluesDbContext>(),
                    scope.ServiceProvider.GetRequiredService<IMemoryCache>(),
                    stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ConsoleLog.Error("Alert monitor failed.", ex);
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

    /// <summary>One round of checks. Public for tests.</summary>
    public async Task CheckAsync(MoodyBluesDbContext db, IMemoryCache cache, CancellationToken cancellationToken)
    {
        EffectiveLimits defaults = Limits.Resolve(await Limits.SettingsAsync(db, cache, cancellationToken), null);
        HealthReport.DiskState disk = HealthReport.MeasureDisk(config, defaults.MinFreeDiskBytes);
        if (disk.IsLow)
        {
            alerts.Report(
                AlertKind.DiskLow,
                "MoodyBlues is running low on disk space",
                $"Free space is {Format(disk.FreeBytes ?? 0)}, below twice the reserve of {Format(defaults.MinFreeDiskBytes)}. " +
                "Uploads and recordings are refused below the reserve itself. Free some space or raise the volume.");
        }

        DateTime now = DateTime.UtcNow;
        DateTime? last = BackupStatus.LastBackupUtc(config);
        if (BackupStatus.IsStale(config, last, now))
        {
            alerts.Report(
                AlertKind.BackupStale,
                "MoodyBlues backup is overdue",
                last is { } time
                    ? $"The last successful backup finished at {time:u}, more than {BackupStatus.StaleAfter.TotalHours:F0} hours ago. Check the backup timer and its log (journalctl -u moodyblues-backup)."
                    : "No backup has been recorded since the server started. Check the backup timer and its log (journalctl -u moodyblues-backup).");
        }
    }

    private static string Format(long bytes) => $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
}
