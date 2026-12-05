using MoodyBlues.Backend.Config;

namespace MoodyBlues.Backend.Storage;

/// <summary>
/// The server-wide free-disk guard. When the volume holding the scene or session files has less than
/// the configured reserve (<see cref="Common.EffectiveLimits.MinFreeDiskBytes"/>, an admin setting) free, scene uploads and handshakes are refused (507) and
/// live streams are closed, so a flood of recordings cannot fill the disk the database and the OS share.
/// </summary>
public static class DiskSpace
{
    public const string LowDiskMessage = "The server is low on disk space and is not accepting new data right now. Try again later.";

    /// <summary>True when guarding is on and either data volume is below the minimum. A path that cannot be measured counts as fine.</summary>
    public static bool IsLow(ServerConfig config, long minFreeBytes)
    {
        if (minFreeBytes <= 0)
        {
            return false;
        }

        return FreeBytes(config.ScenesDir) < minFreeBytes || FreeBytes(config.SessionsDir) < minFreeBytes;
    }

    /// <summary>Free bytes on the volume holding <paramref name="directory"/>; <see cref="long.MaxValue"/> when it cannot be measured.</summary>
    public static long FreeBytes(string directory) => Measure(directory)?.AvailableFreeSpace ?? long.MaxValue;

    /// <summary>The volume holding <paramref name="directory"/> (or its nearest existing parent), or null when it cannot be measured.</summary>
    public static DriveInfo? Measure(string directory)
    {
        try
        {
            // The directory may not exist yet (first run); measure the nearest existing parent instead.
            string? path = Path.GetFullPath(directory);
            while (path is not null && !Directory.Exists(path))
            {
                path = Path.GetDirectoryName(path);
            }

            return path is null ? null : new DriveInfo(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
