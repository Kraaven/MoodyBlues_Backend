using System.IO.Compression;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Scenes.Processing;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Tests;

/// <summary>The scene file endpoint (stored upload / stored optimized copy, served as is or decoded), the processing step that writes the one compressed optimized copy, and deletion and accounting.</summary>
public class SceneServingTests : IDisposable
{
    private static readonly string Hash = new('a', 64);
    private static readonly Guid Project = Guid.NewGuid();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mb-serve-tests-" + Guid.NewGuid().ToString("N"));
    private readonly StoragePaths _paths;
    private readonly byte[] _optimized = IngestEndpointsTests.FakeGlb(4096);

    public SceneServingTests()
    {
        _paths = new StoragePaths(new ServerConfig { ScenesDir = Path.Combine(_root, "scenes"), SessionsDir = Path.Combine(_root, "sessions") });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string RevisionDir => _paths.SceneFull(StoragePaths.SceneRevisionDir(Project, "scene1", Hash));

    private static readonly byte[] Original = IngestEndpointsTests.FakeGlb(100);

    private async Task<MoodyBluesDbContext> SeedAsync(SceneProcessingStatus status = SceneProcessingStatus.Ready, bool optimizedFile = true)
    {
        var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedRevisionAsync(db, Project, "scene1", Hash);
        SceneRevision r = (await db.SceneRevisions.FindAsync(Project, "scene1", Hash))!;
        await IngestEndpointsTests.WriteStoredRawAsync(_paths.SceneFull(r.RawGlbPath), Original);
        r.RawSizeBytes = new FileInfo(_paths.SceneFull(r.RawGlbPath)).Length;
        r.RawDecodedSizeBytes = Original.Length;

        r.Status = status;
        if (optimizedFile)
        {
            r.OptimizedGlbPath = Path.Combine(StoragePaths.SceneRevisionDir(Project, "scene1", Hash), StoragePaths.OptimizedGlbCompressedFile);
            await using (var file = File.Create(_paths.SceneFull(r.OptimizedGlbPath)))
            await using (var brotli = new BrotliStream(file, CompressionLevel.SmallestSize))
            {
                await brotli.WriteAsync(_optimized);
            }

            r.OptimizedSizeBytes = new FileInfo(_paths.SceneFull(r.OptimizedGlbPath)).Length;
            r.OptimizedDecodedSizeBytes = _optimized.Length;
        }

        await db.SaveChangesAsync();
        return db;
    }

    private async Task<(IResult Result, HttpContext Http)> ServeAsync(MoodyBluesDbContext db, string? acceptEncoding)
    {
        var http = new DefaultHttpContext();
        if (acceptEncoding is not null)
        {
            http.Request.Headers.AcceptEncoding = acceptEncoding;
        }

        return (await SceneEndpoints.ServeRevisionAsync(Project, "scene1", Hash, db, _paths, http), http);
    }

    private static async Task<byte[]> BodyAsync(IResult result)
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Response.Body = new MemoryStream();
        await result.ExecuteAsync(http);
        return ((MemoryStream)http.Response.Body).ToArray();
    }

