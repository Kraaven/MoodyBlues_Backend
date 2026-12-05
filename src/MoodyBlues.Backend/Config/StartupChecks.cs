using MoodyBlues.Backend.Logging;

namespace MoodyBlues.Backend.Config;

/// <summary>
/// Refuses to start a deployment that is misconfigured in a way that is unsafe. "Deployment" means
/// <see cref="ServerConfig.PublicScheme"/> is https; plain-http local development only gets warnings.
/// </summary>
public static class StartupChecks
{
    /// <summary>Throws <see cref="InvalidOperationException"/> for an unsafe configuration; logs warnings for development shortcuts.</summary>
    public static void Validate(ServerConfig config)
    {
        if (config.JwtSecret == ServerConfig.InsecureDefaultJwtSecret)
        {
            if (config.IsHttps)
            {
                throw new InvalidOperationException(
                    "MOODYBLUES_JWT_SECRET must be set when MOODYBLUES_PUBLIC_SCHEME is https: the built-in development secret is public, and it signs sessions and encrypts stored keys.");
            }

            ConsoleLog.Warn("MOODYBLUES_JWT_SECRET is not set; using the insecure development default. Set it before deploying.");
        }
        else if (System.Text.Encoding.UTF8.GetByteCount(config.JwtSecret) < 32)
        {
            throw new InvalidOperationException("MOODYBLUES_JWT_SECRET must be at least 32 bytes long.");
        }

        if (config.KeyEncryptionSecret == ServerConfig.InsecureDefaultKeyEncryptionSecret)
        {
            if (config.IsHttps)
            {
                throw new InvalidOperationException(
                    "MOODYBLUES_KEY_ENCRYPTION_SECRET must be set when MOODYBLUES_PUBLIC_SCHEME is https: the built-in development secret is public, and it encrypts the stored project keys.");
            }

            ConsoleLog.Warn("MOODYBLUES_KEY_ENCRYPTION_SECRET is not set; using the insecure development default. Set it before deploying.");
        }
        else if (System.Text.Encoding.UTF8.GetByteCount(config.KeyEncryptionSecret) < 32)
        {
            throw new InvalidOperationException("MOODYBLUES_KEY_ENCRYPTION_SECRET must be at least 32 bytes long.");
        }

        if (config.TrustForwardedHeaders && config.TrustedProxies.Length == 0)
        {
            throw new InvalidOperationException(
                "MOODYBLUES_TRUSTED_PROXIES must be set when MOODYBLUES_TRUST_FORWARDED_HEADERS is on: list the reverse proxy's container name, IP address or CIDR range. Without it any container on the proxy network could spoof client addresses.");
        }

        if (config.CorsOrigins.Contains("*"))
        {
            throw new InvalidOperationException("MOODYBLUES_CORS_ORIGIN cannot be '*': the dashboard sends credentials. List the dashboard's origins.");
        }

        if (config.AdminEmail is not null && !Auth.AuthEndpoints.TryNormalizeEmail(config.AdminEmail, out _))
        {
            throw new InvalidOperationException("MOODYBLUES_ADMIN_EMAIL is not a valid email address.");
        }

        // Whether the account already exists is only known once the database is open; AdminBootstrap then
        // refuses to start without a password if it has to create the account.
        if (config.AdminPassword is not null && !Auth.AuthEndpoints.IsValidPassword(config.AdminPassword))
        {
            throw new InvalidOperationException($"MOODYBLUES_ADMIN_PASSWORD is not a valid password. {Auth.AuthEndpoints.PasswordLengthMessage}");
        }

        if (!config.SmtpEnabled)
        {
            if (config.IsHttps)
            {
                throw new InvalidOperationException(
                    "MOODYBLUES_SMTP_HOST must be set when MOODYBLUES_PUBLIC_SCHEME is https: without it verification and password-reset codes are only written to the server log.");
            }

            ConsoleLog.Warn("MOODYBLUES_SMTP_HOST is not set; verification and password-reset emails are written to this log instead of being sent. Set it before deploying.");
        }
    }
}
