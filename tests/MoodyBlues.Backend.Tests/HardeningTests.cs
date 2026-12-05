using System.Net;
using Microsoft.AspNetCore.Http;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Tests;

/// <summary>Startup refusals, response headers, the rate-limit client key and the handshake key.</summary>
public class HardeningTests
{
    private const string GoodSecret = "a-production-secret-of-more-than-32-bytes";

    private static ServerConfig Config(
        string scheme = "https",
        string? secret = GoodSecret,
        string? smtp = "smtp.example.com",
        string? keySecret = GoodSecret) =>
        new()
        {
            PublicScheme = scheme,
            JwtSecret = secret ?? ServerConfig.InsecureDefaultJwtSecret,
            KeyEncryptionSecret = keySecret ?? ServerConfig.InsecureDefaultKeyEncryptionSecret,
            SmtpHost = smtp,
        };

    [Fact]
    public void Https_WithTheDefaultJwtSecret_FailsStartup() =>
        Assert.Contains("MOODYBLUES_JWT_SECRET", Assert.Throws<InvalidOperationException>(() => StartupChecks.Validate(Config(secret: null))).Message);

    [Fact]
    public void Https_WithTheDefaultKeyEncryptionSecret_FailsStartup() =>
        Assert.Contains("MOODYBLUES_KEY_ENCRYPTION_SECRET", Assert.Throws<InvalidOperationException>(() => StartupChecks.Validate(Config(keySecret: null))).Message);

    [Fact]
    public void ShortKeyEncryptionSecret_FailsStartup() =>
        Assert.Contains("32 bytes", Assert.Throws<InvalidOperationException>(() => StartupChecks.Validate(Config(keySecret: "too-short"))).Message);

    [Fact]
    public void TrustedForwardedHeaders_WithoutTrustedProxies_FailsStartup()
    {
        var config = new ServerConfig { TrustForwardedHeaders = true };
        Assert.Contains("MOODYBLUES_TRUSTED_PROXIES", Assert.Throws<InvalidOperationException>(() => StartupChecks.Validate(config)).Message);

        StartupChecks.Validate(new ServerConfig { TrustForwardedHeaders = true, TrustedProxies = ["npm-proxy-1"] });
        StartupChecks.Validate(new ServerConfig { TrustedProxies = [] }); // not trusting headers needs no proxy list
    }

    [Fact]
    public void TrustedProxies_AreParsedFromACommaSeparatedList()
    {
        Assert.Empty(TrustedProxyList.Parse(null));
        Assert.Empty(TrustedProxyList.Parse("  , ,"));
        Assert.Equal(["npm-proxy-1", "10.0.0.5", "172.18.0.0/16"], TrustedProxyList.Parse(" npm-proxy-1, 10.0.0.5 ,,172.18.0.0/16 "));
    }

    [Fact]
    public void TrustedProxies_ResolveHostnamesAddressesAndNetworks()
    {
        var (addresses, networks) = TrustedProxyList.Resolve(
            ["npm-proxy-1", "10.0.0.5", "172.18.0.0/16", "::1"],
            host => host == "npm-proxy-1" ? [IPAddress.Parse("172.18.0.2"), IPAddress.Parse("172.19.0.2")] : throw new InvalidOperationException("unexpected lookup"));

        Assert.Equal(["172.18.0.2", "172.19.0.2", "10.0.0.5", "::1"], addresses.Select(a => a.ToString()));
        Assert.Equal("172.18.0.0/16", Assert.Single(networks).ToString());
    }

    [Fact]
    public void TrustedProxies_RejectBadCidrAndUnresolvableHosts()
    {
        Assert.Contains("CIDR", Assert.Throws<InvalidOperationException>(() => TrustedProxyList.Resolve(["10.0.0.0/99"], _ => [])).Message);
        Assert.Contains("could not resolve", Assert.Throws<InvalidOperationException>(() =>
            TrustedProxyList.Resolve(["ghost"], _ => throw new System.Net.Sockets.SocketException())).Message);
        Assert.Contains("no addresses", Assert.Throws<InvalidOperationException>(() => TrustedProxyList.Resolve(["empty"], _ => [])).Message);
    }

    [Fact]
    public void Https_WithoutSmtp_FailsStartup() =>
        Assert.Contains("MOODYBLUES_SMTP_HOST", Assert.Throws<InvalidOperationException>(() => StartupChecks.Validate(Config(smtp: null))).Message);

    [Fact]
    public void Https_WithSecretAndSmtp_Starts() => StartupChecks.Validate(Config());