    [Theory]
    [InlineData("br")]
    [InlineData("gzip, br;q=0.8, deflate")]
    [InlineData("BR")]
    public async Task Optimized_WithBrotliAccepted_ServesTheStoredFileAsIs(string acceptEncoding)
    {
        using var db = await SeedAsync();

        var (result, http) = await ServeAsync(db, acceptEncoding);

        var file = Assert.IsType<PhysicalFileHttpResult>(result);
        Assert.EndsWith(StoragePaths.OptimizedGlbCompressedFile, file.FileName);
        Assert.Equal("model/gltf-binary", file.ContentType);
        Assert.False(file.EnableRangeProcessing);
        Assert.Equal("br", http.Response.Headers.ContentEncoding.ToString());
        Assert.Equal("Accept-Encoding", http.Response.Headers.Vary.ToString());
        Assert.Equal(_optimized.Length.ToString(), http.Response.Headers[SceneEndpoints.DecodedLengthHeader].ToString());
        Assert.StartsWith("private, max-age=31536000", http.Response.Headers.CacheControl.ToString());

        await using var brotli = new BrotliStream(File.OpenRead(file.FileName), CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        await brotli.CopyToAsync(decoded);
        Assert.Equal(_optimized, decoded.ToArray());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("gzip, deflate")]
    [InlineData("br;q=0")]
    public async Task Optimized_WithoutBrotliAccepted_IsDecodedOnTheFly(string? acceptEncoding)
    {
        using var db = await SeedAsync();

        var (result, http) = await ServeAsync(db, acceptEncoding);

        Assert.IsType<FileStreamHttpResult>(result);
        Assert.True(string.IsNullOrEmpty(http.Response.Headers.ContentEncoding.ToString()));
        Assert.Equal("Accept-Encoding", http.Response.Headers.Vary.ToString());
        Assert.Equal(_optimized.Length.ToString(), http.Response.Headers[SceneEndpoints.DecodedLengthHeader].ToString());
        Assert.Equal(_optimized, await BodyAsync(result));
    }

    [Fact]
    public async Task Optimized_IsStoredOnce_AsOneCompressedFile()
    {
        using var db = await SeedAsync();

        string[] files = Directory.GetFiles(RevisionDir).Select(Path.GetFileName).Order().ToArray()!;

        Assert.Equal(2, files.Length);
        Assert.Contains(StoragePaths.OptimizedGlbCompressedFile, files);
        Assert.Contains(files, f => f!.StartsWith("raw-") || f == "raw.glb.gz");
    }

    [Fact]
    public async Task UploadedGlb_IsServedWhenNotOptimized_GzipAsIsOrDecoded()
    {
        using var db = await SeedAsync(status: SceneProcessingStatus.Failed, optimizedFile: false);

        var (gzipResult, gzipHttp) = await ServeAsync(db, "gzip");
        Assert.IsType<PhysicalFileHttpResult>(gzipResult);
        Assert.Equal("gzip", gzipHttp.Response.Headers.ContentEncoding.ToString());
        Assert.Equal("100", gzipHttp.Response.Headers[SceneEndpoints.DecodedLengthHeader].ToString());
        Assert.True(string.IsNullOrEmpty(gzipHttp.Response.Headers.CacheControl.ToString()));

        var (plainResult, plainHttp) = await ServeAsync(db, null);
        Assert.True(string.IsNullOrEmpty(plainHttp.Response.Headers.ContentEncoding.ToString()));
        Assert.Equal(Original, await BodyAsync(plainResult));
    }

    private sealed class FakeOptimizer(byte[] output) : IGltfOptimizer
    {
        public string? SawInput { get; private set; }

        public async Task<bool> OptimizeAsync(string inputPath, string outputPath, CancellationToken cancellationToken)
        {
            SawInput = Convert.ToHexString(await File.ReadAllBytesAsync(inputPath, cancellationToken));
            await File.WriteAllBytesAsync(outputPath, output, cancellationToken);
            return true;
        }
    }

    [Fact]
    public async Task Processing_UnpacksTheUpload_AndKeepsOnlyOneCompressedOptimizedCopy()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedRevisionAsync(db, Project, "scene1", Hash);
        SceneRevision r = (await db.SceneRevisions.FindAsync(Project, "scene1", Hash))!;
        r.RegistryReady = true;
        await IngestEndpointsTests.WriteStoredRawAsync(_paths.SceneFull(r.RawGlbPath), Original);
        r.RawSizeBytes = new FileInfo(_paths.SceneFull(r.RawGlbPath)).Length;
        r.RawDecodedSizeBytes = Original.Length;
        await db.SaveChangesAsync();

        var optimizer = new FakeOptimizer(_optimized);
        var worker = new SceneProcessingWorker(null!, _paths, new SceneWorkSignal(), new CompileWorkSignal());
        await worker.ProcessAsync(r, db, optimizer, CancellationToken.None);

        Assert.Equal(SceneProcessingStatus.Ready, r.Status);
        Assert.Equal(Convert.ToHexString(Original), optimizer.SawInput); // the optimizer got the decoded upload
        string brotliPath = Path.Combine(RevisionDir, StoragePaths.OptimizedGlbCompressedFile);
        Assert.Equal(brotliPath, _paths.SceneFull(r.OptimizedGlbPath!));
        Assert.Equal(new FileInfo(brotliPath).Length, r.OptimizedSizeBytes);
        Assert.Equal(_optimized.Length, r.OptimizedDecodedSizeBytes);
        await using var brotli = new BrotliStream(File.OpenRead(brotliPath), CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        await brotli.CopyToAsync(decoded);
        Assert.Equal(_optimized, decoded.ToArray());

        // Only the two compressed files remain: no plain temporaries, no second copy.
        Assert.Equal(2, Directory.GetFiles(RevisionDir).Length);
        Assert.Equal(r.RawSizeBytes + r.OptimizedSizeBytes, await StorageUsedAsync(db));
    }

    private static async Task<long> StorageUsedAsync(MoodyBluesDbContext db) => await StorageQuota.UsedBytesAsync(db, Project);

    [Fact]
    public async Task DeletingTheVersion_RemovesBothFiles_AndCountsTheirStoredBytes()
    {
        using var db = await SeedAsync();
        SceneRevision r = (await db.SceneRevisions.FindAsync(Project, "scene1", Hash))!;
        long stored = r.RawSizeBytes + r.OptimizedSizeBytes!.Value;
        Assert.Equal(stored, await StorageUsedAsync(db));

        DeletionResult result = await SceneDeletion.DeleteAsync(db, _paths, new ActiveConnections(), Project, "scene1", [r], deleteScene: true);

        Assert.Equal(stored, result.Bytes);
        Assert.False(Directory.Exists(RevisionDir));
    }

    [Fact]
    public void OptimizerArguments_RunUnderTheNodePermissionModel_WithOnlyTheNeededPaths()
    {
        IReadOnlyList<string> args = NodeGltfOptimizer.BuildArguments("/opt/o/s.mjs", "/data/in.glb", "/data/.work", "/data/.work/optimized.glb");

        Assert.Equal(
            [
                "--permission",
                "--allow-fs-read=/opt/o",
                "--allow-fs-read=/data/in.glb",
                "--allow-fs-read=/data/.work",
                "--allow-fs-write=/data/.work",
                "--allow-child-process",
                "--allow-addons",
                "/opt/o/s.mjs",
                "/data/in.glb",
                "/data/.work/optimized.glb",
            ],
            args);
        Assert.DoesNotContain(args, a => a.StartsWith("--allow-fs-write=", StringComparison.Ordinal) && a != "--allow-fs-write=/data/.work");
    }

    [Fact]
    public void OptimizerEnvironment_HoldsOnlyPathHomeTmpdirAndNodeOptions()
    {
        IReadOnlyDictionary<string, string> env = NodeGltfOptimizer.BuildEnvironment("/usr/bin", "/data/.work", 1024);

        Assert.Equal(["HOME", "NODE_OPTIONS", "PATH", "TMPDIR"], env.Keys.Order().ToArray());
        Assert.Equal("/usr/bin", env["PATH"]);
        Assert.Equal("/data/.work", env["HOME"]);
        Assert.Equal("/data/.work", env["TMPDIR"]);
        Assert.Equal("--max-old-space-size=1024", env["NODE_OPTIONS"]);
        Assert.Equal("/usr/local/bin:/usr/bin:/bin", NodeGltfOptimizer.BuildEnvironment(null, "/w", 256)["PATH"]);
    }
}
