namespace MoodyBlues.Backend.Data;

/// <summary>
/// The service's totals on one day, written by <see cref="Admin.UsageSnapshotService"/> for the admin dashboard's growth charts.
/// The day's row is refreshed during the day, so the last value written is the end-of-day figure.
/// </summary>
public sealed class UsageSnapshot
{
    public required DateOnly Day { get; set; }

    public long SceneBytes { get; set; }

    public long RawLogBytes { get; set; }

    public long ReplayBytes { get; set; }

    public int Accounts { get; set; }

    public int Projects { get; set; }

    public int Scenes { get; set; }

    public int SceneRevisions { get; set; }

    public int Sessions { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}
