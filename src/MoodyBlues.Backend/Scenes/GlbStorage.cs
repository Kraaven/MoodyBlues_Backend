using System.IO.Compression;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Scenes;

/// <summary>
/// How a scene revision's GLBs sit on disk: two compressed files and nothing else. The upload is kept as gzip
/// (<c>raw-*.glb.gz</c>), because re-optimizing needs it and gzip is cheap to write inside the upload request; the optimized GLB is
/// kept as brotli at its smallest size (<see cref="StoragePaths.OptimizedGlbCompressedFile"/>), written once by the background worker,
/// where the extra time costs nothing. On a sample scene brotli was 14% smaller than gzip for the optimized output and 34% smaller for
/// an unoptimized one, so it earns the slower write. Either file is sent as it is to a client that accepts its encoding and decoded
/// on the fly for one that does not, as replays are. The plain GLB exists only as a temporary file while a revision is processed.
/// </summary>
public static class GlbStorage
{
    public const string GzipEncoding = "gzip";
    public const string BrotliEncoding = "br";

    /// <summary>The content coding a stored file uses, from its extension.</summary>
    public static string EncodingOf(string path) =>
        path.EndsWith(".br", StringComparison.OrdinalIgnoreCase) ? BrotliEncoding : GzipEncoding;

    /// <summary>Writes the gzip copy of <paramref name="plainPath"/> atomically and returns its size.</summary>
    public static async Task<long> CompressRawAsync(string plainPath, string gzipPath, CancellationToken cancellationToken = default)
    {
        await StoragePaths.WriteAtomicAsync(gzipPath, async output =>
        {
            await using var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true);
            await using var input = File.OpenRead(plainPath);
            await input.CopyToAsync(gzip, cancellationToken);
        }, cancellationToken);
        return new FileInfo(gzipPath).Length;
    }

    /// <summary>Writes the brotli copy of the optimized GLB atomically and returns its size.</summary>
    public static async Task<long> CompressOptimizedAsync(string plainPath, string brotliPath, CancellationToken cancellationToken = default)
    {
        await StoragePaths.WriteAtomicAsync(brotliPath, async output =>
        {
            await using var brotli = new BrotliStream(output, CompressionLevel.SmallestSize, leaveOpen: true);
            await using var input = File.OpenRead(plainPath);
            await input.CopyToAsync(brotli, cancellationToken);
        }, cancellationToken);
        return new FileInfo(brotliPath).Length;
    }

    /// <summary>Writes the decoded content of a stored file to <paramref name="plainPath"/> (a temporary file for the optimizer).</summary>
    public static async Task DecompressToFileAsync(string storedPath, string plainPath, CancellationToken cancellationToken = default)
    {
        await using Stream input = OpenDecoded(storedPath);
        await using var output = new FileStream(plainPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await input.CopyToAsync(output, cancellationToken);
    }

    /// <summary>A stream of the decoded GLB bytes of a stored file. The caller disposes it.</summary>
    public static Stream OpenDecoded(string storedPath)
    {
        var file = new FileStream(storedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        return EncodingOf(storedPath) == BrotliEncoding
            ? new BrotliStream(file, CompressionMode.Decompress)
            : new GZipStream(file, CompressionMode.Decompress);
    }
}
