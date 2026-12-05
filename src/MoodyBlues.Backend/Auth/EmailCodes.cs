using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Auth;

/// <summary>
/// One-time 8-digit codes emailed to prove control of an address: to finish registering and to reset
/// a password. A hundred million possible codes is guessable by brute force, so the defence is the
/// limits: <see cref="MaxAttempts"/> guesses kill a code (counted atomically in the database before the
/// guess is evaluated, so parallel guesses cannot exceed it), it lives <see cref="Lifetime"/>, it can be
/// used once, a new one cannot be requested within <see cref="ResendCooldown"/>, and at most
/// <see cref="MaxCodesPerDay"/> are issued per address and purpose per rolling 24 hours. Only an HMAC of
/// the code is stored.
/// </summary>
public static class EmailCodes
{
    public const int MaxAttempts = 5;

    public const int CodeDigits = 8;

    /// <summary>Codes issued per address and purpose in any rolling <see cref="IssueWindow"/>.</summary>
    public const int MaxCodesPerDay = 5;

    public static readonly TimeSpan IssueWindow = TimeSpan.FromHours(24);

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// An invitation is emailed by an admin to someone who may read it days later, so its code lives 72 hours. The same attempt
    /// limit applies, which is what keeps a longer life safe.
    /// </summary>
    public static readonly TimeSpan InviteLifetime = TimeSpan.FromHours(72);

    /// <summary>How long a code of this purpose lives.</summary>
    public static TimeSpan LifetimeOf(EmailCodePurpose purpose) => purpose == EmailCodePurpose.Invite ? InviteLifetime : Lifetime;

    public static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A new code for the address and purpose, which makes every earlier live code unusable; null when the
    /// latest one is younger than <see cref="ResendCooldown"/> or <see cref="MaxCodesPerDay"/> were already
    /// issued in the last 24 hours (the caller answers the client identically either way). Rows younger than
    /// 24 hours are kept, even when consumed, because they are the issue history.
    /// </summary>
    public static async Task<string?> IssueAsync(
        MoodyBluesDbContext db,
        ServerConfig config,
        string email,
        EmailCodePurpose purpose)
    {
        DateTime now = DateTime.UtcNow;
        DateTime windowStart = now - IssueWindow;
        List<EmailCode> recent = await db.EmailCodes
            .Where(c => c.Email == email && c.Purpose == purpose && c.CreatedAtUtc > windowStart)
            .ToListAsync();
        if (recent.Any(c => now - c.CreatedAtUtc < ResendCooldown) || recent.Count >= MaxCodesPerDay)
        {
            return null;
        }

        // Older codes stop working the moment a new one exists.
        foreach (EmailCode live in recent.Where(c => c.ConsumedAtUtc == null))
        {
            live.ConsumedAtUtc = now;
        }

        // Opportunistic cleanup of rows past the history window, so the table stays small.
        db.EmailCodes.RemoveRange(await db.EmailCodes.Where(c => c.CreatedAtUtc <= windowStart).ToListAsync());

        string code = RandomNumberGenerator.GetInt32(0, 100_000_000).ToString("D" + CodeDigits);
        db.EmailCodes.Add(new EmailCode
        {
            Id = Guid.NewGuid(),
            Email = email,
            Purpose = purpose,
            CodeHash = Hash(config, purpose, email, code),
            CreatedAtUtc = now,
            ExpiresAtUtc = now.Add(LifetimeOf(purpose)),
        });
        await db.SaveChangesAsync();
        return code;
    }

    /// <summary>
    /// The consumed code when <paramref name="code"/> matches the live one for the address; otherwise null.
    /// Every guess is counted first, in one atomic statement that only succeeds while the code has attempts
    /// left and is unused, and the guess is evaluated only if that succeeded. Consuming is atomic as well,
    /// so concurrent requests with the right code cannot both succeed.
    /// </summary>
    public static async Task<EmailCode?> VerifyAsync(
        MoodyBluesDbContext db,
        ServerConfig config,
        string email,
        EmailCodePurpose purpose,
        string? code)
    {
        DateTime now = DateTime.UtcNow;
        EmailCode? live = await db.EmailCodes
            .AsNoTracking()
            .Where(c => c.Email == email && c.Purpose == purpose && c.ConsumedAtUtc == null && c.ExpiresAtUtc > now && c.Attempts < MaxAttempts)
            .OrderByDescending(c => c.CreatedAtUtc)
            .FirstOrDefaultAsync();
        if (live is null)
        {
            return null;
        }

        if (!await TryCountAttemptAsync(db, live.Id))
        {
            return null;
        }

        byte[] expected = Encoding.ASCII.GetBytes(live.CodeHash);
        byte[] actual = Encoding.ASCII.GetBytes(Hash(config, purpose, email, (code ?? string.Empty).Trim()));
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            return null;
        }

        if (!await TryConsumeAsync(db, live.Id, now))
        {
            return null;
        }

        live.ConsumedAtUtc = now;
        return live;
    }

    /// <summary>Adds one guess to the code; false when it has none left or is no longer live.</summary>
    private static async Task<bool> TryCountAttemptAsync(MoodyBluesDbContext db, Guid id)
    {
        if (db.Database.IsRelational())
        {
            int updated = await db.EmailCodes
                .Where(c => c.Id == id && c.Attempts < MaxAttempts && c.ConsumedAtUtc == null)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.Attempts, c => c.Attempts + 1));
            return updated == 1;
        }

        // The in-memory provider (tests) has no ExecuteUpdate and no concurrency to defend against.
        EmailCode? tracked = await db.EmailCodes.FirstOrDefaultAsync(c => c.Id == id && c.Attempts < MaxAttempts && c.ConsumedAtUtc == null);
        if (tracked is null)
        {
            return false;
        }

        tracked.Attempts++;
        await db.SaveChangesAsync();
        return true;
    }

    /// <summary>Marks the code used; false when something else already did.</summary>
    private static async Task<bool> TryConsumeAsync(MoodyBluesDbContext db, Guid id, DateTime now)
    {
        if (db.Database.IsRelational())
        {
            int updated = await db.EmailCodes
                .Where(c => c.Id == id && c.ConsumedAtUtc == null)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.ConsumedAtUtc, now));
            return updated == 1;
        }

        EmailCode? tracked = await db.EmailCodes.FirstOrDefaultAsync(c => c.Id == id && c.ConsumedAtUtc == null);
        if (tracked is null)
        {
            return false;
        }

        tracked.ConsumedAtUtc = now;
        await db.SaveChangesAsync();
        return true;
    }

    /// <summary>HMAC-SHA256 over "{purpose}:{email}:{code}", so a code issued for one purpose or address is useless for another.</summary>
    private static string Hash(ServerConfig config, EmailCodePurpose purpose, string email, string code)
    {
        byte[] key = HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            Encoding.UTF8.GetBytes(config.JwtSecret),
            outputLength: 32,
            salt: null,
            info: Encoding.UTF8.GetBytes("moodyblues email code v1"));
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{purpose}:{email}:{code}")));
    }
}
