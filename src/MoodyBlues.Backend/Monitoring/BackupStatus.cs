using System.Globalization;
using MoodyBlues.Backend.Config;

namespace MoodyBlues.Backend.Monitoring;

/// <summary>
/// When the last backup finished, as written by <c>deploy.sh backup</c> into the file named by
/// <see cref="ServerConfig.BackupStatusFile"/> (one ISO-8601 UTC timestamp). The backend never runs backups; it only notices
/// when they stop: <see cref="IsStale"/> is true once the last one is older than <see cref="StaleAfter"/>.
/// </summary>
public static class BackupStatus
{
    /// <summary>A nightly backup that is more than a day and two hours late has failed or stopped running.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(26);

    private static readonly DateTime ProcessStartedUtc = DateTime.UtcNow;

    /// <summary>The recorded time, or null when no file is configured, it does not exist yet, or it cannot be read.</summary>
    public static DateTime? LastBackupUtc(ServerConfig config)
    {
        if (string.IsNullOrEmpty(config.BackupStatusFile))
        {
            return null;
        }

        try
        {
            string text = File.ReadAllText(config.BackupStatusFile).Trim();
            return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime parsed)
                ? parsed
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when backups are monitored and the last one is too old. With no recorded backup at all the answer is true only once
    /// the server has itself been up for longer than <see cref="StaleAfter"/>, so a fresh install is not alarmed before its first night.
    /// </summary>
    public static bool IsStale(ServerConfig config, DateTime? last, DateTime nowUtc, DateTime? processStartedUtc = null)
    {
        if (string.IsNullOrEmpty(config.BackupStatusFile))
        {
            return false;
        }

        return last is { } time
            ? nowUtc - time > StaleAfter
            : nowUtc - (processStartedUtc ?? ProcessStartedUtc) > StaleAfter;
    }
}
