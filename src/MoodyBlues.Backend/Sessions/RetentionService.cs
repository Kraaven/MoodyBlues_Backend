using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Logging;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Sessions;

/// <summary>When an unpinned finished session is due for deletion, shared by the session lists and the retention job.</summary>
public static class Retention
{
    /// <summary>
    /// The time the retention job may delete the session: its creation plus the retention. Null when it is never deleted: retention is off
    /// (0 days), the owner pinned it, or it is not finished (only Ready and Failed sessions are ever deleted).
    /// </summary>
    public static DateTime? DeleteAfterUtc(Session session, int retentionDays) =>
        retentionDays > 0 && !session.Pinned && session.Status is SessionStatus.Ready or SessionStatus.Failed
            ? session.CreatedAtUtc.AddDays(retentionDays)
            : null;
}

/// <summary>
/// The daily retention job. For every account whose effective retention (<see cref="EffectiveLimits.RetentionDays"/>) is above 0 it deletes
/// the unpinned, finished (Ready or Failed) sessions older than that, through <see cref="SessionDeletion"/> (row, audit entry, then files).
///
/// The owner is warned first, by one email (at most one per <see cref="WarningInterval"/> per account) that lists how many sessions are coming up: a session is warned about once
/// <see cref="WarningLead"/> before it is due (<see cref="Session.RetentionWarnedAtUtc"/> records it, so the email goes out once), and
/// is deleted only after it was warned at least <see cref="MinimumNotice"/> ago. So lowering an account's retention does not delete
/// old sessions at the next run: it warns about them, and they go a few days later unless pinned.
/// </summary>
public sealed class RetentionService(IServiceScopeFactory scopeFactory, StoragePaths paths) : BackgroundService
{
    public static readonly TimeSpan WarningLead = TimeSpan.FromDays(7);

    /// <summary>An account gets at most one warning email in this time.</summary>
    public static readonly TimeSpan WarningInterval = TimeSpan.FromDays(7);

    public static readonly TimeSpan MinimumNotice = TimeSpan.FromDays(5);

    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Not at the very start, when the server is busy bringing everything else up.
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try
                {
                    using IServiceScope scope = scopeFactory.CreateScope();
                    await RunOnceAsync(
                        scope.ServiceProvider.GetRequiredService<MoodyBluesDbContext>(),
                        scope.ServiceProvider.GetRequiredService<IMemoryCache>(),
                        scope.ServiceProvider.GetRequiredService<EmailQueue>(),
                        paths,
                        DateTime.UtcNow);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ConsoleLog.Error("Retention job failed.", ex);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>One pass over every account. Public for tests.</summary>
    public static async Task RunOnceAsync(MoodyBluesDbContext db, IMemoryCache cache, EmailQueue emails, StoragePaths paths, DateTime nowUtc)
    {
        AppSettings settings = await Limits.SettingsAsync(db, cache);
        Dictionary<Guid, UserLimits> overrides = await db.UserLimits.AsNoTracking().ToDictionaryAsync(l => l.UserId);
        var owners = await db.Users.AsNoTracking().Select(u => new { u.Id, u.Email }).ToListAsync();

        int deleted = 0, warned = 0;
        foreach (var owner in owners)
        {
            overrides.TryGetValue(owner.Id, out UserLimits? limits);
            int days = Limits.Resolve(settings, limits).RetentionDays;
            if (days <= 0)
            {
                continue;
            }

            DateTime dueWithinLead = nowUtc - TimeSpan.FromDays(days) + WarningLead;
            List<Session> candidates = await db.Sessions
                .Where(s => !s.Pinned &&
                            (s.Status == SessionStatus.Ready || s.Status == SessionStatus.Failed) &&
                            s.CreatedAtUtc <= dueWithinLead &&
                            db.Projects.Any(p => p.Id == s.ProjectId && p.UserId == owner.Id))
                .ToListAsync();

            var toWarn = new List<(Session Session, DateTime Date)>();
            foreach (Session session in candidates)
            {
                DateTime dueAt = Retention.DeleteAfterUtc(session, days)!.Value;
                if (dueAt <= nowUtc && session.RetentionWarnedAtUtc is { } warnedAt && nowUtc - warnedAt >= MinimumNotice)
                {
                    await SessionDeletion.DeleteAsync(db, paths, session, userId: null, AuditLog.SessionRetentionDelete, $"retention {days} days");
                    deleted++;
                }
                else if (session.RetentionWarnedAtUtc is null)
                {
                    // The date the email names is when the session can actually go: not before the minimum notice has passed.
                    toWarn.Add((session, dueAt > nowUtc + MinimumNotice ? dueAt : nowUtc + MinimumNotice));
                }
            }

            // At most one warning email per account per WarningInterval, listing every session due within the lead that was not warned about yet.
            // Sessions left unwarned (because one went out recently) are not deleted either, as deletion needs a warning; they go in the next email.
            if (toWarn.Count > 0)
            {
                User user = (await db.Users.FindAsync(owner.Id))!;
                if (user.RetentionWarningSentAtUtc is not { } lastSent || nowUtc - lastSent >= WarningInterval)
                {
                    foreach ((Session session, _) in toWarn)
                    {
                        session.RetentionWarnedAtUtc = nowUtc;
                    }

                    user.RetentionWarningSentAtUtc = nowUtc;
                    emails.Enqueue(EmailTemplates.RetentionWarning(owner.Email, toWarn.Count, toWarn.Min(w => w.Date), days));
                    warned += toWarn.Count;
                    await db.SaveChangesAsync();
                }
            }
        }

        if (deleted + warned > 0)
        {
            ConsoleLog.Info($"Retention: deleted {deleted} session(s), warned about {warned}.");
        }
    }
}
