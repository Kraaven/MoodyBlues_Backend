using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using MoodyBlues.Backend.Logging;

namespace MoodyBlues.Backend.Email;

/// <summary>
/// Outgoing email waiting to be sent. Endpoints only enqueue and answer, so the response time never
/// shows whether an account exists (an SMTP round trip would happen for one case and not the other).
/// Bounded: if the sender falls far behind, the oldest message is dropped rather than growing memory.
/// </summary>
public sealed class EmailQueue
{
    private readonly Channel<EmailMessage> _channel = Channel.CreateBounded<EmailMessage>(
        new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
        _ => ConsoleLog.Warn("Email queue is full; dropped the oldest message."));

    public void Enqueue(EmailMessage message) => _channel.Writer.TryWrite(message);

    public ChannelReader<EmailMessage> Reader => _channel.Reader;
}

/// <summary>Drains <see cref="EmailQueue"/> into <see cref="IEmailSender"/>. A failed send is logged and dropped: the user asks for a new code.</summary>
public sealed class EmailDispatchService(EmailQueue queue, IEmailSender sender) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (EmailMessage message in queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await sender.SendAsync(message, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ConsoleLog.Error($"Could not send email '{message.Subject}'.", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}
