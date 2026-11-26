using MoodyBlues.Backend.Logging;

namespace MoodyBlues.Backend.Email;

/// <summary>
/// Used when no SMTP server is configured: writes the email to the console log instead of sending
/// it, so a development server (or a first deployment) is usable by reading the verification code
/// from the log. Program.cs warns at startup when it is active.
/// </summary>
public sealed class ConsoleEmailSender : IEmailSender
{
    public Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        ConsoleLog.Warn($"SMTP is not configured; email not sent. To: {message.To} | Subject: {message.Subject}{Environment.NewLine}{message.TextBody}");
        return Task.CompletedTask;
    }
}
