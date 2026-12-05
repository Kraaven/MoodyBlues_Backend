using Microsoft.AspNetCore.Http;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Tests;

/// <summary>GLBs that point at files outside themselves are refused (arbitrary file read through a buffer or image URI).</summary>
public class GlbExternalReferencesTests : IDisposable
{
    private static readonly string Hash = new('a', 64);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mb-glbext-tests-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _p = Guid.NewGuid();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string? Problem(string json) => GlbExternalReferences.FindProblem(new MemoryStream(TestGlb.FromJson(json)));

    [Fact]
    public void SelfContainedGlbs_AreFine()
    {
        Assert.Null(Problem("""{"asset":{"version":"2.0"}}"""));
        Assert.Null(Problem("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":3}],"images":[{"bufferView":0}]}"""));
        Assert.Null(Problem("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":3,"uri":"data:application/octet-stream;base64,AAAA"}],"images":[{"uri":"data:image/png;base64,AAAA"}]}"""));
    }

    [Theory]
    [InlineData("buffers", "/proc/self/environ")]
    [InlineData("buffers", "../../etc/passwd")]
    [InlineData("buffers", "file:///etc/passwd")]
    [InlineData("buffers", "https://example.com/x.bin")]
    [InlineData("buffers", "texture.bin")]
    [InlineData("images", "/etc/shadow")]
    [InlineData("images", "tex.png")]
    [InlineData("images", "DATA:image/png;base64,AAAA")]
    [InlineData("images", "")]
    public void ExternalUris_AreRefused(string collection, string uri) =>
        Assert.Contains("self-contained", Problem($$"""{"asset":{"version":"2.0"},"{{collection}}":[{"byteLength":3,"uri":"{{uri}}"}]}"""));

    [Fact]
    public void ANonStringUri_IsRefused() =>
        Assert.NotNull(Problem("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":3,"uri":5}]}"""));

    [Fact]
    public void OneBadEntryAmongGoodOnes_IsEnough() =>
        Assert.NotNull(Problem("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":3,"uri":"data:;base64,AAAA"},{"byteLength":3,"uri":"/etc/hostname"}]}"""));

    [Fact]
    public void UnreadableFiles_AreRefused()
    {
        Assert.NotNull(GlbExternalReferences.FindProblem(new MemoryStream([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20])));
        Assert.NotNull(GlbExternalReferences.FindProblem(new MemoryStream("glTF"u8.ToArray())));
        Assert.NotNull(Problem("not json at all"));
        Assert.NotNull(Problem("[1,2]"));
        Assert.NotNull(Problem("""{"buffers":"x"}"""));
        Assert.NotNull(GlbExternalReferences.FindProblem(Path.Combine(_root, "missing.glb")));
    }

    [Fact]
    public async Task Upload_WithAnExternalUri_Is400_AndTheFileIsDeleted()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        var config = new ServerConfig { ScenesDir = Path.Combine(_root, "scenes"), SessionsDir = Path.Combine(_root, "sessions") };
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?sceneHash={Hash}");
        context.Request.Headers[IngestAccess.HeaderName] = IngestEndpointsTests.KeyFor(_p, ProjectKeyKind.Upload);
        context.Request.Body = new MemoryStream(TestGlb.FromJson("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":9,"uri":"/proc/self/environ"}]}"""));

        var (status, body) = await HttpResultTestHelpers.ExecuteAsync(
            await SceneUploadEndpoints.HandleAsync("scene1", context.Request, db, config, new StoragePaths(config), new SceneWorkSignal(), TestCaches.Fresh()));

        Assert.Equal(400, status);
        Assert.Contains("self-contained", body);
        Assert.Empty(db.SceneRevisions);
        string dir = Path.Combine(config.ScenesDir, _p.ToString("N"), "scene1", Hash);
        Assert.False(Directory.Exists(dir) && Directory.EnumerateFiles(dir).Any());
    }

    [Fact]
    public async Task Upload_OfAGlbWithoutAReadableJsonChunk_Is400()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        var config = new ServerConfig { ScenesDir = Path.Combine(_root, "scenes"), SessionsDir = Path.Combine(_root, "sessions") };
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?sceneHash={Hash}");
        context.Request.Headers[IngestAccess.HeaderName] = IngestEndpointsTests.KeyFor(_p, ProjectKeyKind.Upload);
        context.Request.Body = new MemoryStream([.. "glTF"u8, 2, 0, 0, 0, 12, 0, 0, 0]);

        var (status, _) = await HttpResultTestHelpers.ExecuteAsync(
            await SceneUploadEndpoints.HandleAsync("scene1", context.Request, db, config, new StoragePaths(config), new SceneWorkSignal(), TestCaches.Fresh()));

        Assert.Equal(400, status);
        Assert.Empty(db.SceneRevisions);
    }
}
