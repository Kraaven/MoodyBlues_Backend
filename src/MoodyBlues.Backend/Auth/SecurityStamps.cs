using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Auth;

/// <summary>
/// Makes access tokens revocable. Every token carries the account's <see cref="User.SecurityStamp"/>, and every
/// authenticated request compares it with the stored one, so rotating the stamp (<see cref="RotateAsync"/>)
/// ends all existing access tokens at once instead of waiting out their lifetime. Deleting the account
/// ends them too, since there is no stored stamp left to match.
///
/// The stored stamp is cached per user in memory so the check does not cost a query per request. Every change
/// goes through <see cref="RotateAsync"/>, which replaces the cached value in the same process, so the cache is
/// never stale for a rotation; the short <see cref="CacheLifetime"/> only bounds the damage of an out-of-band
/// change (an account deleted by hand, a second instance).
/// </summary>
public static class SecurityStamps
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);

    private static string CacheKey(Guid userId) => $"sstamp:{userId:N}";

    /// <summary>True when the principal's stamp claim matches the user's current stamp; false for a missing claim or user.</summary>
    public static async Task<bool> IsCurrentAsync(
        MoodyBluesDbContext db,
        IMemoryCache cache,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        if (!CurrentUser.TryGetUserId(principal, out Guid userId) ||
            !Guid.TryParse(principal.FindFirstValue(JwtTokenService.SecurityStampClaimType), out Guid claimed))
        {
            return false;
        }

        Guid? current = await GetAsync(db, cache, userId, cancellationToken);
        return current == claimed;
    }

    /// <summary>The user's stored stamp (cached), or null when the account does not exist.</summary>
    public static async Task<Guid?> GetAsync(MoodyBluesDbContext db, IMemoryCache cache, Guid userId, CancellationToken cancellationToken = default)
    {
        if (cache.TryGetValue(CacheKey(userId), out Guid cached))
        {
            return cached;
        }

        Guid? stored = await db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => (Guid?)u.SecurityStamp)
            .FirstOrDefaultAsync(cancellationToken);
        if (stored is { } stamp)
        {
            // A missing user is not cached: deleted accounts are rare and must never be answered from a stale hit.
            cache.Set(CacheKey(userId), stamp, CacheLifetime);
        }

        return stored;
    }

    /// <summary>
    /// Gives the user a new stamp, saves it (together with anything else changed on the same context) and
    /// replaces the cached one, so every access token issued so far stops working. Returns the new stamp, or
    /// null when the user does not exist. The caller issues the token for the current sign-in after this.
    /// Used by password reset, and by sign out everywhere, suspension, role changes and account deletion.
    /// </summary>
    public static async Task<Guid?> RotateAsync(MoodyBluesDbContext db, IMemoryCache cache, Guid userId, CancellationToken cancellationToken = default)
    {
        User? user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null)
        {
            cache.Remove(CacheKey(userId));
            return null;
        }

        user.SecurityStamp = Guid.NewGuid();
        await db.SaveChangesAsync(cancellationToken);
        cache.Set(CacheKey(userId), user.SecurityStamp, CacheLifetime);
        return user.SecurityStamp;
    }

    /// <summary>Forgets the cached stamp, for code that deletes the account.</summary>
    public static void Forget(IMemoryCache cache, Guid userId) => cache.Remove(CacheKey(userId));
}
