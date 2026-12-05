using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Projects;
using MoodyBlues.Backend.Scenes;

namespace MoodyBlues.Backend.Tests;

/// <summary>
/// Exercises <see cref="ProjectEndpoints"/> directly against an EF Core
/// InMemory-backed <see cref="MoodyBluesDbContext"/> -- no live Postgres or running host needed.
/// </summary>
public class ProjectEndpointsTests
{
    [Fact]
    public async Task Create_StoresTheProject_WithARecordKeyAndAnUploadKey()
    {
        using var db = TestDbContextFactory.Create();
        Guid userId = Guid.NewGuid();

        var result = await ProjectEndpoints.CreateAsync(new CreateProjectRequest("My Game"), TestPrincipal.For(userId), db, TestProjects.Protector, TestCaches.Fresh());
        var response = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ProjectSummaryResponse>(result);

        Assert.NotNull(response);
        Assert.Equal("My Game", response!.Name);
        Assert.Equal(0, response.SceneCount);
        Assert.StartsWith(IngestAccess.RecordKeyPrefix, response.RecordKeyPrefix);
        Assert.StartsWith(IngestAccess.UploadKeyPrefix, response.UploadKeyPrefix);
        Assert.False(response.RecordingPaused);

        Project? project = await db.Projects.FindAsync(response.Id);
        Assert.NotNull(project);
        Assert.Equal(userId, project!.UserId);
        Assert.Equal(response.RecordKeyPrefix, project.RecordKeyPrefix);
        Assert.Equal(response.UploadKeyPrefix, project.UploadKeyPrefix);

        // Each stored hash is the one that kind of key resolves through, and each ciphertext opens only as its own kind.
        string record = TestProjects.Protector.TryUnprotect(project.RecordKeyEncrypted, project.Id, ProjectKeyKind.Record)!;
        string upload = TestProjects.Protector.TryUnprotect(project.UploadKeyEncrypted, project.Id, ProjectKeyKind.Upload)!;
        Assert.Equal(Hashing.Sha256Hex(record), project.RecordKeyHash);
        Assert.Equal(Hashing.Sha256Hex(upload), project.UploadKeyHash);
        Assert.StartsWith(IngestAccess.RecordKeyPrefix, record);
        Assert.StartsWith(IngestAccess.UploadKeyPrefix, upload);
        Assert.Null(TestProjects.Protector.TryUnprotect(project.RecordKeyEncrypted, project.Id, ProjectKeyKind.Upload));
        Assert.Null(TestProjects.Protector.TryUnprotect(project.RecordKeyEncrypted, Guid.NewGuid(), ProjectKeyKind.Record));
    }

    [Fact]
    public async Task Create_BlankName_ReturnsBadRequest()
    {
        using var db = TestDbContextFactory.Create();

        var result = await ProjectEndpoints.CreateAsync(new CreateProjectRequest("   "), TestPrincipal.For(Guid.NewGuid()), db, TestProjects.Protector, TestCaches.Fresh());
        var (statusCode, _) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(400, statusCode);
    }

    [Fact]
    public async Task List_OnlyReturnsCallersOwnProjects_WithSceneCounts()
    {
        using var db = TestDbContextFactory.Create();
        Guid userA = Guid.NewGuid();
        Guid userB = Guid.NewGuid();

        await ProjectEndpoints.CreateAsync(new CreateProjectRequest("A's Project"), TestPrincipal.For(userA), db, TestProjects.Protector, TestCaches.Fresh());
        await ProjectEndpoints.CreateAsync(new CreateProjectRequest("B's Project"), TestPrincipal.For(userB), db, TestProjects.Protector, TestCaches.Fresh());

        var listResult = await ProjectEndpoints.ListAsync(TestPrincipal.For(userA), db);
        var projects = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<List<ProjectSummaryResponse>>(listResult);

        Assert.NotNull(projects);
        Assert.Single(projects!);
        Assert.Equal("A's Project", projects![0].Name);
    }

