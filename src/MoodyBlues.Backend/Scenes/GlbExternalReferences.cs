using System.Text.Json;

namespace MoodyBlues.Backend.Scenes;

/// <summary>
/// Rejects GLBs that point outside themselves. A glTF buffer or image may carry a <c>uri</c>; a loader
/// that resolves it reads that file from disk (an absolute path such as <c>/proc/self/environ</c> works)
/// and embeds it in its output. An exported scene is self-contained, so every <c>buffers[].uri</c> and
/// <c>images[].uri</c> must be a <c>data:</c> URI. Only the bounded JSON chunk is read
/// (<see cref="GlbSceneName.TryReadJsonChunk"/>).
/// </summary>
public static class GlbExternalReferences
{
    /// <summary>The reason the file is unacceptable, or null when it is self-contained.</summary>
    public static string? FindProblem(Stream stream)
    {
        byte[]? json;
        try
        {
            json = GlbSceneName.TryReadJsonChunk(stream);
        }
        catch (IOException)
        {
            json = null;
        }

        if (json is null)
        {
            return "The file is not a readable GLB.";
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "The file is not a readable GLB.";
            }

            foreach (string collection in new[] { "buffers", "images" })
            {
                if (!document.RootElement.TryGetProperty(collection, out JsonElement items))
                {
                    continue;
                }

                if (items.ValueKind != JsonValueKind.Array)
                {
                    return "The file is not a readable GLB.";
                }

                foreach (JsonElement item in items.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("uri", out JsonElement uri) &&
                        !(uri.ValueKind == JsonValueKind.String && uri.GetString()!.StartsWith("data:", StringComparison.Ordinal)))
                    {
                        return $"The GLB references an external file in {collection}[].uri; scenes must be self-contained.";
                    }
                }
            }
        }
        catch (JsonException)
        {
            return "The file is not a readable GLB.";
        }

        return null;
    }

    public static string? FindProblem(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return FindProblem(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "The file is not a readable GLB.";
        }
    }
}
