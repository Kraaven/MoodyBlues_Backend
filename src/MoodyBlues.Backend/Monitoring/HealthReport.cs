using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Monitoring;

/// <summary>The body of <c>GET /health</c>. Nothing here is a path or a secret: it is served to anyone who can reach the server.</summary>
public sealed record HealthResponse(
    string Status,
    string Database,
    long? DiskFreeBytes,
    long DiskLowThresholdBytes,
    int CompileQueue,
    DateTime? LastBackupUtc);

/// <summary>
/// The service's vital signs for an uptime monitor. "ok" when everything is fine; "degraded" (still HTTP 200, since the service
/// works) when the disk is below twice the reserve, the last backup is older than 26 hours, or the compile queue has not moved; "down"
/// with HTTP 503 only when the database cannot be reached. Cheap: a connection check and two counts.
/// </summary>
public static class HealthReport
{
    public const string Ok = "ok";
    public const string Degraded = "degraded";
    public const string Down = "down";

    /// <summary>Queued or compiling sessions older than this (on top of one compile timeout) count as a stuck queue.</summary>
    private static readonly TimeSpan QueueGrace = TimeSpan.FromMinutes(20);

    public sealed record DiskState(long? FreeBytes, long ThresholdBytes, bool IsLow);

    /// <summary>Free space of the tighter data volume against twice the reserve. A reserve of 0 disables the guard, so it is never low.</summary>
    public static DiskState MeasureDisk(ServerConfig config, long minFreeBytes)
    {
        long threshold = minFreeBytes * 2;
        long free = Math.Min(DiskSpace.FreeBytes(config.ScenesDir), DiskSpace.FreeBytes(config.SessionsDir));
        long? reported = free == long.MaxValue ? null : free;
        return new DiskState(reported, threshold, threshold > 0 && reported is { } f && f < threshold);
    }

    public static async Task<(int StatusCode, HealthResponse Body)> BuildAsync(
        MoodyBluesDbContext db, Microsoft.Extensions.Caching.Memory.IMemoryCache cache, ServerConfig config, DateTime nowUtc)
    {
        DateTime? lastBackup = BackupStatus.LastBackupUtc(config);
        bool reachable;
        try
        {
            reachable = await db.Database.CanConnectAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            reachable = false;
        }

        if (!reachable)
        {
            return (StatusCodes.Status503ServiceUnavailable, new HealthResponse(Down, "down", null, 0, 0, lastBackup));
        }

        EffectiveLimits defaults = Limits.Resolve(await Limits.SettingsAsync(db, cache), null);
        DiskState disk = MeasureDisk(config, defaults.MinFreeDiskBytes);

        DateTime stuckBefore = nowUtc - config.CompileTimeout - QueueGrace;
        int queue = await db.Sessions.CountAsync(s => s.Status == SessionStatus.Queued || s.Status == SessionStatus.Compiling);
        bool stuck = await db.Sessions.AnyAsync(s => (s.Status == SessionStatus.Queued || s.Status == SessionStatus.Compiling) && s.LastActivityUtc < stuckBefore);

        bool degraded = disk.IsLow || stuck || BackupStatus.IsStale(config, lastBackup, nowUtc);
        return (
            StatusCodes.Status200OK,
            new HealthResponse(degraded ? Degraded : Ok, "ok", disk.FreeBytes, disk.ThresholdBytes, queue, lastBackup));
    }
}
