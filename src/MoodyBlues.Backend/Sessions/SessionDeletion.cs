using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Sessions;

/// <summary>
/// Deletes one finished session: the row (with its audit entry, saved together) and then its files. The one path for the owner's
/// "delete" and for the retention job. A recording or compiling session must not be passed in; callers refuse those.
/// </summary>
public static class SessionDeletion
{
    public static async Task DeleteAsync(MoodyBluesDbContext db, StoragePaths paths, Session session, Guid? userId, string auditAction, string? note = null)
    {
        db.Notes.RemoveRange(await db.Notes.Where(n => n.SessionId == session.Id).ToListAsync());
        db.Sessions.Remove(session);
        AuditLog.Add(
            db,
            userId,
            auditAction,
            session.Id.ToString(),
            $"{session.ProjectId}/{session.SceneId}, recorded {session.CreatedAtUtc:u}, {session.RawLogSizeBytes + session.ReplaySizeBytes} bytes" +
            (note is null ? "" : $", {note}"));
        await db.SaveChangesAsync();

        // Files after the row, as in SceneDeletion: a failure leaves an orphaned folder, never a row without files.
        SceneDeletion.TryDeleteDirectory(paths.SessionFull(StoragePaths.SessionDir(session.ProjectId, session.Id)));
    }
}
