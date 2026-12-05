namespace MoodyBlues.Backend.Config;

/// <summary>
/// Runtime configuration, read from <c>MOODYBLUES_*</c> environment variables (see
/// <see cref="FromEnvironment"/> and README.md for the full list).
/// </summary>
public sealed class ServerConfig
{
    /// <summary>Kestrel bind address. "0.0.0.0" in Docker.</summary>
    public string Host { get; init; } = "localhost";

    public int Port { get; init; } = 8765;

    /// <summary>
    /// Host clients can reach this server on, handed back in <c>webSocketUrl</c> and
    /// <c>sceneUploadUrl</c>. Separate from <see cref="Host"/> because a bind address such as
    /// 0.0.0.0 is not something a client can connect to.
    /// </summary>
    public string PublicHost { get; init; } = "localhost";

    /// <summary>"http" or "https"; controls ws:// vs wss:// in handshake URLs. TLS is terminated by the proxy.</summary>
    public string PublicScheme { get; init; } = "http";

    /// <summary>Port clients use; defaults to <see cref="Port"/>. Usually 443 behind a proxy.</summary>
    public int? PublicPort { get; init; }

    public string DbConnectionString { get; init; } = "Host=localhost;Port=5432;Database=moodyblues;Username=moodyblues;Password=moodyblues";

    /// <summary>Root for scene files: <c>{projectId:N}/{sceneId}/{hash}/raw-*.glb</c> and friends.</summary>
    public string ScenesDir { get; init; } = "data/scenes";

    /// <summary>Root for session files: <c>{projectId:N}/{sessionId:N}/raw.mblog</c> and <c>replay.mbr.gz</c>.</summary>
    public string SessionsDir { get; init; } = "data/sessions";

