using System.Text.RegularExpressions;
using MoodyBlues.Backend.Email;

namespace MoodyBlues.Backend.Tests;

/// <summary>Reads what the endpoints put on the <see cref="EmailQueue"/>, in place of a mail server.</summary>
public static partial class TestEmails
{
    public static List<EmailMessage> Drain(EmailQueue queue)
    {
        var messages = new List<EmailMessage>();
        while (queue.Reader.TryRead(out EmailMessage? message))
        {
            messages.Add(message);
        }

        return messages;
    }

    /// <summary>The single email queued, which must carry a code.</summary>
    public static string TakeCode(EmailQueue queue)
    {
        EmailMessage message = Assert.Single(Drain(queue));
        Match match = EightDigits().Match(message.TextBody);
        Assert.True(match.Success, "The email has no 8-digit code.");
        return match.Value;
    }

    [GeneratedRegex(@"\b\d{8}\b")]
    private static partial Regex EightDigits();
}
