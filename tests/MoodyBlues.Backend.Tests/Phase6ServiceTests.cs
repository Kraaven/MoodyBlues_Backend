using System.Text.Json;
using Microsoft.AspNetCore.Http;
using MoodyBlues.Backend.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Compiler;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Monitoring;
using MoodyBlues.Backend.Projects;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Scenes.Processing;
using MoodyBlues.Backend.Sessions;

namespace MoodyBlues.Backend.Tests;

/// <summary>Project rename and delete, share-link expiry, invitations and terms, health and alerts.</summary>
public class Phase6ServiceTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private readonly Phase6Fixture _f = new();

    public void Dispose() => _f.Dispose();

    // ---- projects ----

    [Fact]
    public async Task Rename_ValidatesLikeCreate_AuditsAndIsOwnerOnly()
    {
        User owner = await _f.AddUserAsync();
        Project project = await _f.AddProjectAsync(owner, "Old");

        Assert.Equal(400, await Phase6Fixture.StatusAsync(await ProjectEndpoints.RenameAsync(project.Id, new RenameProjectRequest("  "), TestPrincipal.For(owner.Id), _f.Db)));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await ProjectEndpoints.RenameAsync(project.Id, new RenameProjectRequest(new string('x', 201)), TestPrincipal.For(owner.Id), _f.Db)));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await ProjectEndpoints.RenameAsync(project.Id, new RenameProjectRequest("Hijack"), TestPrincipal.For(Guid.NewGuid()), _f.Db)));

        var ok = await HttpResultTestHelpers.ExecuteAsync(await ProjectEndpoints.RenameAsync(project.Id, new RenameProjectRequest("  New name "), TestPrincipal.For(owner.Id), _f.Db));
        Assert.Equal(200, ok.StatusCode);
        Assert.Equal("New name", (await _f.Db.Projects.FindAsync(project.Id))!.Name);
        Assert.Contains(await _f.Db.AuditEvents.ToListAsync(), e => e.Action == AuditLog.ProjectRename && e.Detail.Contains("'Old' -> 'New name'"));
    }

    [Fact]
    public async Task DeleteProject_NeedsTheTypedName_IsRefusedWhileRecordingOrCompiling_ThenRemovesEverything()
    {
        User owner = await _f.AddUserAsync();
        Project project = await _f.AddProjectAsync(owner, "My Game");
        string hash = new('a', 64);
        await _f.AddRevisionAsync(project.Id, "scene1", hash, 1, [1, 2, 3]);
        Session recording = await _f.AddSessionAsync(project.Id, SessionStatus.Recording, DateTime.UtcNow);
        var connections = new ActiveConnections();

        Task<IResult> Delete(string confirm, Guid? user = null) => ProjectEndpoints.DeleteAsync(
            project.Id, new DeleteProjectRequest(confirm), TestPrincipal.For(user ?? owner.Id), _f.Db, _f.Paths, connections);

        Assert.Equal(400, await Phase6Fixture.StatusAsync(await Delete("my game")));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await Delete("My Game", Guid.NewGuid())));
        Assert.Equal(409, await Phase6Fixture.StatusAsync(await Delete("My Game")));
        recording.Status = SessionStatus.Compiling;
        await _f.Db.SaveChangesAsync();
        Assert.Equal(409, await Phase6Fixture.StatusAsync(await Delete("My Game")));
        Assert.True(await _f.Db.Projects.AnyAsync());

        recording.Status = SessionStatus.Ready;
        await _f.Db.SaveChangesAsync();
        var done = await HttpResultTestHelpers.ExecuteAsync(await Delete("My Game"));

        Assert.Equal(200, done.StatusCode);
        Assert.Empty(_f.Db.Projects);
        Assert.Empty(_f.Db.Scenes);
        Assert.Empty(_f.Db.SceneRevisions);
        Assert.Empty(_f.Db.Sessions);
        Assert.False(Directory.Exists(_f.Paths.SessionFull(project.Id.ToString("N"))));
        Assert.False(Directory.Exists(_f.Paths.SceneFull(project.Id.ToString("N"))));
        Assert.Contains(await _f.Db.AuditEvents.ToListAsync(), e => e.Action == AuditLog.ProjectDelete && e.UserId == owner.Id && e.Target == project.Id.ToString());
    }

    // ---- share expiry ----

    private async Task<(User Owner, Session Session)> SharedSessionAsync()
    {
        User owner = await _f.AddUserAsync();
        Project project = await _f.AddProjectAsync(owner);
        await _f.AddRevisionAsync(project.Id, "scene1", new string('a', 64), 1, [1]);
        return (owner, await _f.AddSessionAsync(project.Id, SessionStatus.Ready, DateTime.UtcNow, replay: [1]));
    }

    private async Task<SharingResponse> ShareAsync(User owner, Session s, bool isPublic, int? days) =>
        (await HttpResultTestHelpers.ExecuteAndDeserializeAsync<SharingResponse>(
            await SessionEndpoints.SetSharingAsync(s.Id.ToString(), new SharingRequest(isPublic, days), TestPrincipal.For(owner.Id), _f.Db)))!;

    private async Task<int> ViewAsync(string token) => (await HttpResultTestHelpers.ExecuteAsync(await ShareEndpoints.GetAsync(token, _f.Db))).StatusCode;

    [Fact]
    public async Task ShareLink_Expires_LikeADisabledOne_AndTheExpiryIsExposed()
    {
        (User owner, Session session) = await SharedSessionAsync();

        SharingResponse seven = await ShareAsync(owner, session, true, 7);
        Assert.InRange((seven.ShareExpiresAtUtc!.Value - DateTime.UtcNow).TotalDays, 6.99, 7.01);
        Assert.Equal(200, await ViewAsync(seven.ShareToken!));
        Assert.Equal(200, await Phase6Fixture.StatusAsync(await ShareEndpoints.DownloadSceneAsync(seven.ShareToken!, _f.Db, _f.Paths, _f.Http())));

        var detail = JsonSerializer.Deserialize<SessionDetailResponse>(
            (await HttpResultTestHelpers.ExecuteAsync(await SessionEndpoints.GetAsync(session.Id.ToString(), TestPrincipal.For(owner.Id), _f.Db, _f.Cache))).Body, Web)!;
        Assert.Equal(seven.ShareExpiresAtUtc, detail.ShareExpiresAtUtc);

        session.ShareExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await _f.Db.SaveChangesAsync();
        Assert.Equal(404, await ViewAsync(seven.ShareToken!));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await ShareEndpoints.DownloadReplayAsync(seven.ShareToken!, _f.Db, _f.Paths, _f.Http())));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await ShareEndpoints.DownloadSceneAsync(seven.ShareToken!, _f.Db, _f.Paths, _f.Http())));

        // Sharing again with a new period revives the same link; null means never.
        SharingResponse thirty = await ShareAsync(owner, session, true, 30);
        Assert.Equal(seven.ShareToken, thirty.ShareToken);
        Assert.InRange((thirty.ShareExpiresAtUtc!.Value - DateTime.UtcNow).TotalDays, 29.99, 30.01);
        Assert.Equal(200, await ViewAsync(thirty.ShareToken!));
        SharingResponse never = await ShareAsync(owner, session, true, null);
        Assert.Null(never.ShareExpiresAtUtc);
        Assert.Equal(200, await ViewAsync(never.ShareToken!));
    }

    [Fact]
    public async Task ShareLink_OnlyAcceptsSevenThirtyOrNever()
    {
        (User owner, Session session) = await SharedSessionAsync();
        foreach (int days in new[] { 0, 1, 14, -7, 365 })
        {
            Assert.Equal(400, await Phase6Fixture.StatusAsync(await SessionEndpoints.SetSharingAsync(
                session.Id.ToString(), new SharingRequest(true, days), TestPrincipal.For(owner.Id), _f.Db)));
        }

        Assert.False((await _f.Db.Sessions.FindAsync(session.Id))!.IsPublic);
    }

    // ---- invitations and terms ----

    [Fact]
    public async Task InviteCodes_Live72Hours_OtherCodesTenMinutes()
    {
        string? invite = await EmailCodes.IssueAsync(_f.Db, _f.Config, "friend@example.com", EmailCodePurpose.Invite);
        string? register = await EmailCodes.IssueAsync(_f.Db, _f.Config, "friend@example.com", EmailCodePurpose.Register);
        Assert.NotNull(invite);
        Assert.NotNull(register);

        EmailCode inviteRow = await _f.Db.EmailCodes.SingleAsync(c => c.Purpose == EmailCodePurpose.Invite);
        EmailCode registerRow = await _f.Db.EmailCodes.SingleAsync(c => c.Purpose == EmailCodePurpose.Register);
        Assert.InRange((inviteRow.ExpiresAtUtc - inviteRow.CreatedAtUtc).TotalHours, 71.99, 72.01);
        Assert.InRange((registerRow.ExpiresAtUtc - registerRow.CreatedAtUtc).TotalMinutes, 9.99, 10.01);

        // Three days later it still works, up to its expiry, and not after.
        inviteRow.CreatedAtUtc = DateTime.UtcNow.AddHours(-71);
        inviteRow.ExpiresAtUtc = DateTime.UtcNow.AddHours(1);
        await _f.Db.SaveChangesAsync();
        Assert.NotNull(await EmailCodes.VerifyAsync(_f.Db, _f.Config, "friend@example.com", EmailCodePurpose.Invite, invite));
    }

    [Fact]
    public async Task AcceptInvite_AfterTheCodeExpired_OrForAnAccountInUse_IsRefused()
    {
        User invited = await _f.AddUserAsync("friend@example.com");
        string code = (await EmailCodes.IssueAsync(_f.Db, _f.Config, invited.Email, EmailCodePurpose.Invite))!;
        EmailCode row = await _f.Db.EmailCodes.SingleAsync();
        row.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await _f.Db.SaveChangesAsync();

        Task<IResult> Accept(string c) => AuthEndpoints.AcceptInviteAsync(
            new AcceptInviteRequest(invited.Email, c, "a-fresh-password", true), _f.Http().Response, _f.Db, _f.Jwt, _f.Config, _f.Cache);
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await Accept(code)));

        // An account that already accepted the terms is in use: an invitation code cannot reset its password.
        invited.TermsAcceptedAtUtc = DateTime.UtcNow;
        await _f.Db.SaveChangesAsync();
        string fresh = (await EmailCodes.IssueAsync(_f.Db, _f.Config, invited.Email, EmailCodePurpose.Invite))!;
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await Accept(fresh)));
    }

    [Fact]
    public async Task Registration_RequiresAcceptingTheTerms_AndRecordsWhen()
    {
        string code = (await EmailCodes.IssueAsync(_f.Db, _f.Config, "new@example.com", EmailCodePurpose.Register))!;

        Task<IResult> Verify(bool terms) => AuthEndpoints.VerifyRegistrationAsync(
            new VerifyRegistrationRequest("new@example.com", code, "long-enough-pass", terms), _f.Http().Response, _f.Db, _f.Jwt, _f.Config);

        var refused = await HttpResultTestHelpers.ExecuteAsync(await Verify(false));
        Assert.Equal(400, refused.StatusCode);
        Assert.Contains("terms", refused.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_f.Db.Users); // and the refusal did not spend the code

        Assert.Equal(200, await Phase6Fixture.StatusAsync(await Verify(true)));
        Assert.NotNull((await _f.Db.Users.SingleAsync()).TermsAcceptedAtUtc);
    }

    // ---- health ----

    private static async Task<HealthResponse> HealthBodyAsync(int expectedStatus, Phase6Fixture f)
    {
        (int status, HealthResponse body) = await HealthReport.BuildAsync(f.Db, f.Cache, f.Config, DateTime.UtcNow);
        Assert.Equal(expectedStatus, status);
        return body;
    }

    [Fact]
    public async Task Health_IsOk_WhenEverythingIsFine_AndRevealsNoPaths()
    {
        HealthResponse health = await HealthBodyAsync(200, _f);

        Assert.Equal("ok", health.Status);
        Assert.Equal("ok", health.Database);
        Assert.Equal(0, health.CompileQueue);
        Assert.Null(health.LastBackupUtc);
        Assert.Equal(2 * new AppSettings().MinFreeDiskBytes, health.DiskLowThresholdBytes);
        string json = JsonSerializer.Serialize(health, Web);
        Assert.DoesNotContain(_f.Root, json);
        Assert.Equal(
            ["compileQueue", "database", "diskFreeBytes", "diskLowThresholdBytes", "lastBackupUtc", "status"],
            JsonDocument.Parse(json).RootElement.EnumerateObject().Select(p => p.Name).Order().ToArray());
    }

    [Fact]
    public async Task Health_IsDegraded_WhenDiskIsBelowTwiceTheReserve()
    {
        (await _f.Db.AppSettings.SingleAsync()).MinFreeDiskBytes = long.MaxValue / 4;
        await _f.Db.SaveChangesAsync();

        Assert.Equal("degraded", (await HealthBodyAsync(200, _f)).Status);
    }

    [Fact]
    public async Task Health_IsDegraded_WhenTheBackupIsOlderThan26Hours_AndOkWhenFresh()
    {
        string status = Path.Combine(_f.Root, "backup-status", "last-backup");
        Directory.CreateDirectory(Path.GetDirectoryName(status)!);
        using var stale = new Phase6Fixture(status);
        File.WriteAllText(status, DateTime.UtcNow.AddHours(-30).ToString("O"));
        HealthResponse old = await HealthBodyAsync(200, stale);
        Assert.Equal("degraded", old.Status);
        Assert.NotNull(old.LastBackupUtc);

        File.WriteAllText(status, DateTime.UtcNow.AddHours(-2).ToString("yyyy-MM-ddTHH:mm:ssZ"));
        Assert.Equal("ok", (await HealthBodyAsync(200, stale)).Status);

        // No timestamp yet: fine on a fresh install, stale once the server has been up longer than a backup interval.
        File.Delete(status);
        DateTime now = DateTime.UtcNow;
        Assert.False(BackupStatus.IsStale(stale.Config, null, now, processStartedUtc: now.AddHours(-1)));
        Assert.True(BackupStatus.IsStale(stale.Config, null, now, processStartedUtc: now.AddHours(-27)));
        Assert.False(BackupStatus.IsStale(_f.Config, null, now, processStartedUtc: now.AddHours(-99))); // not monitored
    }

    [Fact]
    public async Task Health_IsDegraded_WhenTheCompileQueueIsStuck()
    {
        User owner = await _f.AddUserAsync();
        Project project = await _f.AddProjectAsync(owner);
        await _f.AddSessionAsync(project.Id, SessionStatus.Queued, DateTime.UtcNow.AddMinutes(-2));
        HealthResponse busy = await HealthBodyAsync(200, _f);
        Assert.Equal("ok", busy.Status);
        Assert.Equal(1, busy.CompileQueue);

        await _f.AddSessionAsync(project.Id, SessionStatus.Queued, DateTime.UtcNow.AddHours(-3));
        Assert.Equal("degraded", (await HealthBodyAsync(200, _f)).Status);
    }

    [Fact]
    public async Task Health_Is503_OnlyWhenTheDatabaseIsUnreachable()
    {
        var options = new DbContextOptionsBuilder<MoodyBluesDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=2;Command Timeout=2")
            .Options;
        using var db = new MoodyBluesDbContext(options);

        (int status, HealthResponse body) = await HealthReport.BuildAsync(db, _f.Cache, _f.Config, DateTime.UtcNow);

        Assert.Equal(503, status);
        Assert.Equal("down", body.Status);
    }

    [Fact]
    public async Task AdminOverview_ExposesTheLastBackupTime()
    {
        string status = Path.Combine(_f.Root, "last-backup");
        Directory.CreateDirectory(_f.Root);
        File.WriteAllText(status, "2026-12-05T03:00:00Z");
        using var f = new Phase6Fixture(status);

        var overview = await MoodyBlues.Backend.Admin.AdminMetrics.OverviewAsync(f.Db, f.Config, new ActiveConnections(), 0);

        Assert.Equal(new DateTime(2026, 12, 5, 3, 0, 0, DateTimeKind.Utc), overview.LastBackupUtc);
    }

    // ---- alerts ----

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Alerts_AreDebouncedPerKind_ForSixHours()
    {
        var clock = new Clock();
        var queue = new EmailQueue();
        var alerts = new AlertService(queue, _f.Config, clock);

        Assert.True(alerts.Report(AlertKind.CompileFailed, "compile", "first"));
        Assert.False(alerts.Report(AlertKind.CompileFailed, "compile", "second"));
        Assert.True(alerts.Report(AlertKind.DiskLow, "disk", "other kind is independent"));

        clock.Now = clock.Now.AddHours(5.9);
        Assert.False(alerts.Report(AlertKind.CompileFailed, "compile", "still debounced"));
        clock.Now = clock.Now.AddMinutes(10);
        Assert.True(alerts.Report(AlertKind.CompileFailed, "compile", "again"));

        List<EmailMessage> sent = TestEmails.Drain(queue);
        Assert.Equal(3, sent.Count);
        Assert.All(sent, m => Assert.Equal(Phase6Fixture.AdminEmail, m.To));
        Assert.StartsWith("[MoodyBlues alert]", sent[0].Subject);
    }

    [Fact]
    public void Alerts_NeedAnAdminAddress()
    {
        var queue = new EmailQueue();
        Assert.False(new AlertService(queue, new ServerConfig()).Report(AlertKind.DiskLow, "disk", "x"));
        Assert.Empty(TestEmails.Drain(queue));
    }

    [Fact]
    public async Task Monitor_AlertsOnLowDisk_AndOnAStaleBackup()
    {
        string status = Path.Combine(_f.Root, "last-backup");
        Directory.CreateDirectory(_f.Root);
        File.WriteAllText(status, DateTime.UtcNow.AddHours(-40).ToString("O"));
        using var f = new Phase6Fixture(status);
        (await f.Db.AppSettings.SingleAsync()).MinFreeDiskBytes = long.MaxValue / 4;
        await f.Db.SaveChangesAsync();
        var alerts = new AlertService(f.Emails, f.Config);
        var monitor = new AlertMonitorService(null!, f.Config, alerts);

        await monitor.CheckAsync(f.Db, f.Cache, CancellationToken.None);
        await monitor.CheckAsync(f.Db, f.Cache, CancellationToken.None); // debounced

        List<EmailMessage> sent = TestEmails.Drain(f.Emails);
        Assert.Equal(2, sent.Count);
        Assert.Contains(sent, m => m.Subject.Contains("disk", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(sent, m => m.Subject.Contains("backup", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AFailedCompile_AlertsTheAdmin()
    {
        var alerts = new AlertService(_f.Emails, _f.Config);
        string dbName = Guid.NewGuid().ToString();
        using ServiceProvider services = new ServiceCollection()
            .AddDbContext<MoodyBluesDbContext>(o => o.UseInMemoryDatabase(dbName))
            .AddSingleton(alerts)
            .BuildServiceProvider();
        Guid projectId = Guid.NewGuid();
        string hash = new('c', 64);
        using (IServiceScope scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MoodyBluesDbContext>();
            await IngestEndpointsTests.SeedRevisionAsync(db, projectId, "scene1", hash);
            SceneRevision revision = (await db.SceneRevisions.FindAsync(projectId, "scene1", hash))!;
            revision.RegistryReady = true;
            revision.RegistryPath = "does-not-exist.json";
            db.Sessions.Add(new Session
            {
                Id = Guid.NewGuid(), ProjectId = projectId, SceneId = "scene1", SceneHash = hash, ClientSessionId = "c", StreamTokenHash = "t",
                RawLogPath = "missing.mblog", Status = SessionStatus.Queued, CreatedAtUtc = DateTime.UtcNow, LastActivityUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var worker = new CompileWorker(services.GetRequiredService<IServiceScopeFactory>(), _f.Config, _f.Paths, new ActiveConnections(), new CompileWorkSignal());
        Assert.True(await worker.CompileNextAsync(DateTime.UtcNow, CancellationToken.None));

        EmailMessage alert = Assert.Single(TestEmails.Drain(_f.Emails));
        Assert.Equal(Phase6Fixture.AdminEmail, alert.To);
        Assert.Contains("compile", alert.Subject, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FailingOptimizer : IGltfOptimizer
    {
        public Task<bool> OptimizeAsync(string inputPath, string outputPath, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    [Fact]
    public async Task AFailedSceneOptimization_AlertsTheAdmin_AndKeepsTheUploadServable()
    {
        Guid projectId = Guid.NewGuid();
        await IngestEndpointsTests.SeedRevisionAsync(_f.Db, projectId, "scene1", new string('d', 64));
        SceneRevision revision = (await _f.Db.SceneRevisions.SingleAsync());
        revision.RegistryReady = true;
        await IngestEndpointsTests.WriteStoredRawAsync(_f.Paths.SceneFull(revision.RawGlbPath), IngestEndpointsTests.FakeGlb(100));
        await _f.Db.SaveChangesAsync();
        var alerts = new AlertService(_f.Emails, _f.Config);

        var worker = new SceneProcessingWorker(null!, _f.Paths, new SceneWorkSignal(), new CompileWorkSignal());
        await worker.ProcessAsync(revision, _f.Db, new FailingOptimizer(), CancellationToken.None, alerts);

        Assert.Equal(SceneProcessingStatus.Failed, revision.Status);
        Assert.Null(revision.OptimizedGlbPath);
        Assert.Single(TestEmails.Drain(_f.Emails));
        // No plain temporaries are left behind.
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_f.Paths.SceneFull(revision.RawGlbPath))!));
    }
}
