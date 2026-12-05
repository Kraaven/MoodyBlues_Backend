using System.Text;

namespace MoodyBlues.Backend.Sessions;

/// <summary>
/// The optional metadata a game sends at handshake (build version, platform, Unity version, label, tags). All of it comes from a key
/// that ships in builds, so it is checked and cleaned before it is stored: control characters are dropped, text is trimmed, and
/// anything over the limits is refused with a 400 rather than silently cut.
/// </summary>
public static class SessionMetadata
{
    public const int MaxTextLength = 100;

    public const int MaxTags = 20;

    public const int MaxTagLength = 40;

    public sealed record Cleaned(string? BuildVersion, string? Platform, string? UnityVersion, string? Label, string[] Tags);

    /// <summary>The cleaned values, or an error message for a 400 response.</summary>
    public static (Cleaned? Value, string? Error) Clean(string? buildVersion, string? platform, string? unityVersion, string? label, IReadOnlyList<string>? tags)
    {
        (string? build, string? e1) = CleanText(buildVersion, "buildVersion");
        (string? plat, string? e2) = CleanText(platform, "platform");
        (string? unity, string? e3) = CleanText(unityVersion, "unityVersion");
        (string? lab, string? e4) = CleanText(label, "label");
        if ((e1 ?? e2 ?? e3 ?? e4) is { } error)
        {
            return (null, error);
        }

        var cleanedTags = new List<string>();
        if (tags is not null)
        {
            if (tags.Count > MaxTags)
            {
                return (null, $"tags may hold at most {MaxTags} entries.");
            }

            foreach (string? raw in tags)
            {
                (string? tag, string? tagError) = CleanText(raw, "a tag", MaxTagLength);
                if (tagError is not null)
                {
                    return (null, tagError);
                }

                tag = tag?.ToLowerInvariant();
                if (tag is not null && !cleanedTags.Contains(tag))
                {
                    cleanedTags.Add(tag);
                }
            }
        }

        return (new Cleaned(build, plat, unity, lab, [.. cleanedTags]), null);
    }

    /// <summary>Trims, drops control characters and returns null for blank text; an error when longer than <paramref name="max"/>.</summary>
    private static (string? Value, string? Error) CleanText(string? raw, string name, int max = MaxTextLength)
    {
        if (raw is null)
        {
            return (null, null);
        }

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (!char.IsControl(c))
            {
                sb.Append(c);
            }
        }

        string text = sb.ToString().Trim();
        if (text.Length == 0)
        {
            return (null, null);
        }

        return text.Length > max ? (null, $"{name} may be at most {max} characters.") : (text, null);
    }
}
