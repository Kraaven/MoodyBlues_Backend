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