    [Fact]
    public async Task Get_IncludesScenesOfThatProject_WithConnectionString()
    {
        using var db = TestDbContextFactory.Create();
        Guid userId = Guid.NewGuid();

        var createResult = await ProjectEndpoints.CreateAsync(new CreateProjectRequest("Scened Project"), TestPrincipal.For(userId), db, TestProjects.Protector, TestCaches.Fresh());
        var created = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ProjectSummaryResponse>(createResult);

        db.Scenes.Add(new Scene
        {
            ProjectId = created!.Id,
            SceneId = "scene-1",
            LatestHash = new string('a', 64),
            DisplayName = "Renamed Scene",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        db.SceneRevisions.Add(new SceneRevision
        {
            ProjectId = created.Id,
            SceneId = "scene-1",
            Hash = new string('a', 64),
            RawGlbPath = "raw.glb",
            RawSizeBytes = 512,
            RawDecodedSizeBytes = 2048,
            CreatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        var getResult = await ProjectEndpoints.GetAsync(created.Id, TestPrincipal.For(userId), db, TestProjects.Config, TestProjects.Protector, TestCaches.Fresh());
        var detail = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ProjectDetailResponse>(getResult);

        Assert.NotNull(detail);
        Assert.Single(detail!.Scenes);
        Assert.Equal("scene-1", detail.Scenes[0].SceneId);
        Assert.Equal("Renamed Scene", detail.Scenes[0].DisplayName);
        Assert.Equal(2048, detail.Scenes[0].SizeBytes);
        Assert.Equal(SceneProcessingStatus.Pending, detail.Scenes[0].ProcessingStatus);
        Assert.StartsWith("http://" + IngestAccess.RecordKeyPrefix, detail.RecordConnectionString);
        Assert.StartsWith("http://" + IngestAccess.UploadKeyPrefix, detail.UploadConnectionString);
        Assert.False(detail.RecordingPaused);
        Assert.Equal(512, detail.Usage.StorageUsedBytes);
        var defaults = new AppSettings();
        Assert.Equal(defaults.StorageBytes, detail.Usage.StorageLimitBytes);
        Assert.Equal(512, detail.Usage.ProjectStorageUsedBytes);
        Assert.Equal(0, detail.Usage.RecordingSessions);
        Assert.Equal(defaults.MaxConcurrentRecordings, detail.Usage.ConcurrentSessionsLimit);
        Assert.Equal(defaults.MaxSessionsPerDay, detail.Usage.SessionsPerDayLimit);
        Assert.Equal(defaults.MaxRecordedBytesPerDay, detail.Usage.RecordedBytesPerDayLimit);
        Assert.Equal(defaults.MaxProjects, detail.Usage.ProjectsLimit);
    }

    [Fact]
    public async Task Get_KeyThatCannotBeDecrypted_HasNoConnectionString()
    {
        using var db = TestDbContextFactory.Create();
        Guid userId = Guid.NewGuid();
        var created = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ProjectSummaryResponse>(
            await ProjectEndpoints.CreateAsync(new CreateProjectRequest("Moved secret"), TestPrincipal.For(userId), db, TestProjects.Protector, TestCaches.Fresh()));

        // The same database read by a server whose key encryption secret changed.
        var otherSecret = new IngestKeyProtector(new Config.ServerConfig { KeyEncryptionSecret = new string('x', 40) });
        var detail = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ProjectDetailResponse>(
            await ProjectEndpoints.GetAsync(created!.Id, TestPrincipal.For(userId), db, TestProjects.Config, otherSecret, TestCaches.Fresh()));

        Assert.Null(detail!.RecordConnectionString);
        Assert.Null(detail.UploadConnectionString);
        Assert.Equal(created.RecordKeyPrefix, detail.RecordKeyPrefix);
        Assert.Equal(created.UploadKeyPrefix, detail.UploadKeyPrefix);
    }

    [Fact]
    public async Task Get_SceneListBuiltFromOneRevisionQuery_PicksEachScenesOwnLatestRevision()
    {
        using var db = TestDbContextFactory.Create();
        Guid userId = Guid.NewGuid();
        var created = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ProjectSummaryResponse>(
            await ProjectEndpoints.CreateAsync(new CreateProjectRequest("Two scenes"), TestPrincipal.For(userId), db, TestProjects.Protector, TestCaches.Fresh()));
        string oldHash = new('1', 64), newHash = new('2', 64);

        await IngestEndpointsTests.SeedRevisionAsync(db, created!.Id, "a", oldHash);
        await IngestEndpointsTests.SeedRevisionAsync(db, created.Id, "b", oldHash);
        db.SceneRevisions.Add(new SceneRevision { ProjectId = created.Id, SceneId = "a", Hash = newHash, Version = 2, RawGlbPath = "x", RawDecodedSizeBytes = 99, CreatedAtUtc = DateTime.UtcNow });
        (await db.Scenes.FindAsync(created.Id, "a"))!.LatestHash = newHash;
        await db.SaveChangesAsync();

        var detail = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ProjectDetailResponse>(
            await ProjectEndpoints.GetAsync(created.Id, TestPrincipal.For(userId), db, TestProjects.Config, TestProjects.Protector, TestCaches.Fresh()));

        Assert.Equal(2, detail!.Scenes.Count);
        Assert.Equal(2, detail.Scenes.Single(x => x.SceneId == "a").CurrentVersion);
        Assert.Equal(99, detail.Scenes.Single(x => x.SceneId == "a").SizeBytes);
        Assert.Equal(0, detail.Scenes.Single(x => x.SceneId == "b").CurrentVersion);
    }

    [Fact]
    public async Task Get_OtherUsersProject_ReturnsNotFound()
    {
        using var db = TestDbContextFactory.Create();
        Guid owner = Guid.NewGuid();
        Guid intruder = Guid.NewGuid();

        var createResult = await ProjectEndpoints.CreateAsync(new CreateProjectRequest("Private Project"), TestPrincipal.For(owner), db, TestProjects.Protector, TestCaches.Fresh());
        var created = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ProjectSummaryResponse>(createResult);

        var getResult = await ProjectEndpoints.GetAsync(created!.Id, TestPrincipal.For(intruder), db, TestProjects.Config, TestProjects.Protector, TestCaches.Fresh());
        var (statusCode, _) = await HttpResultTestHelpers.ExecuteAsync(getResult);

        Assert.Equal(404, statusCode);
    }

    private static async Task<ProjectSummaryResponse> CreateAsync(MoodyBluesDbContext db, Guid userId, string name = "Game") =>
        (await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ProjectSummaryResponse>(
            await ProjectEndpoints.CreateAsync(new CreateProjectRequest(name), TestPrincipal.For(userId), db, TestProjects.Protector, TestCaches.Fresh())))!;

    [Fact]
    public async Task RotateRecordKey_ReplacesOnlyTheRecordKey_AndAuditsIt()
    {
        using var db = TestDbContextFactory.Create();
        Guid userId = Guid.NewGuid();
        ProjectSummaryResponse created = await CreateAsync(db, userId);
        Project before = await db.Projects.AsNoTracking().SingleAsync();

        var response = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ProjectKeyResponse>(
            await ProjectEndpoints.RotateRecordKeyAsync(created.Id, TestPrincipal.For(userId), db, TestProjects.Config, TestProjects.Protector));

        Project after = await db.Projects.SingleAsync();
        Assert.NotEqual(before.RecordKeyHash, after.RecordKeyHash);
        Assert.Equal(before.UploadKeyHash, after.UploadKeyHash);
        Assert.StartsWith("http://" + IngestAccess.RecordKeyPrefix, response!.ConnectionString);
        Assert.Equal(after.RecordKeyPrefix, response.KeyPrefix);
        string key = response.ConnectionString["http://".Length..response.ConnectionString.IndexOf('@')];
        Assert.Equal(after.RecordKeyHash, Hashing.Sha256Hex(key));
        AuditEvent audit = await db.AuditEvents.SingleAsync();
        Assert.Equal(AuditLog.RecordKeyRotate, audit.Action);
    }

    [Fact]
    public async Task RotateUploadKey_ReplacesOnlyTheUploadKey_AndAuditsItSeparately()
    {
        using var db = TestDbContextFactory.Create();
        Guid userId = Guid.NewGuid();
        ProjectSummaryResponse created = await CreateAsync(db, userId);
        Project before = await db.Projects.AsNoTracking().SingleAsync();

        var response = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<ProjectKeyResponse>(
            await ProjectEndpoints.RotateUploadKeyAsync(created.Id, TestPrincipal.For(userId), db, TestProjects.Config, TestProjects.Protector));

        Project after = await db.Projects.SingleAsync();
        Assert.Equal(before.RecordKeyHash, after.RecordKeyHash);
        Assert.NotEqual(before.UploadKeyHash, after.UploadKeyHash);
        Assert.StartsWith("http://" + IngestAccess.UploadKeyPrefix, response!.ConnectionString);
        Assert.Equal(AuditLog.UploadKeyRotate, (await db.AuditEvents.SingleAsync()).Action);
    }

    [Fact]
    public async Task Rotate_OtherUsersProject_IsNotFound()
    {
        using var db = TestDbContextFactory.Create();
        ProjectSummaryResponse created = await CreateAsync(db, Guid.NewGuid());

        var (record, _) = await HttpResultTestHelpers.ExecuteAsync(
            await ProjectEndpoints.RotateRecordKeyAsync(created.Id, TestPrincipal.For(Guid.NewGuid()), db, TestProjects.Config, TestProjects.Protector));
        var (upload, _) = await HttpResultTestHelpers.ExecuteAsync(
            await ProjectEndpoints.RotateUploadKeyAsync(created.Id, TestPrincipal.For(Guid.NewGuid()), db, TestProjects.Config, TestProjects.Protector));

        Assert.Equal(404, record);
        Assert.Equal(404, upload);
    }

    [Fact]
    public async Task Create_BeyondTheProjectLimit_ReturnsConflict()
    {
        using var db = TestDbContextFactory.Create();
        Guid userId = Guid.NewGuid();
        db.AppSettings.Single().MaxProjects = 2;
        await db.SaveChangesAsync();
        for (int i = 0; i < 2; i++)
        {
            await ProjectEndpoints.CreateAsync(new CreateProjectRequest($"P{i}"), TestPrincipal.For(userId), db, TestProjects.Protector, TestCaches.Fresh());
        }

        var (status, body) = await HttpResultTestHelpers.ExecuteAsync(
            await ProjectEndpoints.CreateAsync(new CreateProjectRequest("One too many"), TestPrincipal.For(userId), db, TestProjects.Protector, TestCaches.Fresh()));
        var (otherUser, _) = await HttpResultTestHelpers.ExecuteAsync(
            await ProjectEndpoints.CreateAsync(new CreateProjectRequest("Mine"), TestPrincipal.For(Guid.NewGuid()), db, TestProjects.Protector, TestCaches.Fresh()));

        Assert.Equal(409, status);
        Assert.Contains("2 projects", body);
        Assert.Equal(200, otherUser);
        Assert.Equal(3, await db.Projects.CountAsync());
    }

    [Fact]
    public async Task SetRecording_PausesAndResumes_ClosesLiveStreamsOnPause_AndAudits()
    {
        using var db = TestDbContextFactory.Create();
        Guid userId = Guid.NewGuid();
        ProjectSummaryResponse created = await CreateAsync(db, userId);
        var session = new Session
        {
            Id = Guid.NewGuid(), ProjectId = created.Id, SceneId = "s", SceneHash = new string('a', 64), ClientSessionId = "run",
            StreamTokenHash = "t", RawLogPath = "x", Status = SessionStatus.Recording,
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync();
        var connections = new Ingest.ActiveConnections();
        using var abort = new CancellationTokenSource();
        using IDisposable registration = connections.Opened(session.Id, abort);

        var paused = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<RecordingStateResponse>(
            await ProjectEndpoints.SetRecordingAsync(created.Id, new SetRecordingRequest(true), TestPrincipal.For(userId), db, connections));

        Assert.True(paused!.RecordingPaused);
        Assert.True((await db.Projects.SingleAsync()).RecordingPaused);
        Assert.True(abort.IsCancellationRequested);
        Assert.Contains(db.AuditEvents, e => e.Action == AuditLog.ProjectRecordingPause);

        var resumed = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<RecordingStateResponse>(
            await ProjectEndpoints.SetRecordingAsync(created.Id, new SetRecordingRequest(false), TestPrincipal.For(userId), db, connections));

        Assert.False(resumed!.RecordingPaused);
        Assert.Contains(db.AuditEvents, e => e.Action == AuditLog.ProjectRecordingResume);
    }

    [Fact]
    public async Task SetRecording_OtherUsersProject_IsNotFound()
    {
        using var db = TestDbContextFactory.Create();
        ProjectSummaryResponse created = await CreateAsync(db, Guid.NewGuid());

        var (status, _) = await HttpResultTestHelpers.ExecuteAsync(
            await ProjectEndpoints.SetRecordingAsync(created.Id, new SetRecordingRequest(true), TestPrincipal.For(Guid.NewGuid()), db, new Ingest.ActiveConnections()));

        Assert.Equal(404, status);
        Assert.False((await db.Projects.SingleAsync()).RecordingPaused);
    }
}
