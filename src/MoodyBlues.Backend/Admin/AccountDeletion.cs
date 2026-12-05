using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Logging;
using MoodyBlues.Backend.Projects;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Admin;

/// <summary>
/// Deletes an account with everything it owns: every project goes through <see cref="ProjectDeletion"/> (live recordings are closed,
/// scenes with their versions and sessions, leftover sessions, files), then refresh
/// tokens, pending email codes and the account itself follow, and the files are removed after the rows. Dropping the
/// account row also ends its access tokens, since no stored security stamp is left to match.
/// </summary>
public static class AccountDeletion
{
    /// <summary>
    /// Deletes the account. <paramref name="actorId"/> is who asked (an admin, or the account itself) and <paramref name="auditAction"/>
    /// the audit entry's action; the entry is saved in the same step as the account's removal.
    /// </summary>
    public static async Task<DeletionResult> DeleteAsync(
        MoodyBluesDbContext db,
        IMemoryCache cache,
        StoragePaths paths,
        ActiveConnections connections,
        User user,
        Guid actorId,
        string auditAction = AuditLog.AdminUserDelete)
    {
        List<Project> projects = await db.Projects.Where(p => p.UserId == user.Id).ToListAsync();
        int versions = 0, sessionCount = 0;
        long bytes = 0;

        foreach (Project project in projects)
        {
            DeletionResult done = await ProjectDeletion.DeleteAsync(db, paths, connections, project);
            versions += done.Versions;
            sessionCount += done.Sessions;
            bytes += done.Bytes;
        }

        db.RefreshTokens.RemoveRange(await db.RefreshTokens.Where(t => t.UserId == user.Id).ToListAsync());
        db.EmailCodes.RemoveRange(await db.EmailCodes.Where(c => c.Email == user.Email).ToListAsync());
        db.UserLimits.RemoveRange(await db.UserLimits.Where(l => l.UserId == user.Id).ToListAsync());
        AuditLog.Add(db, actorId, auditAction, user.Id.ToString(),
            $"deleted {user.Email}: {projects.Count} project(s), {versions} scene version(s), {sessionCount} session(s), {bytes} bytes");
        db.Users.Remove(user);
        await db.SaveChangesAsync();
        SecurityStamps.Forget(cache, user.Id);

        ConsoleLog.Info($"Deleted account {user.Id} by {actorId}: {projects.Count} project(s), {sessionCount} session(s), {bytes} bytes.");
        return new DeletionResult(versions, sessionCount, bytes);
    }
}