    /// <summary>
    /// A <c>/stream</c> connection that delivers no message for this long is closed. The client
    /// sends a KeepAlive every 5 s of real time, so this only fires when the client is gone.
    /// </summary>
    public TimeSpan StreamInactivityTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often the server sends a one-byte KeepAlive message down each <c>/stream</c>
    /// connection. The stream is otherwise client-to-server only, and a proxy in front of the
    /// backend (Cloudflare) cuts connections whose origin side stays silent, at about 60 s.
    /// </summary>
    public TimeSpan StreamHeartbeatInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// After a connection drops without EndSession, how long to wait for the client to reconnect
    /// before sealing the session and compiling it. The client's reconnect backoff totals 15 s.
    /// </summary>
    public TimeSpan ReconnectGracePeriod { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Largest accepted WebSocket message. The client's largest message setting is 128 KB; the
    /// margin covers a final message that is slightly over its packet target.
    /// </summary>
    public int MaxStreamMessageBytes { get; init; } = 160 * 1024;

    // Quotas are not configuration: they are admin-editable settings in the database (Data/AppSettings.cs, Common/Limits.cs).

    /// <summary>One compile is cancelled after this long, so a pathological log cannot stall the worker.</summary>
    public TimeSpan CompileTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Heap limit for the optimizer (Node) process that optimizes uploaded scenes.</summary>
    public int OptimizerMemoryLimitMb { get; init; } = 2048;

    /// <summary>The scene optimization script run with <c>node</c> (<c>tools/optimize-scene</c>, installed in the Docker image).</summary>
    public string OptimizerScript { get; init; } = "/opt/optimize-scene/optimize-scene.mjs";

    /// <summary>JWT signing secret. The default is insecure; Program.cs warns when it is in use.</summary>
    public string JwtSecret { get; init; } = InsecureDefaultJwtSecret;

    public const string InsecureDefaultJwtSecret = "insecure-dev-only-jwt-secret-change-me-1234567890";

    /// <summary>
    /// Secret the project keys are encrypted with at rest (<see cref="Data.IngestKeyProtector"/>). Separate from
    /// <see cref="JwtSecret"/> so that rotating or leaking one does not affect the other. The default is insecure;
    /// <see cref="StartupChecks"/> refuses it over https.
    /// </summary>
    public string KeyEncryptionSecret { get; init; } = InsecureDefaultKeyEncryptionSecret;

    public const string InsecureDefaultKeyEncryptionSecret = "insecure-dev-only-key-encryption-secret-1234567890";

    /// <summary>Origins the dashboard SPA is served from (comma-separated in the environment variable).</summary>
    public string[] CorsOrigins { get; init; } = ["http://localhost:5173"];

    /// <summary>Lifetime of the dashboard's access cookie (a JWT). Refreshed silently while the dashboard is open.</summary>
    public TimeSpan AccessTokenLifetime { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Lifetime of a refresh token. Each refresh replaces it, so this is how long a signed-in browser may stay idle.</summary>
    public TimeSpan RefreshTokenLifetime { get; init; } = TimeSpan.FromDays(14);

    /// <summary>
    /// SameSite mode of the dashboard cookies: "Lax", "Strict" or "None". Lax works when the
    /// dashboard and this API share a site (for example app.example.com and api.example.com).
    /// "None" is needed when they do not (for example a *.vercel.app dashboard), and requires
    /// HTTPS. Defaults to None over HTTPS and Lax over plain HTTP (local development).
    /// </summary>
    public string CookieSameSite { get; init; } = "Lax";

    /// <summary>
    /// Trust X-Forwarded-For/Proto. Only safe when the backend is reachable solely through the
    /// reverse proxy (docker-compose publishes no backend port).
    /// </summary>
    public bool TrustForwardedHeaders { get; init; }

    /// <summary>
    /// The reverse proxies whose X-Forwarded-* headers are believed, as written in
    /// <c>MOODYBLUES_TRUSTED_PROXIES</c>: hostnames, IP addresses or CIDR ranges (see <see cref="TrustedProxyList"/>).
    /// Required when <see cref="TrustForwardedHeaders"/> is on: trusting every sender would let any container
    /// on the shared proxy network spoof its client address.
    /// </summary>
    public string[] TrustedProxies { get; init; } = [];

    /// <summary>
    /// Use the <c>CF-Connecting-IP</c> header as the client address for rate limiting. Only safe when the
    /// origin accepts traffic from Cloudflare's IP ranges alone: otherwise anyone can send the header and
    /// pick their own rate-limit bucket.
    /// </summary>
    public bool TrustCloudflare { get; init; }

    /// <summary>
    /// The one admin account's email (<c>MOODYBLUES_ADMIN_EMAIL</c>). At every startup the account with this address is
    /// made an admin (created first if missing) and every other account is a plain user. Unset: there is no admin.
    /// </summary>
    public string? AdminEmail
    {
        get => _adminEmail;
        // Same normalisation as stored accounts (trim + lowercase), so "Support@X.com" matches the account "support@x.com".
        init => _adminEmail = value?.Trim().ToLowerInvariant();
    }

    private readonly string? _adminEmail;

    /// <summary>Password the admin account is created with (<c>MOODYBLUES_ADMIN_PASSWORD</c>); only used when the account does not exist yet.</summary>
    public string? AdminPassword { get; init; }

    /// <summary>
    /// File the backup job writes the time of its last successful run into (<c>MOODYBLUES_BACKUP_STATUS_FILE</c>, one ISO-8601 UTC
    /// timestamp; <c>deploy.sh backup</c> writes it, and docker-compose mounts its directory read-only). The health check, the
    /// admin overview and the stale-backup alert read it. Unset: backups are not monitored.
    /// </summary>
    public string? BackupStatusFile { get; init; }

    // ---- Email -------------------------------------------------------------------------------

    /// <summary>SMTP server for verification and password-reset emails. Unset: the codes are written to the console log instead.</summary>
    public string? SmtpHost { get; init; }

    public int SmtpPort { get; init; } = 587;

    public string? SmtpUser { get; init; }

    public string? SmtpPassword { get; init; }

    /// <summary>The From header, for example <c>MoodyBlues &lt;no-reply@example.com&gt;</c>. Defaults to no-reply at <see cref="PublicHost"/>.</summary>
    public string? SmtpFrom { get; init; }

    /// <summary>"starttls" (port 587), "ssl" (implicit TLS, port 465) or "none".</summary>
    public string SmtpSecurity { get; init; } = "starttls";

    public bool SmtpEnabled => !string.IsNullOrEmpty(SmtpHost);

    /// <summary>Marks the dashboard cookies Secure (HTTPS only). On whenever <see cref="PublicScheme"/> is https.</summary>
    public bool CookieSecure => IsHttps;

    public static ServerConfig FromEnvironment()
    {
        // An empty value counts as unset: docker-compose passes unset optional variables through as "".
        string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

        return new ServerConfig
        {
            Host = Env("MOODYBLUES_HOST") ?? "localhost",
            Port = TryParseInt(Env("MOODYBLUES_PORT"), 8765),
            PublicHost = Env("MOODYBLUES_PUBLIC_HOST") ?? Env("MOODYBLUES_HOST") ?? "localhost",
            PublicScheme = Env("MOODYBLUES_PUBLIC_SCHEME") ?? "http",
            PublicPort = TryParseNullableInt(Env("MOODYBLUES_PUBLIC_PORT")),
            DbConnectionString = Env("MOODYBLUES_DB_CONNECTION")
                ?? "Host=localhost;Port=5432;Database=moodyblues;Username=moodyblues;Password=moodyblues",
            ScenesDir = Env("MOODYBLUES_SCENES_DIR") ?? "data/scenes",
            SessionsDir = Env("MOODYBLUES_SESSIONS_DIR") ?? "data/sessions",
            StreamInactivityTimeout = TimeSpan.FromSeconds(TryParseInt(Env("MOODYBLUES_STREAM_INACTIVITY_TIMEOUT_SECONDS"), 30)),
            StreamHeartbeatInterval = TimeSpan.FromSeconds(Math.Max(1, TryParseInt(Env("MOODYBLUES_STREAM_HEARTBEAT_SECONDS"), 10))),
            ReconnectGracePeriod = TimeSpan.FromSeconds(TryParseInt(Env("MOODYBLUES_RECONNECT_GRACE_SECONDS"), 60)),
            CompileTimeout = TimeSpan.FromMinutes(Math.Max(1, TryParseInt(Env("MOODYBLUES_COMPILE_TIMEOUT_MINUTES"), 10))),
            OptimizerMemoryLimitMb = Math.Max(256, TryParseInt(Env("MOODYBLUES_OPTIMIZER_MEMORY_MB"), 2048)),
            OptimizerScript = Env("MOODYBLUES_OPTIMIZER_SCRIPT") ?? "/opt/optimize-scene/optimize-scene.mjs",
            JwtSecret = Env("MOODYBLUES_JWT_SECRET") ?? InsecureDefaultJwtSecret,
            KeyEncryptionSecret = Env("MOODYBLUES_KEY_ENCRYPTION_SECRET") ?? InsecureDefaultKeyEncryptionSecret,
            CorsOrigins = ParseCorsOrigins(Env("MOODYBLUES_CORS_ORIGIN")),
            AccessTokenLifetime = TimeSpan.FromMinutes(Math.Clamp(TryParseInt(Env("MOODYBLUES_ACCESS_TOKEN_MINUTES"), 15), 1, 24 * 60)),
            RefreshTokenLifetime = TimeSpan.FromDays(Math.Clamp(TryParseInt(Env("MOODYBLUES_REFRESH_TOKEN_DAYS"), 14), 1, 365)),
            TrustForwardedHeaders = Env("MOODYBLUES_TRUST_FORWARDED_HEADERS") is "1" or "true" or "True",
            TrustedProxies = TrustedProxyList.Parse(Env("MOODYBLUES_TRUSTED_PROXIES")),
            TrustCloudflare = Env("MOODYBLUES_TRUST_CLOUDFLARE") is "1" or "true" or "True",
            AdminEmail = Env("MOODYBLUES_ADMIN_EMAIL")?.Trim().ToLowerInvariant(),
            AdminPassword = Env("MOODYBLUES_ADMIN_PASSWORD"),
            BackupStatusFile = Env("MOODYBLUES_BACKUP_STATUS_FILE"),
            SmtpHost = Env("MOODYBLUES_SMTP_HOST"),
            SmtpPort = TryParseInt(Env("MOODYBLUES_SMTP_PORT"), 587),
            SmtpUser = Env("MOODYBLUES_SMTP_USER"),
            SmtpPassword = Env("MOODYBLUES_SMTP_PASSWORD"),
            SmtpFrom = Env("MOODYBLUES_SMTP_FROM"),
            SmtpSecurity = (Env("MOODYBLUES_SMTP_SECURITY") ?? "starttls").ToLowerInvariant(),
            CookieSameSite = Env("MOODYBLUES_COOKIE_SAMESITE")
                ?? (string.Equals(Env("MOODYBLUES_PUBLIC_SCHEME"), "https", StringComparison.OrdinalIgnoreCase) ? "None" : "Lax"),
        };
    }

    /// <summary>Public host plus port, omitting the port when it is the scheme's default.</summary>
    public string PublicHostAndPort()
    {
        int port = PublicPort ?? Port;
        bool isDefaultPort = IsHttps ? port == 443 : port == 80;
        return isDefaultPort ? PublicHost : $"{PublicHost}:{port}";
    }

    public bool IsHttps => string.Equals(PublicScheme, "https", StringComparison.OrdinalIgnoreCase);

    private static string[] ParseCorsOrigins(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? ["http://localhost:5173"]
            : value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static int TryParseInt(string? value, int fallback) =>
        int.TryParse(value, out int parsed) ? parsed : fallback;

    private static int? TryParseNullableInt(string? value) =>
        int.TryParse(value, out int parsed) ? parsed : null;
}
