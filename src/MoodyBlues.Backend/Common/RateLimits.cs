using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;

namespace MoodyBlues.Backend.Common;

/// <summary>
/// Per-client-IP rate limits. Behind the reverse proxy the client IP comes from forwarded headers,
/// which are trusted only when MOODYBLUES_TRUST_FORWARDED_HEADERS is set (the backend must then be
/// reachable only through the proxy, as docker-compose does). With Cloudflare in front, the
/// right-most X-Forwarded-For entry is a Cloudflare edge address shared by many clients, so the
/// <c>CF-Connecting-IP</c> header Cloudflare sets is used instead, but only when
/// MOODYBLUES_TRUST_CLOUDFLARE is set: the header is client-controlled unless the origin accepts
/// traffic from Cloudflare's IP ranges alone, and otherwise anyone could pick their own bucket.
/// </summary>
public static class RateLimits
{
    /// <summary>Login and registration: slows credential stuffing (PBKDF2 is deliberately expensive).</summary>
    public const string Auth = "auth";

    /// <summary>Endpoints that send an email (registration, password reset): 5 per 10 minutes, so they cannot be used to flood an inbox or the SMTP quota.</summary>
    public const string Email = "email";

    /// <summary>The admin API (<c>/api/admin</c>): a handful of people, so 120 requests a minute per client is generous and still bounds password guessing on the re-authenticated actions.</summary>
    public const string Admin = "admin";

    /// <summary>Account page reads (<c>GET /api/account</c>, sign-out-everywhere): dashboard-like, 120 per minute per client.</summary>
    public const string AccountRead = "account-read";

    /// <summary>Sensitive account mutations (password, email change, delete): 10 per minute per client.</summary>
    public const string AccountWrite = "account-write";

    /// <summary>Account data export: 5 per hour per client (the limiter runs before authentication, so the client IP is the key).</summary>
    public const string AccountExport = "account-export";

    /// <summary>Unity-facing endpoints: handshake, stream connect, scene upload.</summary>
    public const string Ingest = "ingest";

    /// <summary>Anonymous public share links: view, replay and scene downloads.</summary>
    public const string Share = "share";

    /// <summary>Handshakes per minute from one client IP with one key.</summary>
    public const int HandshakePerKeyPermits = 30;

    private const string CloudflareClientIpHeader = "CF-Connecting-IP";

    public static IServiceCollection AddMoodyBluesRateLimits(this IServiceCollection services, bool trustCloudflare)
    {
        return services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            // On top of the per-IP Ingest policy, /handshake is limited per client IP and per key, so one
            // leaked record key cannot be hammered from a single address, and one noisy build does not
            // use up an office's whole per-IP budget for other keys. A global limiter runs in addition to
            // the endpoint's own policy.
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                if (!context.Request.Path.Equals("/handshake", StringComparison.OrdinalIgnoreCase))
                {
                    return RateLimitPartition.GetNoLimiter("other");
                }

                return RateLimitPartition.GetFixedWindowLimiter(
                    HandshakeKey(context, trustCloudflare),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = HandshakePerKeyPermits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
            });

            options.AddPolicy(Auth, context => RateLimitPartition.GetFixedWindowLimiter(
                ClientKey(context, trustCloudflare),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

            options.AddPolicy(AccountRead, context => RateLimitPartition.GetFixedWindowLimiter(
                ClientKey(context, trustCloudflare),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

            options.AddPolicy(AccountWrite, context => RateLimitPartition.GetFixedWindowLimiter(
                ClientKey(context, trustCloudflare),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

            options.AddPolicy(AccountExport, context => RateLimitPartition.GetFixedWindowLimiter(
                ClientKey(context, trustCloudflare),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromHours(1), QueueLimit = 0 }));

            options.AddPolicy(Email, context => RateLimitPartition.GetFixedWindowLimiter(
                ClientKey(context, trustCloudflare),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 }));

            options.AddPolicy(Admin, context => RateLimitPartition.GetFixedWindowLimiter(
                ClientKey(context, trustCloudflare),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

            options.AddPolicy(Ingest, context => RateLimitPartition.GetFixedWindowLimiter(
                ClientKey(context, trustCloudflare),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));

            options.AddPolicy(Share, context => RateLimitPartition.GetFixedWindowLimiter(
                ClientKey(context, trustCloudflare),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 240, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
    }

    /// <summary>Client IP plus a prefix of the key's hash, so the key itself is never held as a dictionary key.</summary>
    internal static string HandshakeKey(HttpContext context, bool trustCloudflare)
    {
        string? key = context.Request.Headers[Data.IngestAccess.HeaderName];
        string keyPart = string.IsNullOrEmpty(key) ? "nokey" : Hashing.Sha256Hex(key.Length > 128 ? key[..128] : key)[..12];
        return $"handshake:{ClientKey(context, trustCloudflare)}:{keyPart}";
    }

    internal static string ClientKey(HttpContext context, bool trustCloudflare)
    {
        if (trustCloudflare &&
            context.Request.Headers.TryGetValue(CloudflareClientIpHeader, out var cf) &&
            System.Net.IPAddress.TryParse(cf.ToString(), out var cfAddress))
        {
            return cfAddress.ToString();
        }

        return context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }
}
