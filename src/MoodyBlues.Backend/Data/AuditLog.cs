using MoodyBlues.Backend.Logging;

namespace MoodyBlues.Backend.Data;

/// <summary>
/// Writes <see cref="AuditEvent"/> rows (and a console line) for destructive and security-relevant
/// dashboard actions. Callers save the row together with the change it describes, so an audit
/// record exists exactly when the change happened.
/// </summary>
public static class AuditLog
{
    public const string SceneDelete = "scene.delete";
    public const string SceneVersionDelete = "scene.version.delete";
    public const string SceneArchiveDelete = "scene.archive.delete";
    public const string SessionDelete = "session.delete";
    public const string SessionRetentionDelete = "session.retention.delete";
    public const string SessionPin = "session.pin";
    public const string SessionShare = "session.share";
    public const string SessionShareReset = "session.share.reset";
    public const string SessionShareSettings = "session.share.settings";
    public const string ProjectShareDefaults = "project.share.defaults";
    public const string RecordKeyRotate = "project.recordKey.rotate";
    public const string UploadKeyRotate = "project.uploadKey.rotate";
    public const string ProjectRecordingPause = "project.recording.pause";
    public const string ProjectRecordingResume = "project.recording.resume";
    public const string ProjectRename = "project.rename";
    public const string ProjectNotifications = "project.notifications";
    public const string ProjectDelete = "project.delete";

    // Account self-service. The target is the account's id.
    public const string AccountPasswordChange = "account.password.change";
    public const string AccountEmailChange = "account.email.change";
    public const string AccountEmailChangeRequest = "account.email.request";
    public const string AccountSignOutEverywhere = "account.signout.everywhere";
    public const string AccountExport = "account.export";
    public const string AccountDelete = "account.delete";


    // Admin actions. The target of the account ones is the affected account's id.
    public const string AdminLogin = "admin.login";
    public const string AdminUserInvite = "admin.user.invite";
    public const string AdminUserReinvite = "admin.user.reinvite";
    public const string AdminUserLimits = "admin.user.limits";
    public const string AdminUserSuspend = "admin.user.suspend";
    public const string AdminUserUnsuspend = "admin.user.unsuspend";
    public const string AdminUserDelete = "admin.user.delete";
    public const string AdminSettings = "admin.settings";
    public const string AdminJobRetry = "admin.job.retry";

    /// <summary>Adds the row to the context; the caller's SaveChanges stores it.</summary>
    public static void Add(MoodyBluesDbContext db, Guid? userId, string action, string target, string detail)
    {
        db.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid(),
            AtUtc = DateTime.UtcNow,
            UserId = userId,
            Action = action,
            Target = target.Length > 512 ? target[..512] : target,
            Detail = detail.Length > 2048 ? detail[..2048] : detail,
        });
        ConsoleLog.Info($"Audit: {action} {target} by user {userId?.ToString() ?? "-"}: {detail}");
    }
}
