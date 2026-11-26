using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Auth;

/// <summary>
/// One-time 6-digit codes emailed to prove control of an address: to finish registering and to reset
/// a password. A million possible codes is guessable by brute force, so the defence is the limits:
/// <see cref="MaxAttempts"/> wrong guesses kill a code, it lives <see cref="Lifetime"/>, and a new one
/// cannot be requested within <see cref="ResendCooldown"/>. Only an HMAC of the code is stored.
/// </summary>
public static class EmailCodes
{
    public const int MaxAttempts = 5;

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);

    /// <summary>
    /// A new code for the address and purpose, replacing any earlier one; null when the latest one is
    /// younger than <see cref="ResendCooldown"/> (the caller answers the client identically either way).
    /// In that cooldown case a supplied <paramref name="pendingPasswordHash"/> still replaces the one on the
    /// live code, so the latest submitted password is the one the account gets. This is handled here rather
    /// than by the caller because only this method has already loaded the live code, and it keeps the
    /// "null means: send no email" contract unchanged.
    /// </summary>
    public static async Task<string?> IssueAsync(
        MoodyBluesDbContext db,
        ServerConfig config,
        string email,
        EmailCodePurpose purpose,
        string? pendingPasswordHash = null)
    {
        DateTime now = DateTime.UtcNow;
        List<EmailCode> existing = await db.EmailCodes.Where(c => c.Email == email && c.Purpose == purpose).ToListAsync();
        if (existing.Any(c => now - c.CreatedAtUtc < ResendCooldown))
        {
            if (pendingPasswordHash is not null)
            {
                foreach (EmailCode live in existing.Where(c => c.ConsumedAtUtc == null && c.ExpiresAtUtc > now))
                {
                    live.PendingPasswordHash = pendingPasswordHash;
                }

                await db.SaveChangesAsync();
            }

            return null;
        }

        // Opportunistic cleanup of other addresses' long-dead codes, so the table stays small.
        DateTime staleBefore = now.AddDays(-1);
        existing.AddRange(await db.EmailCodes.Where(c => c.ExpiresAtUtc < staleBefore).ToListAsync());
        db.EmailCodes.RemoveRange(existing);

        string code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        db.EmailCodes.Add(new EmailCode
        {
            Id = Guid.NewGuid(),
            Email = email,
            Purpose = purpose,
            CodeHash = Hash(config, purpose, email, code),
            PendingPasswordHash = pendingPasswordHash,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.Add(Lifetime),
        });
        await db.SaveChangesAsync();
        return code;
    }

    /// <summary>The consumed code when <paramref name="code"/> matches the live one for the address; otherwise null (and a wrong guess is counted).</summary>
    public static async Task<EmailCode?> VerifyAsync(
        MoodyBluesDbContext db,
        ServerConfig config,
        string email,
        EmailCodePurpose purpose,
        string? code)
    {
        DateTime now = DateTime.UtcNow;
        EmailCode? live = await db.EmailCodes
            .Where(c => c.Email == email && c.Purpose == purpose && c.ConsumedAtUtc == null && c.ExpiresAtUtc > now && c.Attempts < MaxAttempts)
            .OrderByDescending(c => c.CreatedAtUtc)
            .FirstOrDefaultAsync();
        if (live is null)
        {
            return null;
        }

        byte[] expected = Encoding.ASCII.GetBytes(live.CodeHash);
        byte[] actual = Encoding.ASCII.GetBytes(Hash(config, purpose, email, (code ?? string.Empty).Trim()));
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            live.Attempts++;
            await db.SaveChangesAsync();
            return null;
        }

        live.ConsumedAtUtc = now;
        await db.SaveChangesAsync();
        return live;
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
