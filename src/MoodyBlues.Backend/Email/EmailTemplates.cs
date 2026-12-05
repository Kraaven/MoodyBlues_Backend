namespace MoodyBlues.Backend.Email;

/// <summary>The emails the server sends: short, plain, from "MoodyBlues". Every one has a text and an inline-styled HTML body.</summary>
public static class EmailTemplates
{
    public static EmailMessage RegisterCode(string to, string code) => CodeEmail(
        to,
        "Your MoodyBlues verification code",
        "Use this code to finish creating your MoodyBlues account:",
        code,
        "It expires in 10 minutes. If you did not try to create an account, ignore this email.");

    public static EmailMessage PasswordResetCode(string to, string code) => CodeEmail(
        to,
        "Reset your MoodyBlues password",
        "Use this code to reset your MoodyBlues password:",
        code,
        "It expires in 10 minutes. If you did not ask for this, ignore this email; your password has not changed.");

    public static EmailMessage AdminLoginCode(string to, string code) => CodeEmail(
        to,
        "Your MoodyBlues admin sign-in code",
        "Use this code to finish signing in to the MoodyBlues admin dashboard:",
        code,
        "It expires in 10 minutes. If you did not just sign in, someone knows your password: change it.");

    /// <summary>An admin created this account. The code lets the invited person choose a password and accept the terms (<c>POST /auth/invite/accept</c>).</summary>
    public static EmailMessage Invite(string to, string code) => CodeEmail(
        to,
        "You have been invited to MoodyBlues",
        "An account was created for you on MoodyBlues. To accept the invitation, open MoodyBlues, choose \"Accept invitation\", enter this email address and this code, and choose a password:",
        code,
        "It expires in 72 hours. If you did not expect this, ignore this email.");

    /// <summary>The code that confirms a new email address for an account that is changing its address.</summary>
    public static EmailMessage ChangeEmailCode(string to, string code) => CodeEmail(
        to,
        "Confirm your new MoodyBlues email address",
        "Use this code to confirm this address as your new MoodyBlues email:",
        code,
        "It expires in 10 minutes. If you did not ask for this, ignore this email; nothing has changed.");

    /// <summary>Sent to the account's address after its password was changed from the account page.</summary>
    public static EmailMessage PasswordChanged(string to) => Notice(
        to,
        "Your MoodyBlues password was changed",
        "The password of your MoodyBlues account was just changed, and every other device was signed out.",
        "If this was you, nothing more is needed. If it was not, use \"Forgot password\" to reset it right away.");

    /// <summary>Sent to the OLD address after the account's email was changed, so a hijacked account cannot move silently.</summary>
    public static EmailMessage EmailChanged(string to, string newEmail) => Notice(
        to,
        "Your MoodyBlues email address was changed",
        $"The email address of your MoodyBlues account was just changed to {System.Net.WebUtility.HtmlEncode(newEmail)}. This address no longer receives MoodyBlues email.",
        "If this was not you, someone who knows your password has taken over the account. Contact the administrator of this MoodyBlues server.");

    /// <summary>Tells an owner that unpinned sessions will be deleted soon by the retention policy.</summary>
    public static EmailMessage RetentionWarning(string to, int sessionCount, DateTime firstDueUtc, int retentionDays) => Notice(
        to,
        "MoodyBlues sessions will be deleted soon",
        $"{sessionCount} of your recorded sessions {(sessionCount == 1 ? "is" : "are")} older than {retentionDays} days and will be deleted from {firstDueUtc:yyyy-MM-dd} (UTC).",
        "To keep a session, open it in MoodyBlues and choose Keep. Sessions you keep are never deleted automatically.");

    /// <summary>Tells a project's owner that replays finished building (or failed to) since the last such email.</summary>
    public static EmailMessage ReplayNotification(string to, string projectName, int ready, int failed)
    {
        string name = System.Net.WebUtility.HtmlEncode(projectName);
        var parts = new List<string>();
        if (ready > 0)
        {
            parts.Add($"{ready} {(ready == 1 ? "replay is" : "replays are")} ready");
        }

        if (failed > 0)
        {
            parts.Add($"{failed} {(failed == 1 ? "replay" : "replays")} failed to build");
        }

        return Notice(
            to,
            failed > 0 && ready == 0 ? $"A MoodyBlues replay failed to build ({projectName})" : $"New MoodyBlues replays ({projectName})",
            $"In project {name}: {string.Join(" and ", parts)}.",
            "Open the project's recordings in MoodyBlues to watch or rebuild them. Change these emails in the project's notification settings; you get at most one every 10 minutes per project.");
    }

    /// <summary>A problem the administrator should look at (disk space, a failed compile, a missed backup).</summary>
    public static EmailMessage Alert(string to, string subject, string detail) => Notice(
        to,
        $"[MoodyBlues alert] {subject}",
        System.Net.WebUtility.HtmlEncode(detail),
        "You get at most one alert of each kind every 6 hours.");

    /// <summary>Sent instead of a code when someone registers an address that already has an account, so the owner learns of it without the form revealing it.</summary>
    public static EmailMessage AccountExists(string to) => new(
        to,
        "You already have a MoodyBlues account",
        "Someone tried to create a MoodyBlues account with this email address, but one already exists.\n\n" +
        "If it was you, sign in, or use \"Forgot password\" to choose a new password.\n" +
        "If it was not you, you can ignore this email.\n\n" +
        "MoodyBlues",
        Wrap(
            "<p style=\"margin:0 0 12px\">Someone tried to create a MoodyBlues account with this email address, but one already exists.</p>" +
            "<p style=\"margin:0 0 12px\">If it was you, sign in, or use &ldquo;Forgot password&rdquo; to choose a new password.</p>" +
            "<p style=\"margin:0;color:#6b7280\">If it was not you, you can ignore this email.</p>"));

    /// <summary>A plain notice: a heading line, a message and a muted footer. <paramref name="message"/> may contain HTML-encoded text.</summary>
    private static EmailMessage Notice(string to, string subject, string message, string footer) => new(
        to,
        subject,
        $"{System.Net.WebUtility.HtmlDecode(message)}\n\n{footer}\n\nMoodyBlues",
        Wrap(
            $"<p style=\"margin:0 0 12px\">{message}</p>" +
            $"<p style=\"margin:0;color:#6b7280\">{footer}</p>"));

    private static EmailMessage CodeEmail(string to, string subject, string intro, string code, string footer) => new(
        to,
        subject,
        $"{intro}\n\n{code}\n\n{footer}\n\nMoodyBlues",
        Wrap(
            $"<p style=\"margin:0 0 12px\">{intro}</p>" +
            $"<p style=\"margin:0 0 12px;font-size:32px;font-weight:700;letter-spacing:6px;font-family:monospace\">{code}</p>" +
            $"<p style=\"margin:0;color:#6b7280\">{footer}</p>"));

    private static string Wrap(string content) =>
        "<div style=\"font-family:system-ui,-apple-system,Segoe UI,sans-serif;font-size:15px;line-height:1.5;color:#111827;max-width:480px;margin:0 auto;padding:24px\">" +
        "<p style=\"margin:0 0 20px;font-size:18px;font-weight:700\">MoodyBlues</p>" +
        content +
        "</div>";
}
