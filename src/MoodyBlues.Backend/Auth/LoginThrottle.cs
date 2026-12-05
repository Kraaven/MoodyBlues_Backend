using System.Collections.Concurrent;

namespace MoodyBlues.Backend.Auth;

/// <summary>
/// Login throttle with two limits over a rolling <see cref="Window"/>:
/// <list type="bullet">
/// <item><see cref="MaxFailuresPerClient"/> failures for one (email, client IP) pair block that pair only. Someone
/// guessing an owner's password from their own address locks themselves out, not the owner, who can still sign in
/// from anywhere else.</item>
/// <item><see cref="MaxFailuresPerEmail"/> failures for one email from any addresses block that email for everyone.
/// This is what stops a distributed guesser, and it is deliberately high enough that an attacker cannot reach it by
/// hammering from one address (that address is blocked after 10) without a botnet's worth of addresses.</item>
/// </list>
/// Keyed by the submitted email whether or not an account exists, so the throttle itself reveals nothing.
/// Failures made while blocked are not recorded, so a block cannot be extended by hammering it.
/// State is in memory: a restart (or a second instance) forgets it, which at worst grants one extra window of guesses.
/// </summary>
public sealed class LoginThrottle(TimeProvider? time = null)
{
    public const int MaxFailuresPerClient = 10;

    public const int MaxFailuresPerEmail = 50;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private const int PruneThreshold = 5000;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _perClient = new();
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _perEmail = new();

    /// <summary>How long until this email may be tried from this client again, or null when it may be tried now.</summary>
    public TimeSpan? BlockedFor(string email, string client)
    {
        DateTimeOffset now = _time.GetUtcNow();
        TimeSpan? byClient = RemainingBlock(_perClient, ClientKey(email, client), MaxFailuresPerClient, now);
        TimeSpan? byEmail = RemainingBlock(_perEmail, email, MaxFailuresPerEmail, now);
        return (byClient, byEmail) switch
        {
            ({ } a, { } b) => a > b ? a : b,
            ({ } a, null) => a,
            (null, { } b) => b,
            _ => null,
        };
    }

    /// <summary>Records a failed login against both limits. Call only when <see cref="BlockedFor"/> was null.</summary>
    public void RecordFailure(string email, string client)
    {
        DateTimeOffset now = _time.GetUtcNow();
        if (_perClient.Count + _perEmail.Count > PruneThreshold)
        {
            Prune(_perClient, now);
            Prune(_perEmail, now);
        }

        Add(_perClient, ClientKey(email, client), MaxFailuresPerClient, now);
        Add(_perEmail, email, MaxFailuresPerEmail, now);
    }

    /// <summary>
    /// Forgets this client's failures for the email after a successful login. The email-wide count is kept: it
    /// belongs to every address that guessed, and one success from the owner must not wipe a distributed attacker's tally.
    /// </summary>
    public void Reset(string email, string client) => _perClient.TryRemove(ClientKey(email, client), out _);

    private static string ClientKey(string email, string client) => $"{client}|{email}";

    private TimeSpan? RemainingBlock(ConcurrentDictionary<string, List<DateTimeOffset>> map, string key, int limit, DateTimeOffset now)
    {
        if (!map.TryGetValue(key, out List<DateTimeOffset>? list))
        {
            return null;
        }

        lock (list)
        {
            list.RemoveAll(t => t <= now - Window);
            if (list.Count < limit)
            {
                return null;
            }

            // The block lifts when the failure that put the count at the limit leaves the window.
            return list[^limit] + Window - now;
        }
    }

    private static void Add(ConcurrentDictionary<string, List<DateTimeOffset>> map, string key, int limit, DateTimeOffset now)
    {
        List<DateTimeOffset> list = map.GetOrAdd(key, _ => []);
        lock (list)
        {
            list.RemoveAll(t => t <= now - Window);
            if (list.Count < limit)
            {
                list.Add(now);
            }
        }
    }

    private static void Prune(ConcurrentDictionary<string, List<DateTimeOffset>> map, DateTimeOffset now)
    {
        foreach (KeyValuePair<string, List<DateTimeOffset>> entry in map)
        {
            bool stale;
            lock (entry.Value)
            {
                stale = entry.Value.Count == 0 || entry.Value[^1] <= now - Window;
            }

            if (stale)
            {
                map.TryRemove(entry);
            }
        }
    }
}
