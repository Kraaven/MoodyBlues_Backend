using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Common;

namespace MoodyBlues.Backend.Data;

/// <summary>
/// An account's consumption against its limits, shown on every project page. The limits are per account, so
/// everything here counts all of the owner's projects, except <see cref="ProjectStorageUsedBytes"/> (this project's share
/// of <see cref="StorageUsedBytes"/>). A limit of 0 means unlimited. "Today" is the rolling last 24 hours.
/// <see cref="RecordedBytesToday"/> sums the raw-log size of sessions created in that window; a live session's size is
/// only written every ten seconds, so it lags slightly.
/// </summary>
public sealed record ProjectUsageResponse(
    long StorageUsedBytes,
    long StorageLimitBytes,
    long ProjectStorageUsedBytes,
    int RecordingSessions,
    int ConcurrentSessionsLimit,
    int SessionsToday,
    int SessionsPerDayLimit,
    long RecordedBytesToday,
    long RecordedBytesPerDayLimit,
    int Projects,
    int ProjectsLimit);

/// <summary>The numbers behind an account's limits.</summary>
public sealed record AccountUsage(int Projects, long StorageBytes, int RecordingSessions, int SessionsToday, long RecordedBytesToday);

public static class ProjectUsage
{
    public static readonly TimeSpan DayWindow = TimeSpan.FromHours(24);

    /// <summary>What the account has used so far, across all its projects.</summary>
    public static async Task<AccountUsage> ForUserAsync(MoodyBluesDbContext db, Guid userId)
    {
        DateTime since = DateTime.UtcNow - DayWindow;
        List<Guid> projectIds = await db.Projects.Where(p => p.UserId == userId).Select(p => p.Id).ToListAsync();
        long storage = await StorageQuota.UsedByUserAsync(db, userId);
        int recording = await db.Sessions.CountAsync(s => projectIds.Contains(s.ProjectId) && s.Status == SessionStatus.Recording);
        int sessionsToday = await db.Sessions.CountAsync(s => projectIds.Contains(s.ProjectId) && s.CreatedAtUtc > since);
        long recordedToday = await db.Sessions
            .Where(s => projectIds.Contains(s.ProjectId) && s.CreatedAtUtc > since)
            .SumAsync(s => s.RawLogSizeBytes);

        return new AccountUsage(projectIds.Count, storage, recording, sessionsToday, recordedToday);
    }

    public static async Task<ProjectUsageResponse> GetAsync(MoodyBluesDbContext db, EffectiveLimits limits, Guid userId, Guid projectId)
    {
        AccountUsage account = await ForUserAsync(db, userId);
        return new ProjectUsageResponse(
            account.StorageBytes,
            limits.StorageBytes,
            await StorageQuota.UsedBytesAsync(db, projectId),
            account.RecordingSessions,
            limits.MaxConcurrentRecordings,
            account.SessionsToday,
            limits.MaxSessionsPerDay,
            account.RecordedBytesToday,
            limits.MaxRecordedBytesPerDay,
            account.Projects,
            limits.MaxProjects);
    }
}
