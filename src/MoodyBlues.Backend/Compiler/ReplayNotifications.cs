using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;

namespace MoodyBlues.Backend.Compiler;

/// <summary>
/// Optional "your replay is ready / failed" emails, per project (<see cref="Project.NotifyOnReplay"/>). The compile worker marks a session
/// <see cref="Session.NotificationPending"/> when it finishes one the setting asks about, and <see cref="FlushAsync"/> turns the pending ones of each
/// project into a single email: a project is emailed at most once per <see cref="Debounce"/>, and whatever finished meanwhile is batched into
/// the next email, so a burst of recordings never floods the owner.
/// </summary>
public static class ReplayNotifications
{
    public static readonly TimeSpan Debounce = TimeSpan.FromMinutes(10);

    /// <summary>Marks the just-finished (Ready or Failed) session for the next email, when its project's setting wants it. Saved by the caller.</summary>
    public static async Task MarkAsync(MoodyBluesDbContext db, Session session, CancellationToken cancellationToken)
    {
        ReplayNotifyMode mode = await db.Projects
            .Where(p => p.Id == session.ProjectId)
            .Select(p => p.NotifyOnReplay)
            .FirstOrDefaultAsync(cancellationToken);
        session.NotificationPending = mode == ReplayNotifyMode.All || (mode == ReplayNotifyMode.Failures && session.Status == SessionStatus.Failed);
    }

    /// <summary>Queues one email for every project that has pending sessions and was not emailed within <see cref="Debounce"/>. Returns the emails queued.</summary>
    public static async Task<int> FlushAsync(MoodyBluesDbContext db, EmailQueue emails, DateTime nowUtc, CancellationToken cancellationToken)
    {
        List<Session> pending = await db.Sessions
            .Where(s => s.NotificationPending)
            .ToListAsync(cancellationToken);
        if (pending.Count == 0)
        {
            return 0;
        }

        int sent = 0;
        foreach (IGrouping<Guid, Session> group in pending.GroupBy(s => s.ProjectId))
        {
            Project? project = await db.Projects.FirstOrDefaultAsync(p => p.Id == group.Key, cancellationToken);
            string? owner = project is null
                ? null
                : await db.Users.Where(u => u.Id == project.UserId && u.SuspendedAtUtc == null).Select(u => u.Email).FirstOrDefaultAsync(cancellationToken);
            if (project is null || owner is null || project.NotifyOnReplay == ReplayNotifyMode.Off)
            {
                // Nobody to tell (or the owner switched it off since): drop the marks.
                foreach (Session s in group)
                {
                    s.NotificationPending = false;
                }

                continue;
            }

            if (project.LastReplayNotifiedAtUtc is { } last && nowUtc - last < Debounce)
            {
                continue; // stays pending; the next flush after the window sends it
            }

            // Failures only: a session that became Ready while the setting changed is not mentioned.
            List<Session> relevant = project.NotifyOnReplay == ReplayNotifyMode.All
                ? group.ToList()
                : group.Where(s => s.Status == SessionStatus.Failed).ToList();
            int ready = relevant.Count(s => s.Status == SessionStatus.Ready);
            int failed = relevant.Count(s => s.Status == SessionStatus.Failed);
            if (ready + failed > 0)
            {
                emails.Enqueue(EmailTemplates.ReplayNotification(owner, project.Name, ready, failed));
                project.LastReplayNotifiedAtUtc = nowUtc;
                sent++;
            }

            foreach (Session s in group)
            {
                s.NotificationPending = false;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return sent;
    }
}
