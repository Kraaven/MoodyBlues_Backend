using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using MoodyBlues.Backend.Config;

namespace MoodyBlues.Backend.Email;

/// <summary>
/// Sends through the SMTP server in <see cref="ServerConfig"/>. One short-lived connection per
/// message: the volume is a few emails a minute at most, so pooling is not worth the state.
/// </summary>
public sealed class SmtpEmailSender : IEmailSender
{
    private readonly ServerConfig _config;
    private readonly SecureSocketOptions _security;

    public SmtpEmailSender(ServerConfig config)
    {
        _config = config;
        _security = config.SmtpSecurity switch
        {
            "starttls" => SecureSocketOptions.StartTls,
            "ssl" => SecureSocketOptions.SslOnConnect,
            "none" => SecureSocketOptions.None,
            _ => throw new InvalidOperationException("MOODYBLUES_SMTP_SECURITY must be 'starttls', 'ssl' or 'none'."),
        };
    }

    public async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        var mime = new MimeMessage();
        mime.From.Add(MailboxAddress.Parse(_config.SmtpFrom ?? $"MoodyBlues <no-reply@{_config.PublicHost}>"));
        mime.To.Add(MailboxAddress.Parse(message.To));
        mime.Subject = message.Subject;
        mime.Body = new BodyBuilder { TextBody = message.TextBody, HtmlBody = message.HtmlBody }.ToMessageBody();

        using var client = new SmtpClient();
        await client.ConnectAsync(_config.SmtpHost!, _config.SmtpPort, _security, ct);
        if (!string.IsNullOrEmpty(_config.SmtpUser))
        {
            await client.AuthenticateAsync(_config.SmtpUser, _config.SmtpPassword ?? string.Empty, ct);
        }

        await client.SendAsync(mime, ct);
        await client.DisconnectAsync(quit: true, ct);
    }
}
