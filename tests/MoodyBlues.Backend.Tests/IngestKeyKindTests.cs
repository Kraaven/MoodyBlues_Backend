using Microsoft.AspNetCore.Http;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Tests;

/// <summary>Which endpoint accepts which of the two project keys (record <c>mbr_</c>, upload <c>mbu_</c>).</summary>
public class IngestKeyKindTests : IDisposable
{
    private static readonly string Hash = new('a', 64);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mb-keykind-tests-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _p = Guid.NewGuid();
    private readonly ServerConfig _config;
    private readonly StoragePaths _paths;

    public IngestKeyKindTests()
    {
        _config = new ServerConfig { ScenesDir = Path.Combine(_root, "scenes"), SessionsDir = Path.Combine(_root, "sessions") };
        _paths = new StoragePaths(_config);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static HttpRequest WithKey(string? key)
    {
        var context = new DefaultHttpContext();
        if (key is not null)
        {
            context.Request.Headers[IngestAccess.HeaderName] = key;
        }

        return context.Request;
    }

    [Fact]
    public async Task Handshake_NeedsTheRecordKey()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        var body = new HandshakeRequest("scene1", Hash, "run-1");

        var ok = await HttpResultTestHelpers.ExecuteAsync(await HandshakeEndpoints.HandleAsync(body, IngestEndpointsTests.KeyedRequest(_p, ProjectKeyKind.Record), db, _config, TestCaches.Fresh()));
        var wrongKind = await HttpResultTestHelpers.ExecuteAsync(await HandshakeEndpoints.HandleAsync(body, IngestEndpointsTests.KeyedRequest(_p, ProjectKeyKind.Upload), db, _config, TestCaches.Fresh()));

        Assert.Equal(200, ok.StatusCode);
        Assert.Equal(403, wrongKind.StatusCode);
        Assert.Contains("record key", wrongKind.Body);
        Assert.Single(db.Sessions);
    }

    [Fact]
    public async Task SceneCheck_NeedsTheUploadKey()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        var body = new SceneCheckRequest("scene1", Hash);

        var ok = await HttpResultTestHelpers.ExecuteAsync(await SceneCheckEndpoints.HandleAsync(body, IngestEndpointsTests.KeyedRequest(_p, ProjectKeyKind.Upload), db, _config));
        var wrongKind = await HttpResultTestHelpers.ExecuteAsync(await SceneCheckEndpoints.HandleAsync(body, IngestEndpointsTests.KeyedRequest(_p, ProjectKeyKind.Record), db, _config));

        Assert.Equal(200, ok.StatusCode);
        Assert.Equal(403, wrongKind.StatusCode);
        Assert.Contains("upload key", wrongKind.Body);
    }

    [Fact]
    public async Task SceneUpload_WithTheRecordKey_IsForbidden_AndStoresNothing()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?sceneHash={Hash}");
        context.Request.Headers[IngestAccess.HeaderName] = IngestEndpointsTests.KeyFor(_p, ProjectKeyKind.Record);
        context.Request.Body = new MemoryStream(IngestEndpointsTests.FakeGlb(200));

        var (status, body) = await HttpResultTestHelpers.ExecuteAsync(
            await SceneUploadEndpoints.HandleAsync("scene1", context.Request, db, _config, _paths, new SceneWorkSignal(), TestCaches.Fresh()));

        Assert.Equal(403, status);
        Assert.Contains("upload key", body);
        Assert.Empty(db.SceneRevisions);
        Assert.False(Directory.Exists(_config.ScenesDir));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("mbk_legacy-key")]
    [InlineData("mbr_not-a-real-key")]
    [InlineData("mbu_not-a-real-key")]
    public async Task UnknownOrMissingKeys_Get401_OnEveryEndpoint(string? key)
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);

        var handshake = await HttpResultTestHelpers.ExecuteAsync(await HandshakeEndpoints.HandleAsync(new HandshakeRequest("scene1", Hash, "run"), WithKey(key), db, _config, TestCaches.Fresh()));
        var check = await HttpResultTestHelpers.ExecuteAsync(await SceneCheckEndpoints.HandleAsync(new SceneCheckRequest("scene1", Hash), WithKey(key), db, _config));
        var connection = await HttpResultTestHelpers.ExecuteAsync(await SceneCheckEndpoints.ConnectionAsync(WithKey(key), db));

        Assert.Equal(401, handshake.StatusCode);
        Assert.Equal(401, check.StatusCode);
        Assert.Equal(401, connection.StatusCode);
    }

    [Fact]
    public async Task AKeyOfOneKindNeverMatchesTheOtherColumn()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        // The upload key's hash, presented with a record prefix, must not resolve.
        string forged = IngestAccess.RecordKeyPrefix + IngestEndpointsTests.KeyFor(_p, ProjectKeyKind.Upload)[IngestAccess.UploadKeyPrefix.Length..];

        var (status, _) = await HttpResultTestHelpers.ExecuteAsync(await SceneCheckEndpoints.ConnectionAsync(WithKey(forged), db));

        Assert.Equal(401, status);
    }

    [Theory]
    [InlineData(ProjectKeyKind.Record, "record")]
    [InlineData(ProjectKeyKind.Upload, "upload")]
    public async Task Connection_AcceptsEitherKey_AndSaysWhichKindItWas(ProjectKeyKind kind, string expected)
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);

        var response = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ConnectionResponse>(
            await SceneCheckEndpoints.ConnectionAsync(IngestEndpointsTests.KeyedRequest(_p, kind), db));

        Assert.Equal("project", response!.ProjectName);
        Assert.Equal(expected, response.KeyKind);
    }

    [Fact]
    public async Task Handshake_ResponseCarriesNoUploadUrl()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);

        var (_, body) = await HttpResultTestHelpers.ExecuteAsync(
            await HandshakeEndpoints.HandleAsync(new HandshakeRequest("scene1", Hash, "run"), IngestEndpointsTests.KeyedRequest(_p), db, _config, TestCaches.Fresh()));

        Assert.Contains("\"sceneMissing\":true", body);
        Assert.DoesNotContain("sceneUpload", body);
    }
}
