namespace MoodyBlues.Backend.Common;

/// <summary>
/// Npgsql refuses to write a <see cref="DateTime"/> with Kind=Unspecified (or Local) to a timestamptz column, and the in-memory test
/// provider does not, so every DateTime that reaches a query must go through here first.
/// </summary>
public static class UtcTime
{
    /// <summary>An Unspecified value is taken as already UTC (a query string such as <c>2026-01-01</c> carries no zone); Local converts.</summary>
    public static DateTime Normalize(DateTime value) =>
        value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    /// <summary>Midnight UTC at the start of <paramref name="day"/>.</summary>
    public static DateTime StartOfDay(DateOnly day) => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
}