    [Fact]
    public void PlainHttp_OnlyWarns_ForTheDefaultSecretAndMissingSmtp() => StartupChecks.Validate(Config(scheme: "http", secret: null, smtp: null));

    [Fact]
    public void ShortSecretAndWildcardCors_StillFailStartup()
    {
        Assert.Throws<InvalidOperationException>(() => StartupChecks.Validate(Config(secret: "too-short")));
        Assert.Throws<InvalidOperationException>(() => StartupChecks.Validate(new ServerConfig { CorsOrigins = ["*"] }));
    }

    [Fact]
    public void Hsts_IncludesSubDomains_OnlyOverHttps()
    {
        var https = new HeaderDictionary();
        var http = new HeaderDictionary();

        SecurityHeaders.Apply(https, Config());
        SecurityHeaders.Apply(http, Config(scheme: "http"));

        Assert.Equal("max-age=31536000; includeSubDomains", https["Strict-Transport-Security"]);
        Assert.False(http.ContainsKey("Strict-Transport-Security"));
    }

    private static HttpContext Context(string remote, string? cloudflare = null, string? ingestKey = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        if (cloudflare is not null)
        {
            context.Request.Headers["CF-Connecting-IP"] = cloudflare;
        }

        if (ingestKey is not null)
        {
            context.Request.Headers[IngestAccess.HeaderName] = ingestKey;
        }

        return context;
    }

    [Fact]
    public void ClientKey_IgnoresCfConnectingIp_UnlessCloudflareIsTrusted()
    {
        HttpContext spoofed = Context("203.0.113.9", cloudflare: "198.51.100.1");

        Assert.Equal("203.0.113.9", RateLimits.ClientKey(spoofed, trustCloudflare: false));
        Assert.Equal("198.51.100.1", RateLimits.ClientKey(spoofed, trustCloudflare: true));
    }

    [Fact]
    public void ClientKey_FallsBackToTheRemoteAddress_WhenTheHeaderIsMissingOrGarbage()
    {
        Assert.Equal("203.0.113.9", RateLimits.ClientKey(Context("203.0.113.9"), trustCloudflare: true));
        Assert.Equal("203.0.113.9", RateLimits.ClientKey(Context("203.0.113.9", cloudflare: "not-an-ip"), trustCloudflare: true));
    }

    [Fact]
    public void HandshakeKey_SeparatesKeysFromTheSameAddress_WithoutHoldingTheKey()
    {
        string a = RateLimits.HandshakeKey(Context("203.0.113.9", ingestKey: "mbr_aaaa"), trustCloudflare: false);
        string b = RateLimits.HandshakeKey(Context("203.0.113.9", ingestKey: "mbr_bbbb"), trustCloudflare: false);
        string c = RateLimits.HandshakeKey(Context("203.0.113.10", ingestKey: "mbr_aaaa"), trustCloudflare: false);

        Assert.NotEqual(a, b);
        Assert.NotEqual(a, c);
        Assert.Equal(a, RateLimits.HandshakeKey(Context("203.0.113.9", ingestKey: "mbr_aaaa"), trustCloudflare: false));
        Assert.DoesNotContain("mbr_aaaa", a);
    }
}

/// <summary>Npgsql rejects Unspecified DateTimes for timestamptz; the in-memory provider does not, so assert the Kind directly.</summary>
public class UtcTimeTests
{
    [Fact]
    public void StartOfDay_IsUtc()
    {
        DateTime start = UtcTime.StartOfDay(new DateOnly(2026, 3, 4));
        Assert.Equal(DateTimeKind.Utc, start.Kind);
        Assert.Equal(new DateTime(2026, 3, 4, 0, 0, 0, DateTimeKind.Utc), start);
    }

    [Theory]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Utc)]
    public void Normalize_AlwaysReturnsUtcKind(DateTimeKind kind) =>
        Assert.Equal(DateTimeKind.Utc, UtcTime.Normalize(new DateTime(2026, 3, 4, 12, 0, 0, kind)).Kind);

    [Fact]
    public void Normalize_TakesUnspecifiedAsAlreadyUtc() =>
        Assert.Equal(new DateTime(2026, 3, 4, 12, 0, 0, DateTimeKind.Utc), UtcTime.Normalize(new DateTime(2026, 3, 4, 12, 0, 0)));

    [Fact]
    public void RateLimitPolicies_ForAccountRoutes_AreSeparateFromAuth()
    {
        Assert.NotEqual(RateLimits.Auth, RateLimits.AccountRead);
        Assert.NotEqual(RateLimits.AccountRead, RateLimits.AccountWrite);
        Assert.NotEqual(RateLimits.AccountWrite, RateLimits.AccountExport);
    }
}
