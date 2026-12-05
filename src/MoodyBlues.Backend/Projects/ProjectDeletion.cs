using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Projects;

/// <summary>
/// Deletes a project with everything in it: every scene (with its versions and sessions) through <see cref="SceneDeletion"/>, sessions of
/// scenes that were never uploaded, the project row (which also ends its record and upload keys and every share link of its sessions),
/// and then the project's directories. The one path for deleting a project and for deleting an account.
/// </summary>
public static class ProjectDeletion
{
    /// <summary>Sessions that are recording or compiling right now; a project with any of them must not be deleted by its owner.</summary>
    public static Task<bool> HasActiveSessionsAsync(MoodyBluesDbContext db, Guid projectId) =>
        db.Sessions.AnyAsync(s => s.ProjectId == projectId && (s.Status == SessionStatus.Recording || s.Status == SessionStatus.Compiling));

    /// <summary>
    /// Removes the project's rows and files. Live recordings are closed first (<see cref="SceneDeletion"/> does that for the ones of a
    /// scene; the rest are aborted here). With <paramref name="auditAction"/> the project's own deletion is audited in the same save
    /// as the project row; account deletion writes one entry for everything instead.
    /// </summary>
    public static async Task<DeletionResult> DeleteAsync(
        MoodyBluesDbContext db,
        StoragePaths paths,
        ActiveConnections connections,
        Project project,
        Guid? userId = null,
        string? auditAction = null)
    {
        int versions = 0, sessionCount = 0;
        long bytes = 0;

        List<Scene> scenes = await db.Scenes.Where(s => s.ProjectId == project.Id).ToListAsync();
        foreach (Scene scene in scenes)
        {
            List<SceneRevision> revisions = await db.SceneRevisions.Where(r => r.ProjectId == project.Id && r.SceneId == scene.SceneId).ToListAsync();
            DeletionResult done = await SceneDeletion.DeleteAsync(db, paths, connections, project.Id, scene.SceneId, revisions, deleteScene: true);
            versions += done.Versions;
            sessionCount += done.Sessions;
            bytes += done.Bytes;
        }

        List<Session> leftover = await db.Sessions.Where(s => s.ProjectId == project.Id).ToListAsync();
        connections.Abort(leftover.Where(s => s.Status == SessionStatus.Recording).Select(s => s.Id));
        sessionCount += leftover.Count;
        bytes += leftover.Sum(s => s.RawLogSizeBytes + s.ReplaySizeBytes);
        db.Sessions.RemoveRange(leftover);
        db.Projects.Remove(project);
        if (auditAction is not null)
        {
            AuditLog.Add(db, userId, auditAction, project.Id.ToString(),
                $"deleted project '{project.Name}': {scenes.Count} scene(s), {versions} version(s), {sessionCount} session(s), {bytes} bytes");
        }

        await db.SaveChangesAsync();

        SceneDeletion.TryDeleteDirectory(paths.SceneFull(project.Id.ToString("N")));
        SceneDeletion.TryDeleteDirectory(paths.SessionFull(project.Id.ToString("N")));
        return new DeletionResult(versions, sessionCount, bytes);
    }
}
