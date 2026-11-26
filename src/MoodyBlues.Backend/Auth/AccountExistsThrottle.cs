using System.Collections.Concurrent;

namespace MoodyBlues.Backend.Auth;

/// <summary>
/// Lets at most one "an account already exists" email through per address per <see cref="Window"/>, so
/// registering a victim's address over and over cannot turn the server into a mail cannon (the per-client
/// rate limit alone does not stop many clients). The state is in memory only: a restart forgets it, which
/// at worst allows one extra notice per address, an acceptable trade for not needing a table.
/// </summary>
public sealed class AccountExistsThrottle(TimeProvider? time = null)
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private const int PruneThreshold = 1000;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSent = new();

    /// <summary>True (and starts the window) when no notice went to <paramref name="email"/> within <see cref="Window"/>.</summary>
    public bool TryAcquire(string email)
    {
        DateTimeOffset now = _time.GetUtcNow();
        if (_lastSent.Count > PruneThreshold)
        {
            foreach (KeyValuePair<string, DateTimeOffset> entry in _lastSent)
            {
                if (now - entry.Value >= Window)
                {
                    _lastSent.TryRemove(entry);
                }
            }
        }

        // Atomic per key: of concurrent callers only one wins the slot.
        bool acquired = false;
        _lastSent.AddOrUpdate(
            email,
            _ =>
            {
                acquired = true;
                return now;
            },
            (_, last) =>
            {
                if (now - last >= Window)
                {
                    acquired = true;
                    return now;
                }

                return last;
            });
        return acquired;
    }
}
