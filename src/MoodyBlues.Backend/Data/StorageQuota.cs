using Microsoft.EntityFrameworkCore;

namespace MoodyBlues.Backend.Data;

/// <summary>Disk space used, from the sizes recorded in the database.</summary>
public static class StorageQuota
{
    /// <summary>One project's scene and session files.</summary>
    public static async Task<long> UsedBytesAsync(MoodyBluesDbContext db, Guid projectId) =>
        await UsedBytesAsync(db, [projectId]);

    /// <summary>Everything an account owns, across all its projects: the figure its storage limit is checked against.</summary>
    public static async Task<long> UsedByUserAsync(MoodyBluesDbContext db, Guid userId)
    {
        List<Guid> projectIds = await db.Projects.Where(p => p.UserId == userId).Select(p => p.Id).ToListAsync();
        return await UsedBytesAsync(db, projectIds);
    }

    private static async Task<long> UsedBytesAsync(MoodyBluesDbContext db, List<Guid> projectIds)
    {
        long scenes = await db.SceneRevisions
            .Where(r => projectIds.Contains(r.ProjectId))
            .SumAsync(r => r.RawSizeBytes + (r.OptimizedSizeBytes ?? 0));

        long sessions = await db.Sessions
            .Where(s => projectIds.Contains(s.ProjectId))
            .SumAsync(s => s.RawLogSizeBytes + s.ReplaySizeBytes);

        return scenes + sessions;
    }
}
