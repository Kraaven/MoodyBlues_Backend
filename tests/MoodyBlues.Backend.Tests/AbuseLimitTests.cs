using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Tests;

/// <summary>What a leaked record key cannot do: record into a paused, full or over-quota project, or fill the disk.</summary>
public class AbuseLimitTests : IDisposable
{
    private static readonly string Hash = new('a', 64);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mb-abuse-tests-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _p = Guid.NewGuid();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ServerConfig Config() => new() { ScenesDir = Path.Combine(_root, "scenes"), SessionsDir = Path.Combine(_root, "sessions") };

    /// <summary>Edits the global defaults, the way the admin settings do.</summary>
    private static async Task DefaultsAsync(MoodyBluesDbContext db, Action<AppSettings> tweak)
    {
        AppSettings row = await db.AppSettings.SingleAsync();
        tweak(row);
        await db.SaveChangesAsync();
    }

    /// <summary>Sets the owner's overrides, the way an admin's limits edit does.</summary>
    private async Task OverrideAsync(MoodyBluesDbContext db, Action<UserLimits> tweak)
    {
        Guid owner = (await db.Projects.SingleAsync(p => p.Id == _p)).UserId;
        UserLimits row = await db.UserLimits.SingleOrDefaultAsync(l => l.UserId == owner) ?? db.UserLimits.Add(new UserLimits { UserId = owner }).Entity;
        tweak(row);
        await db.SaveChangesAsync();
    }

    private Task<IResult> HandshakeAsync(MoodyBluesDbContext db, string run) =>
        HandshakeEndpoints.HandleAsync(new HandshakeRequest("scene1", Hash, run), IngestEndpointsTests.KeyedRequest(_p), db, Config(), TestCaches.Fresh());

    private async Task<int> HandshakeStatusAsync(MoodyBluesDbContext db, string run) =>
        (await HttpResultTestHelpers.ExecuteAsync(await HandshakeAsync(db, run))).StatusCode;

