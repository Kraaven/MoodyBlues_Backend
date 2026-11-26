namespace MoodyBlues.Backend.Email;

public sealed record EmailMessage(string To, string Subject, string TextBody, string HtmlBody);

/// <summary>Delivers one email. Only <see cref="EmailDispatchService"/> calls it, never a request handler.</summary>
public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken ct);
}
