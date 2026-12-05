using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;
using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Common;

/// <summary>
/// What one account may do right now: every limit as the admin-set override when the account has one and the global
/// default (<see cref="AppSettings"/>) otherwise. 0 means unlimited. Per-account limits count everything the
/// account owns, across its projects. <c>RetentionDays</c> is the age after which unpinned finished sessions are deleted (0 = never).
/// </summary>
public sealed record EffectiveLimits(
    long StorageBytes,
    int MaxProjects,
    int MaxConcurrentRecordings,
    int MaxSessionsPerDay,
    long MaxRecordedBytesPerDay,
    int MaxSessionMinutes,
    long MaxSessionBytes,
    long MaxSceneUploadBytes,
    int MaxRevisionsPerScene,
    int RetentionDays,
    long MinFreeDiskBytes)
{
    /// <summary>Zero (unlimited) is <see cref="TimeSpan.Zero"/>.</summary>
    public TimeSpan MaxSessionDuration => TimeSpan.FromMinutes(MaxSessionMinutes);
}

/// <summary>
/// The one resolver of limits (<see cref="ForUserAsync"/>). Results are cached in memory, because the handshake, every
/// upload and the stream's periodic checks all ask; every admin change calls <see cref="Invalidate"/>, which drops
/// every cached entry at once. The short lifetime only bounds staleness if the database is edited by hand or
/// by a second instance.
/// </summary>
public static class Limits
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(1);
    private const string TokenKey = "limits:token";
    private const string SettingsKey = "limits:settings";

    /// <summary>The settings row, or a row of defaults when none was saved yet. The returned object is a copy.</summary>
    public static async Task<AppSettings> SettingsAsync(MoodyBluesDbContext db, IMemoryCache cache, CancellationToken cancellationToken = default)
    {
        if (!cache.TryGetValue(SettingsKey, out AppSettings? settings) || settings is null)
        {
            settings = await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken) ?? new AppSettings();
            cache.Set(SettingsKey, settings, Options(cache));
        }

        return Copy(settings);
    }

    /// <summary>The account's effective limits (override, else default). An unknown account gets the defaults.</summary>
    public static async Task<EffectiveLimits> ForUserAsync(MoodyBluesDbContext db, IMemoryCache cache, Guid userId, CancellationToken cancellationToken = default)
    {
        string key = $"limits:user:{userId:N}";
        if (cache.TryGetValue(key, out EffectiveLimits? cached) && cached is not null)
        {
            return cached;
        }

        AppSettings settings = await SettingsAsync(db, cache, cancellationToken);
        UserLimits? overrides = await db.UserLimits.AsNoTracking().FirstOrDefaultAsync(l => l.UserId == userId, cancellationToken);
        EffectiveLimits resolved = Resolve(settings, overrides);
        cache.Set(key, resolved, Options(cache));
        return resolved;
    }

    /// <summary>Override where set, default otherwise. Public so the admin views show exactly what is enforced.</summary>
    public static EffectiveLimits Resolve(AppSettings defaults, UserLimits? overrides) => new(
        overrides?.StorageBytes ?? defaults.StorageBytes,
        overrides?.MaxProjects ?? defaults.MaxProjects,
        overrides?.MaxConcurrentRecordings ?? defaults.MaxConcurrentRecordings,
        overrides?.MaxSessionsPerDay ?? defaults.MaxSessionsPerDay,
        overrides?.MaxRecordedBytesPerDay ?? defaults.MaxRecordedBytesPerDay,
        overrides?.MaxSessionMinutes ?? defaults.MaxSessionMinutes,
        overrides?.MaxSessionBytes ?? defaults.MaxSessionBytes,
        overrides?.MaxSceneUploadBytes ?? defaults.MaxSceneUploadBytes,
        overrides?.MaxRevisionsPerScene ?? defaults.MaxRevisionsPerScene,
        overrides?.RetentionDays ?? defaults.RetentionDays,
        defaults.MinFreeDiskBytes);

    /// <summary>Forgets every cached setting and limit; call after any admin change to them.</summary>
    public static void Invalidate(IMemoryCache cache)
    {
        if (cache.TryGetValue(TokenKey, out CancellationTokenSource? source) && source is not null)
        {
            cache.Remove(TokenKey);
            source.Cancel();
        }

        cache.Remove(SettingsKey);
    }

    /// <summary>Entries share one change token, so <see cref="Invalidate"/> expires them all.</summary>
    private static MemoryCacheEntryOptions Options(IMemoryCache cache)
    {
        CancellationTokenSource source = cache.GetOrCreate(TokenKey, entry =>
        {
            entry.SetSlidingExpiration(TimeSpan.FromHours(1));
            return new CancellationTokenSource();
        })!;
        return new MemoryCacheEntryOptions()
            .SetAbsoluteExpiration(CacheLifetime)
            .AddExpirationToken(new CancellationChangeToken(source.Token));
    }

    private static AppSettings Copy(AppSettings s) => new()
    {
        Id = s.Id,
        RegistrationOpen = s.RegistrationOpen,
        StorageBytes = s.StorageBytes,
        MaxProjects = s.MaxProjects,
        MaxConcurrentRecordings = s.MaxConcurrentRecordings,
        MaxSessionsPerDay = s.MaxSessionsPerDay,
        MaxRecordedBytesPerDay = s.MaxRecordedBytesPerDay,
        MaxSessionMinutes = s.MaxSessionMinutes,
        MaxSessionBytes = s.MaxSessionBytes,
        MaxSceneUploadBytes = s.MaxSceneUploadBytes,
        MaxRevisionsPerScene = s.MaxRevisionsPerScene,
        RetentionDays = s.RetentionDays,
        MinFreeDiskBytes = s.MinFreeDiskBytes,
        UpdatedAtUtc = s.UpdatedAtUtc,
        UpdatedByUserId = s.UpdatedByUserId,
    };
}