    private static Session NewSession(Guid projectId, DateTime createdAt, long rawBytes = 0, SessionStatus status = SessionStatus.Ready) => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = projectId,
        SceneId = "scene1",
        SceneHash = Hash,
        ClientSessionId = Guid.NewGuid().ToString("N"),
        StreamTokenHash = Guid.NewGuid().ToString("N"),
        RawLogPath = "x",
        RawLogSizeBytes = rawBytes,
        CreatedAtUtc = createdAt,
        Status = status,
    };

    [Fact]
    public async Task Handshake_PausedProject_Gets403_AndCreatesNoSession()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        (await db.Projects.SingleAsync()).RecordingPaused = true;
        await db.SaveChangesAsync();

        var (status, body) = await HttpResultTestHelpers.ExecuteAsync(await HandshakeAsync(db, "run-1"));

        Assert.Equal(403, status);
        Assert.Contains("Recording is paused for this project.", body);
        Assert.Empty(db.Sessions);
    }

    [Fact]
    public async Task Handshake_FullAccountStorage_Gets507()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedRevisionAsync(db, _p, "scene9", new string('c', 64));
        (await db.SceneRevisions.SingleAsync()).RawSizeBytes = 600;
        db.Sessions.Add(NewSession(_p, DateTime.UtcNow.AddDays(-30), rawBytes: 400));
        await db.SaveChangesAsync();

        await DefaultsAsync(db, d => d.StorageBytes = 1000);
        Assert.Equal(507, await HandshakeStatusAsync(db, "run-1"));
        await DefaultsAsync(db, d => d.StorageBytes = 1001);
        Assert.Equal(200, await HandshakeStatusAsync(db, "run-1"));
    }

    [Fact]
    public async Task Storage_IsCountedAcrossAllOfAnAccountsProjects()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        Guid other = Guid.NewGuid();
        await IngestEndpointsTests.SeedProjectAsync(db, other);
        Guid owner = (await db.Projects.SingleAsync(p => p.Id == _p)).UserId;
        (await db.Projects.SingleAsync(p => p.Id == other)).UserId = owner;
        db.Sessions.Add(NewSession(other, DateTime.UtcNow.AddDays(-30), rawBytes: 900)); // lives in the other project
        await db.SaveChangesAsync();
        await DefaultsAsync(db, d => d.StorageBytes = 1000);

        Assert.Equal(900, await StorageQuota.UsedByUserAsync(db, owner));
        Assert.Equal(200, await HandshakeStatusAsync(db, "run-1")); // 900 < 1000

        db.Sessions.Add(NewSession(other, DateTime.UtcNow.AddDays(-30), rawBytes: 100));
        await db.SaveChangesAsync();

        Assert.Equal(507, await HandshakeStatusAsync(db, "run-2")); // the project being recorded into is empty, the account is full
        Assert.Equal(0, await StorageQuota.UsedBytesAsync(db, _p));
    }

    [Fact]
    public async Task Handshake_SessionsPerDay_AreCountedOverARollingWindow()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        db.Sessions.Add(NewSession(_p, DateTime.UtcNow.AddHours(-25))); // outside the window: does not count
        await db.SaveChangesAsync();
        await DefaultsAsync(db, d => d.MaxSessionsPerDay = 2);

        Assert.Equal(200, await HandshakeStatusAsync(db, "run-1"));
        Assert.Equal(200, await HandshakeStatusAsync(db, "run-2"));
        Assert.Equal(429, await HandshakeStatusAsync(db, "run-3"));
        // A retried handshake of a session that already exists is not a new session.
        Assert.Equal(200, await HandshakeStatusAsync(db, "run-1"));
    }

    [Fact]
    public async Task Handshake_RecordedBytesPerDay_CountOnlySessionsOfTheLast24Hours()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        db.Sessions.Add(NewSession(_p, DateTime.UtcNow.AddHours(-30), rawBytes: 5000)); // too old to count
        db.Sessions.Add(NewSession(_p, DateTime.UtcNow.AddHours(-2), rawBytes: 600));
        await db.SaveChangesAsync();

        await DefaultsAsync(db, d => d.MaxRecordedBytesPerDay = 601);
        Assert.Equal(200, await HandshakeStatusAsync(db, "run-1"));
        await DefaultsAsync(db, d => d.MaxRecordedBytesPerDay = 600);
        Assert.Equal(429, await HandshakeStatusAsync(db, "run-2"));
    }

    [Fact]
    public async Task Handshake_ConcurrentRecordingLimit_Gets429()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        db.Sessions.Add(NewSession(_p, DateTime.UtcNow, status: SessionStatus.Recording));
        await db.SaveChangesAsync();
        await DefaultsAsync(db, d => d.MaxConcurrentRecordings = 1);

        Assert.Equal(429, await HandshakeStatusAsync(db, "run-1"));
    }

    [Fact]
    public async Task ZeroLimits_MeanUnlimited()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        db.Sessions.Add(NewSession(_p, DateTime.UtcNow, rawBytes: long.MaxValue / 4));
        await db.SaveChangesAsync();
        await DefaultsAsync(db, d =>
        {
            d.MaxSessionsPerDay = 0;
            d.MaxRecordedBytesPerDay = 0;
            d.StorageBytes = 0;
            d.MaxConcurrentRecordings = 0;
        });

        Assert.Equal(200, await HandshakeStatusAsync(db, "run-1"));
    }

    [Fact]
    public async Task AnOverrideBeatsTheDefault_ForEachHandshakeLimit()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        db.Sessions.Add(NewSession(_p, DateTime.UtcNow.AddHours(-1), rawBytes: 600, status: SessionStatus.Recording));
        await db.SaveChangesAsync();

        // The defaults forbid it...
        await DefaultsAsync(db, d => { d.StorageBytes = 100; d.MaxConcurrentRecordings = 1; d.MaxSessionsPerDay = 1; d.MaxRecordedBytesPerDay = 100; });
        Assert.Equal(507, await HandshakeStatusAsync(db, "run-1"));
        // ...an override for the account lifts each one in turn, and only then does the next limit apply.
        await OverrideAsync(db, l => l.StorageBytes = 0);
        Assert.Equal(429, await HandshakeStatusAsync(db, "run-1")); // concurrent recordings
        await OverrideAsync(db, l => l.MaxConcurrentRecordings = 5);
        Assert.Equal(429, await HandshakeStatusAsync(db, "run-1")); // sessions per day
        await OverrideAsync(db, l => l.MaxSessionsPerDay = 5);
        Assert.Equal(429, await HandshakeStatusAsync(db, "run-1")); // recorded bytes per day
        await OverrideAsync(db, l => l.MaxRecordedBytesPerDay = 10_000);
        Assert.Equal(200, await HandshakeStatusAsync(db, "run-1"));

        // And an override can be stricter than the default.
        await DefaultsAsync(db, d => { d.StorageBytes = 0; d.MaxConcurrentRecordings = 0; d.MaxSessionsPerDay = 0; d.MaxRecordedBytesPerDay = 0; });
        await OverrideAsync(db, l => { l.StorageBytes = 100; l.MaxConcurrentRecordings = null; l.MaxSessionsPerDay = null; l.MaxRecordedBytesPerDay = null; });
        Assert.Equal(507, await HandshakeStatusAsync(db, "run-2"));
    }

    [Fact]
    public async Task AnOverrideBeatsTheDefault_ForTheProjectLimit_TheVersionLimit_TheUploadSize_AndTheSessionLimits()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        Guid owner = (await db.Projects.SingleAsync(p => p.Id == _p)).UserId;
        await DefaultsAsync(db, d => { d.MaxProjects = 1; d.MaxRevisionsPerScene = 1; d.MaxSceneUploadBytes = 10; d.MaxSessionBytes = 10; d.MaxSessionMinutes = 1; });

        EffectiveLimits strict = await Limits.ForUserAsync(db, TestCaches.Fresh(), owner);
        Assert.Equal((1, 1, 10L, 10L, 1), (strict.MaxProjects, strict.MaxRevisionsPerScene, strict.MaxSceneUploadBytes, strict.MaxSessionBytes, strict.MaxSessionMinutes));

        await OverrideAsync(db, l =>
        {
            l.MaxProjects = 7;
            l.MaxRevisionsPerScene = 8;
            l.MaxSceneUploadBytes = 9;
            l.MaxSessionBytes = 11;
            l.MaxSessionMinutes = 12;
        });
        EffectiveLimits lifted = await Limits.ForUserAsync(db, TestCaches.Fresh(), owner);
        Assert.Equal((7, 8, 9L, 11L, 12), (lifted.MaxProjects, lifted.MaxRevisionsPerScene, lifted.MaxSceneUploadBytes, lifted.MaxSessionBytes, lifted.MaxSessionMinutes));

        // The project limit is enforced from the resolved value.
        for (int i = 0; i < 7; i++)
        {
            db.Projects.Add(new Project
            {
                Id = Guid.NewGuid(), UserId = owner, Name = "x", CreatedAtUtc = DateTime.UtcNow,
                RecordKeyHash = Guid.NewGuid().ToString(), RecordKeyEncrypted = "", RecordKeyPrefix = "", RecordKeyCreatedAtUtc = DateTime.UtcNow,
                UploadKeyHash = Guid.NewGuid().ToString(), UploadKeyEncrypted = "", UploadKeyPrefix = "", UploadKeyCreatedAtUtc = DateTime.UtcNow,
            });
        }

        await db.SaveChangesAsync();
        var (status, _) = await HttpResultTestHelpers.ExecuteAsync(await Projects.ProjectEndpoints.CreateAsync(
            new Projects.CreateProjectRequest("one more"), TestPrincipal.For(owner), db, TestProjects.Protector, TestCaches.Fresh()));
        Assert.Equal(409, status);

        // A one-version scene limit lifted to 8 lets a second version in; the upload size cap is the override's 9 bytes.
        await IngestEndpointsTests.SeedRevisionAsync(db, _p, "scene1", new string('d', 64));
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?sceneHash={Hash}");
        context.Request.Headers[IngestAccess.HeaderName] = IngestEndpointsTests.KeyFor(_p, ProjectKeyKind.Upload);
        context.Request.Body = new MemoryStream(IngestEndpointsTests.FakeGlb(200));
        var upload = await HttpResultTestHelpers.ExecuteAsync(
            await SceneUploadEndpoints.HandleAsync("scene1", context.Request, db, Config(), new StoragePaths(Config()), new SceneWorkSignal(), TestCaches.Fresh()));
        Assert.Equal(413, upload.StatusCode); // passed the version limit (8), stopped by the size override (9 bytes)
    }

    [Fact]
    public async Task Cache_IsClearedWhenAnAdminChangesALimit()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        Guid owner = (await db.Projects.SingleAsync(p => p.Id == _p)).UserId;
        var cache = TestCaches.Fresh();

        Assert.Equal(new AppSettings().MaxProjects, (await Limits.ForUserAsync(db, cache, owner)).MaxProjects);
        await DefaultsAsync(db, d => d.MaxProjects = 3);
        Assert.Equal(new AppSettings().MaxProjects, (await Limits.ForUserAsync(db, cache, owner)).MaxProjects); // still cached
        Limits.Invalidate(cache);
        Assert.Equal(3, (await Limits.ForUserAsync(db, cache, owner)).MaxProjects);
    }

    [Fact]
    public async Task SuspendedOwner_IsRefused403_AtHandshakeUploadAndSceneCheck()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        Guid owner = (await db.Projects.SingleAsync(p => p.Id == _p)).UserId;
        db.Users.Add(new User { Id = owner, Email = "o@example.com", PasswordHash = "x", SuspendedAtUtc = DateTime.UtcNow, SuspendedReason = "abuse" });
        await db.SaveChangesAsync();

        Assert.Equal(403, await HandshakeStatusAsync(db, "run-1"));

        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?sceneHash={Hash}");
        context.Request.Headers[IngestAccess.HeaderName] = IngestEndpointsTests.KeyFor(_p, ProjectKeyKind.Upload);
        context.Request.Body = new MemoryStream(IngestEndpointsTests.FakeGlb(200));
        var upload = await HttpResultTestHelpers.ExecuteAsync(
            await SceneUploadEndpoints.HandleAsync("scene1", context.Request, db, Config(), new StoragePaths(Config()), new SceneWorkSignal(), TestCaches.Fresh()));
        Assert.Equal(403, upload.StatusCode);

        var check = await HttpResultTestHelpers.ExecuteAsync(await SceneCheckEndpoints.HandleAsync(
            new SceneCheckRequest("scene1", Hash), IngestEndpointsTests.KeyedRequest(_p, ProjectKeyKind.Upload), db, Config()));
        Assert.Equal(403, check.StatusCode);
        Assert.Empty(db.Sessions);
        Assert.Empty(db.SceneRevisions);

        // Restored: the same keys work again.
        (await db.Users.SingleAsync()).SuspendedAtUtc = null;
        await db.SaveChangesAsync();
        Assert.Equal(200, await HandshakeStatusAsync(db, "run-1"));
    }

    [Fact]
    public async Task LowDisk_RefusesHandshakesAndSceneUploads_With507()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        await DefaultsAsync(db, d => d.MinFreeDiskBytes = long.MaxValue);
        ServerConfig low = Config();
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?sceneHash={Hash}");
        context.Request.Headers[IngestAccess.HeaderName] = IngestEndpointsTests.KeyFor(_p, ProjectKeyKind.Upload);
        context.Request.Body = new MemoryStream(IngestEndpointsTests.FakeGlb(200));

        var handshake = await HttpResultTestHelpers.ExecuteAsync(await HandshakeAsync(db, "run-1"));
        var upload = await HttpResultTestHelpers.ExecuteAsync(
            await SceneUploadEndpoints.HandleAsync("scene1", context.Request, db, low, new StoragePaths(low), new SceneWorkSignal(), TestCaches.Fresh()));

        Assert.Equal(507, handshake.StatusCode);
        Assert.Equal(507, upload.StatusCode);
        Assert.Empty(db.Sessions);
        Assert.Empty(db.SceneRevisions);
        await DefaultsAsync(db, d => d.MinFreeDiskBytes = 0);
        Assert.Equal(200, await HandshakeStatusAsync(db, "run-1"));
    }

    [Fact]
    public void DiskSpace_IsLowOnlyWhenGuardedAndBelowTheMinimum()
    {
        Assert.False(DiskSpace.IsLow(Config(), 0)); // guard off
        Assert.True(DiskSpace.IsLow(Config(), long.MaxValue));
        Assert.False(DiskSpace.IsLow(Config(), 1));
    }

    [Fact]
    public async Task Upload_IsRejectedWhenTheFileJustWrittenPushesTheProjectOverItsStorageLimit()
    {
        using var db = TestDbContextFactory.Create();
        await IngestEndpointsTests.SeedProjectAsync(db, _p);
        await DefaultsAsync(db, d => d.StorageBytes = 1500);
        ServerConfig config = Config();
        var paths = new StoragePaths(config);
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?sceneHash={Hash}");
        context.Request.Headers[IngestAccess.HeaderName] = IngestEndpointsTests.KeyFor(_p, ProjectKeyKind.Upload);
        context.Request.Body = new MemoryStream(IngestEndpointsTests.FakeGlb(2000));

        var (status, _) = await HttpResultTestHelpers.ExecuteAsync(
            await SceneUploadEndpoints.HandleAsync("scene1", context.Request, db, config, paths, new SceneWorkSignal(), TestCaches.Fresh()));

        Assert.Equal(507, status);
        Assert.Empty(db.SceneRevisions);
        string dir = Path.Combine(config.ScenesDir, _p.ToString("N"), "scene1", Hash);
        Assert.False(Directory.Exists(dir) && Directory.EnumerateFiles(dir).Any(), "the over-quota file must be deleted");
    }
}
