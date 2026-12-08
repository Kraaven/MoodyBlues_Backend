using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Account;
using MoodyBlues.Backend.Admin;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Compiler;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Projects;
using MoodyBlues.Backend.Sessions;

namespace MoodyBlues.Backend.Tests;

/// <summary>Phase 7: onboarding checklist, project-wide recordings, session metadata, notes, notifications, embed flag, re-invite, weekly retention warning.</summary>
public class Phase7Tests : IDisposable
{
    private static readonly string Hash = new('a', 64);
    private static readonly DateTime Now = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
    private readonly Phase6Fixture _f = new();

    public void Dispose() => _f.Dispose();

    private static T Body<T>(IResult result) => HttpResultTestHelpers.ExecuteAndDeserializeAsync<T>(result).GetAwaiter().GetResult()!;

    private async Task<(User Owner, Project Project)> OwnerWithProjectAsync(string email = "owner@example.com")
    {
        User owner = await _f.AddUserAsync(email);
        return (owner, await _f.AddProjectAsync(owner));
    }

    private Task<IResult> ListAsync(Project project, User owner, ProjectSessionsEndpoints.Query? q = null) =>
        ProjectSessionsEndpoints.ListAsync(project.Id, q ?? new ProjectSessionsEndpoints.Query(), TestPrincipal.For(owner.Id), _f.Db, _f.Cache);

    // ---- onboarding -------------------------------------------------------------------------------------

    [Fact]
    public async Task Onboarding_TicksStepsAsTheServerSeesThem_AndIsOwnerOnly()
    {
        User owner = await _f.AddUserAsync();
        User stranger = await _f.AddUserAsync("stranger@example.com");
        Guid pid = Guid.NewGuid();
        await IngestEndpointsTests.SeedProjectAsync(_f.Db, pid);
        Project project = await _f.Db.Projects.SingleAsync();
        project.UserId = owner.Id;
        await _f.Db.SaveChangesAsync();

        var fresh = Body<OnboardingResponse>(await ProjectEndpoints.OnboardingAsync(pid, TestPrincipal.For(owner.Id), _f.Db));
        Assert.False(fresh.ClientConnected);
        Assert.False(fresh.ConnectionStringSet);
        Assert.False(fresh.FirstSceneUploaded);
        Assert.False(fresh.FirstSessionRecorded);
        Assert.Null(fresh.ClientConnectedAtUtc);

        // A bad key does not tick anything.
        var bad = new DefaultHttpContext();
        bad.Request.Headers[IngestAccess.HeaderName] = "mbr_nonsense";
        Assert.Equal(401, await Phase6Fixture.StatusAsync(await SceneCheckEndpoints.ConnectionAsync(bad.Request, _f.Db)));
        Assert.False(Body<OnboardingResponse>(await ProjectEndpoints.OnboardingAsync(pid, TestPrincipal.For(owner.Id), _f.Db)).ClientConnected);

        Assert.Equal(200, await Phase6Fixture.StatusAsync(await SceneCheckEndpoints.ConnectionAsync(IngestEndpointsTests.KeyedRequest(pid, ProjectKeyKind.Upload), _f.Db)));
        var connected = Body<OnboardingResponse>(await ProjectEndpoints.OnboardingAsync(pid, TestPrincipal.For(owner.Id), _f.Db));
        Assert.True(connected.ClientConnected);
        Assert.True(connected.ConnectionStringSet);
        Assert.NotNull(connected.ClientConnectedAtUtc);
        Assert.False(connected.FirstSceneUploaded);

        // The first time is kept.
        DateTime first = connected.ClientConnectedAtUtc!.Value;
        await SceneCheckEndpoints.ConnectionAsync(IngestEndpointsTests.KeyedRequest(pid), _f.Db);
        Assert.Equal(first, (await _f.Db.Projects.SingleAsync()).FirstConnectionAtUtc);

        await IngestEndpointsTests.SeedRevisionAsync(_f.Db, pid, "scene1", Hash);
        _f.Db.Scenes.RemoveRange(_f.Db.Scenes);
        _f.Db.Scenes.Add(new Scene { ProjectId = pid, SceneId = "scene1", LatestHash = Hash, CreatedAtUtc = Now, UpdatedAtUtc = Now });
        await _f.Db.SaveChangesAsync();
        await _f.AddSessionAsync(pid, SessionStatus.Ready, Now);

        var done = Body<OnboardingResponse>(await ProjectEndpoints.OnboardingAsync(pid, TestPrincipal.For(owner.Id), _f.Db));
        Assert.True(done.FirstSceneUploaded);
        Assert.Equal(Now, done.FirstSceneUploadedAtUtc);
        Assert.True(done.FirstSessionRecorded);
        Assert.Equal(Now, done.FirstSessionRecordedAtUtc);

        Assert.Equal(404, await Phase6Fixture.StatusAsync(await ProjectEndpoints.OnboardingAsync(pid, TestPrincipal.For(stranger.Id), _f.Db)));
    }

    [Fact]
    public async Task Handshake_AlsoMarksTheClientAsConnected()
    {
        Guid pid = Guid.NewGuid();
        await IngestEndpointsTests.SeedProjectAsync(_f.Db, pid);
        await HandshakeEndpoints.HandleAsync(new HandshakeRequest("scene1", Hash, "run-1"), IngestEndpointsTests.KeyedRequest(pid), _f.Db, _f.Config, _f.Cache);
        Assert.NotNull((await _f.Db.Projects.SingleAsync()).FirstConnectionAtUtc);
    }

    // ---- recordings across a project ---------------------------------------------------------------------

    private async Task<(User Owner, Project Project, List<Session> Sessions)> SeedRecordingsAsync()
    {
        (User owner, Project project) = await OwnerWithProjectAsync();
        _f.Db.Scenes.Add(new Scene { ProjectId = project.Id, SceneId = "scene1", LatestHash = Hash, DisplayName = "Forest", CreatedAtUtc = Now, UpdatedAtUtc = Now });
        _f.Db.Scenes.Add(new Scene { ProjectId = project.Id, SceneId = "scene2", LatestHash = Hash, UnityName = "Desert", CreatedAtUtc = Now, UpdatedAtUtc = Now });
        await _f.Db.SaveChangesAsync();

        Session a = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-3), "scene1");
        a.DurationSeconds = 30;
        a.WarningLogCount = 2;
        a.Tags = ["boss", "qa"];
        a.Label = "Boss fight";
        a.BuildVersion = "1.2.0";
        a.Platform = "WindowsPlayer";
        Session b = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-2), "scene2");
        b.DurationSeconds = 120;
        b.IsPublic = true;
        b.ShareToken = "tok";
        b.ErrorLogCount = 1;
        b.BuildVersion = "1.3.0";
        Session c = await _f.AddSessionAsync(project.Id, SessionStatus.Failed, Now.AddDays(-1), "scene1");
        Session d = await _f.AddSessionAsync(project.Id, SessionStatus.Recording, Now, "scene2");
        d.DurationSeconds = 5;
        await _f.Db.SaveChangesAsync();
        return (owner, project, [a, b, c, d]);
    }

    private static List<Guid> Ids(ProjectSessionPage page) => page.Items.Select(i => i.Id).ToList();

    [Fact]
    public async Task ProjectSessions_ListsEverythingButFailedNewestFirst_WithSceneNamesAndMetadata()
    {
        (User owner, Project project, List<Session> s) = await SeedRecordingsAsync();
        _f.Db.Notes.Add(new Note { Id = Guid.NewGuid(), SessionId = s[0].Id, AuthorUserId = owner.Id, Text = "x", CreatedAtUtc = Now, UpdatedAtUtc = Now });
        await _f.Db.SaveChangesAsync();

        var page = Body<ProjectSessionPage>(await ListAsync(project, owner));

        Assert.Equal(3, page.Total);
        Assert.Equal(1, page.Page);
        Assert.Equal(new[] { s[3].Id, s[1].Id, s[0].Id }, Ids(page));
        ProjectSessionItem boss = page.Items.Single(i => i.Id == s[0].Id);
        Assert.Equal("Forest", boss.SceneName);
        Assert.Equal("Desert", page.Items.Single(i => i.Id == s[1].Id).SceneName);
        Assert.Equal(2, boss.WarningLogCount);
        Assert.Equal(1, boss.NoteCount);
        Assert.Equal("Boss fight", boss.Metadata.Label);
        Assert.Equal(["boss", "qa"], boss.Metadata.Tags);
        Assert.Equal("1.2.0", boss.Metadata.BuildVersion);
        Assert.True(page.Items.Single(i => i.Id == s[1].Id).IsPublic);
    }

    [Fact]
    public async Task ProjectSessions_Filters()
    {
        (User owner, Project project, List<Session> s) = await SeedRecordingsAsync();

        async Task<List<Guid>> Run(ProjectSessionsEndpoints.Query q) => Ids(Body<ProjectSessionPage>(await ListAsync(project, owner, q)));

        Assert.Equal(new[] { s[3].Id, s[1].Id }, await Run(new(SceneId: "scene2")));
        Assert.Equal(new[] { s[3].Id }, await Run(new(From: Now.AddDays(-1.5))));
        Assert.Equal(new[] { s[1].Id, s[0].Id }, await Run(new(To: Now.AddDays(-1.5))));
        Assert.Equal(new[] { s[1].Id }, await Run(new(MinDurationSec: 100)));
        Assert.Equal(new[] { s[3].Id, s[0].Id }, await Run(new(MaxDurationSec: 60)));
        Assert.Equal(new[] { s[1].Id }, await Run(new(Shared: true)));
        Assert.Equal(new[] { s[1].Id, s[0].Id }, await Run(new(HasIssues: true)));
        Assert.Equal(new[] { s[3].Id }, await Run(new(HasIssues: false)));
        Assert.Equal(new[] { s[0].Id }, await Run(new(Tag: " BOSS ")));
        Assert.Equal(new[] { s[0].Id }, await Run(new(SceneId: "scene1")));
        Assert.Empty(await Run(new(SceneId: "scene1", Shared: true)));
    }

    [Fact]
    public async Task ProjectSessions_HashAndWaitingFilters()
    {
        (User owner, Project project) = await OwnerWithProjectAsync();
        string other = new('b', 64);
        string pending = new('c', 64);
        await IngestEndpointsTests.SeedRevisionAsync(_f.Db, project.Id, "scene1", Hash);
        await IngestEndpointsTests.SeedRevisionAsync(_f.Db, project.Id, "scene1", other);
        Session a = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-3), "scene1", Hash);
        Session b = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-2), "scene1", other);
        Session c = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-1), "scene1", pending);
        Session d = await _f.AddSessionAsync(project.Id, SessionStatus.Recording, Now, "scene1", pending);

        async Task<List<Guid>> Run(ProjectSessionsEndpoints.Query q) => Ids(Body<ProjectSessionPage>(await ListAsync(project, owner, q)));

        Assert.Equal(new[] { a.Id }, await Run(new(Hash: Hash)));
        Assert.Equal(new[] { b.Id }, await Run(new(Hash: other)));
        Assert.Equal(new[] { d.Id, c.Id }, await Run(new(Waiting: true)));
        Assert.Equal(new[] { d.Id, c.Id, b.Id, a.Id }, await Run(new(Waiting: false)));
        Assert.Equal(new[] { d.Id, c.Id }, await Run(new(Hash: pending)));
        Assert.Empty(await Run(new(Hash: "nope")));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await ListAsync(project, owner, new(Hash: Hash, Waiting: true))));
        Assert.Equal(200, await Phase6Fixture.StatusAsync(await ListAsync(project, owner, new(Hash: Hash, Waiting: false))));
    }

    [Fact]
    public async Task ProjectSessions_NeverListsFailedRecordings()
    {
        (User owner, Project project) = await OwnerWithProjectAsync();
        Session ready = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-2));
        await _f.AddSessionAsync(project.Id, SessionStatus.Failed, Now.AddDays(-1));

        var page = Body<ProjectSessionPage>(await ListAsync(project, owner, new(Waiting: true)));
        Assert.Equal(1, page.Total);
        Assert.Equal(new[] { ready.Id }, Ids(page));
        Assert.Equal(1, Body<ProjectSessionPage>(await ListAsync(project, owner, new(Hash: Hash))).Total);
    }

    [Fact]
    public async Task ProjectSessions_SortAndPaging()
    {
        (User owner, Project project, List<Session> s) = await SeedRecordingsAsync();

        var byDuration = Body<ProjectSessionPage>(await ListAsync(project, owner, new(Sort: "duration", Dir: "asc")));
        Assert.Equal(new[] { s[3].Id, s[0].Id, s[1].Id }, Ids(byDuration));

        Assert.Equal(400, await Phase6Fixture.StatusAsync(await ListAsync(project, owner, new(Sort: "scene"))));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await ListAsync(project, owner, new(Sort: "status"))));

        var second = Body<ProjectSessionPage>(await ListAsync(project, owner, new(PageSize: 2, Page: 2)));
        Assert.Equal(3, second.Total);
        Assert.Equal(2, second.PageSize);
        Assert.Equal(2, second.Page);
        Assert.Equal(new[] { s[0].Id }, Ids(second));

        Assert.Equal(400, await Phase6Fixture.StatusAsync(await ListAsync(project, owner, new(Sort: "nope"))));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await ListAsync(project, owner, new(Dir: "sideways"))));
        Assert.Equal(ProjectSessionsEndpoints.MaxPageSize, Body<ProjectSessionPage>(await ListAsync(project, owner, new(PageSize: 100000))).PageSize);
    }

    [Fact]
    public async Task ProjectSessions_OtherUsersGet404_AndNeverSeeForeignSessions()
    {
        (User owner, Project project, _) = await SeedRecordingsAsync();
        User stranger = await _f.AddUserAsync("stranger@example.com");
        Project theirs = await _f.AddProjectAsync(stranger, "Theirs");
        await _f.AddSessionAsync(theirs.Id, SessionStatus.Ready, Now);

        Assert.Equal(404, await Phase6Fixture.StatusAsync(await ListAsync(project, stranger)));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await ProjectSessionsEndpoints.BulkDeleteAsync(
            project.Id, new BulkDeleteSessionsRequest([Guid.NewGuid()]), TestPrincipal.For(stranger.Id), _f.Db, _f.Paths)));
        Assert.Equal(3, Body<ProjectSessionPage>(await ListAsync(project, owner)).Total);
    }

    [Fact]
    public async Task BulkDelete_DeletesFinishedSessions_SkipsLiveOnesAndForeignIds()
    {
        (User owner, Project project, List<Session> s) = await SeedRecordingsAsync();
        User stranger = await _f.AddUserAsync("stranger@example.com");
        Project theirs = await _f.AddProjectAsync(stranger, "Theirs");
        Session foreign = await _f.AddSessionAsync(theirs.Id, SessionStatus.Ready, Now);
        Session compiling = await _f.AddSessionAsync(project.Id, SessionStatus.Compiling, Now);
        var unknown = Guid.NewGuid();

        IResult result = await ProjectSessionsEndpoints.BulkDeleteAsync(
            project.Id,
            new BulkDeleteSessionsRequest([s[0].Id, s[2].Id, s[3].Id, compiling.Id, foreign.Id, unknown, s[0].Id]),
            TestPrincipal.For(owner.Id), _f.Db, _f.Paths);
        var response = Body<BulkDeleteSessionsResponse>(result);

        Assert.Equal(new[] { s[0].Id, s[2].Id }.Order(), response.Deleted.Order());
        Assert.Equal(
            new[] { (s[3].Id, "recordingOrCompiling"), (compiling.Id, "recordingOrCompiling"), (foreign.Id, "notFound"), (unknown, "notFound") }.Order(),
            response.Skipped.Select(x => (x.Id, x.Reason)).Order());
        Assert.False(await _f.Db.Sessions.AnyAsync(x => x.Id == s[0].Id));
        Assert.False(Directory.Exists(_f.SessionDirFull(s[0])));
        Assert.True(await _f.Db.Sessions.AnyAsync(x => x.Id == s[3].Id));
        Assert.True(await _f.Db.Sessions.AnyAsync(x => x.Id == compiling.Id));
        Assert.True(await _f.Db.Sessions.AnyAsync(x => x.Id == foreign.Id));
        Assert.Equal(2, await _f.Db.AuditEvents.CountAsync(e => e.Action == AuditLog.SessionDelete && e.UserId == owner.Id));

        Assert.Equal(400, await Phase6Fixture.StatusAsync(await ProjectSessionsEndpoints.BulkDeleteAsync(
            project.Id, new BulkDeleteSessionsRequest([]), TestPrincipal.For(owner.Id), _f.Db, _f.Paths)));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await ProjectSessionsEndpoints.BulkDeleteAsync(
            project.Id, new BulkDeleteSessionsRequest(Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()).ToList()), TestPrincipal.For(owner.Id), _f.Db, _f.Paths)));
    }

    // ---- handshake metadata ------------------------------------------------------------------------------

    [Fact]
    public async Task Handshake_StoresMetadata_CleanedAndExposedInTheDtos()
    {
        Guid pid = Guid.NewGuid();
        await IngestEndpointsTests.SeedProjectAsync(_f.Db, pid);
        var request = new HandshakeRequest(
            "scene1", Hash, "run-1", " 1.4.2\u0007 ", "WindowsPlayer", "6000.0.1f1", "  nightly ", [" Boss ", "boss", "QA", "", "  "]);

        Assert.Equal(200, await Phase6Fixture.StatusAsync(await HandshakeEndpoints.HandleAsync(request, IngestEndpointsTests.KeyedRequest(pid), _f.Db, _f.Config, _f.Cache)));

        Session session = await _f.Db.Sessions.SingleAsync();
        Assert.Equal("1.4.2", session.BuildVersion);
        Assert.Equal("WindowsPlayer", session.Platform);
        Assert.Equal("6000.0.1f1", session.UnityVersion);
        Assert.Equal("nightly", session.Label);
        Assert.Equal(["boss", "qa"], session.Tags);

        SessionMetadataView view = SessionEndpoints.MetadataOf(session);
        Assert.Equal("nightly", view.Label);
        Assert.Equal(["boss", "qa"], SessionEndpoints.ToDetail(session, 0).Metadata.Tags);
        Assert.Equal("1.4.2", SessionEndpoints.ToSharedDetail(session).Metadata.BuildVersion);
    }

    [Fact]
    public async Task Handshake_WithoutMetadata_StillWorks_AndARetryUpdatesIt()
    {
        Guid pid = Guid.NewGuid();
        await IngestEndpointsTests.SeedProjectAsync(_f.Db, pid);
        await HandshakeEndpoints.HandleAsync(new HandshakeRequest("scene1", Hash, "run-1"), IngestEndpointsTests.KeyedRequest(pid), _f.Db, _f.Config, _f.Cache);
        Session session = await _f.Db.Sessions.SingleAsync();
        Assert.Null(session.Label);
        Assert.Empty(session.Tags);

        await HandshakeEndpoints.HandleAsync(new HandshakeRequest("scene1", Hash, "run-1", Label: "later", Tags: ["a"]), IngestEndpointsTests.KeyedRequest(pid), _f.Db, _f.Config, _f.Cache);
        session = await _f.Db.Sessions.SingleAsync();
        Assert.Equal("later", session.Label);
        Assert.Equal(["a"], session.Tags);
    }

    [Theory]
    [InlineData("build")]
    [InlineData("platform")]
    [InlineData("unity")]
    [InlineData("label")]
    [InlineData("tag")]
    [InlineData("tags")]
    public async Task Handshake_RejectsOverlongMetadata(string field)
    {
        Guid pid = Guid.NewGuid();
        await IngestEndpointsTests.SeedProjectAsync(_f.Db, pid);
        string tooLong = new('x', 101);
        var request = field switch
        {
            "build" => new HandshakeRequest("scene1", Hash, "run", BuildVersion: tooLong),
            "platform" => new HandshakeRequest("scene1", Hash, "run", Platform: tooLong),
            "unity" => new HandshakeRequest("scene1", Hash, "run", UnityVersion: tooLong),
            "label" => new HandshakeRequest("scene1", Hash, "run", Label: tooLong),
            "tag" => new HandshakeRequest("scene1", Hash, "run", Tags: [new string('x', 41)]),
            _ => new HandshakeRequest("scene1", Hash, "run", Tags: Enumerable.Range(0, 21).Select(i => "t" + i).ToArray()),
        };

        Assert.Equal(400, await Phase6Fixture.StatusAsync(await HandshakeEndpoints.HandleAsync(request, IngestEndpointsTests.KeyedRequest(pid), _f.Db, _f.Config, _f.Cache)));
        Assert.Empty(_f.Db.Sessions);

        // The limits themselves are fine.
        var atLimit = new HandshakeRequest("scene1", Hash, "run", Label: new string('x', 100), Tags: Enumerable.Range(0, 20).Select(i => new string((char)('a' + i), 40)).ToArray());
        Assert.Equal(200, await Phase6Fixture.StatusAsync(await HandshakeEndpoints.HandleAsync(atLimit, IngestEndpointsTests.KeyedRequest(pid), _f.Db, _f.Config, _f.Cache)));
    }

    // ---- notes -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Notes_OwnerCrud_WithValidation()
    {
        (User owner, Project project) = await OwnerWithProjectAsync();
        Session session = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now);
        var principal = TestPrincipal.For(owner.Id);
        string id = session.Id.ToString();

        IResult created = await NoteEndpoints.CreateAsync(id, new NoteRequest(12.5, "  first  "), principal, _f.Db);
        Assert.Equal(201, await Phase6Fixture.StatusAsync(created));
        var note = Body<NoteResponse>(created);
        Assert.Equal("first", note.Text);
        Assert.Equal(12.5, note.TimeSec);
        Assert.Equal(owner.Id, (await _f.Db.Notes.SingleAsync()).AuthorUserId);

        await NoteEndpoints.CreateAsync(id, new NoteRequest(2, "earlier"), principal, _f.Db);
        var list = Body<List<NoteResponse>>(await NoteEndpoints.ListAsync(id, principal, _f.Db));
        Assert.Equal(new[] { 2.0, 12.5 }, list.Select(n => n.TimeSec));

        var updated = Body<NoteResponse>(await NoteEndpoints.UpdateAsync(id, note.Id, new NoteRequest(20, "changed"), principal, _f.Db));
        Assert.Equal("changed", updated.Text);
        Assert.Equal(20, updated.TimeSec);

        Assert.Equal(400, await Phase6Fixture.StatusAsync(await NoteEndpoints.CreateAsync(id, new NoteRequest(1, "   "), principal, _f.Db)));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await NoteEndpoints.CreateAsync(id, new NoteRequest(1, new string('x', 2001)), principal, _f.Db)));
        Assert.Equal(201, await Phase6Fixture.StatusAsync(await NoteEndpoints.CreateAsync(id, new NoteRequest(1, new string('x', 2000)), principal, _f.Db)));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await NoteEndpoints.CreateAsync(id, new NoteRequest(-1, "x"), principal, _f.Db)));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await NoteEndpoints.CreateAsync(id, new NoteRequest(double.NaN, "x"), principal, _f.Db)));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await NoteEndpoints.UpdateAsync(id, note.Id, new NoteRequest(1, ""), principal, _f.Db)));

        Assert.Equal(204, await Phase6Fixture.StatusAsync(await NoteEndpoints.DeleteAsync(id, note.Id, principal, _f.Db)));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await NoteEndpoints.DeleteAsync(id, note.Id, principal, _f.Db)));
        Assert.Equal(2, await _f.Db.Notes.CountAsync());
    }

    [Fact]
    public async Task Notes_AreOwnerOnly_AndGoWithTheirSession()
    {
        (User owner, Project project) = await OwnerWithProjectAsync();
        User stranger = await _f.AddUserAsync("stranger@example.com");
        Session session = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now);
        string id = session.Id.ToString();
        var note = Body<NoteResponse>(await NoteEndpoints.CreateAsync(id, new NoteRequest(1, "mine"), TestPrincipal.For(owner.Id), _f.Db));
        var other = TestPrincipal.For(stranger.Id);

        Assert.Equal(404, await Phase6Fixture.StatusAsync(await NoteEndpoints.ListAsync(id, other, _f.Db)));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await NoteEndpoints.CreateAsync(id, new NoteRequest(1, "x"), other, _f.Db)));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await NoteEndpoints.UpdateAsync(id, note.Id, new NoteRequest(1, "x"), other, _f.Db)));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await NoteEndpoints.DeleteAsync(id, note.Id, other, _f.Db)));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await NoteEndpoints.ListAsync("not-a-guid", TestPrincipal.For(owner.Id), _f.Db)));
        Assert.Equal("mine", (await _f.Db.Notes.SingleAsync()).Text);

        // A note id of another session is not reachable through this one.
        Session second = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now);
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await NoteEndpoints.DeleteAsync(second.Id.ToString(), note.Id, TestPrincipal.For(owner.Id), _f.Db)));

        await SessionDeletion.DeleteAsync(_f.Db, _f.Paths, session, owner.Id, AuditLog.SessionDelete);
        Assert.Empty(_f.Db.Notes);
    }

    [Fact]
    public async Task Share_ServesNotesOnlyWhenTheOwnerIncludedThem_AndReportsTheEmbedFlag()
    {
        (User owner, Project project) = await OwnerWithProjectAsync();
        Session session = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now);
        var principal = TestPrincipal.For(owner.Id);
        await NoteEndpoints.CreateAsync(session.Id.ToString(), new NoteRequest(9, "later"), principal, _f.Db);
        await NoteEndpoints.CreateAsync(session.Id.ToString(), new NoteRequest(3, "sooner"), principal, _f.Db);

        // Default: public with neither notes nor embedding.
        var sharing = Body<SharingResponse>(await SessionEndpoints.SetSharingAsync(session.Id.ToString(), new SharingRequest(true), principal, _f.Db));
        Assert.False(sharing.IncludeNotes);
        Assert.False(sharing.AllowEmbed);
        var plain = Body<SharedSessionResponse>(await ShareEndpoints.GetAsync(sharing.ShareToken!, _f.Db));
        Assert.Null(plain.Notes);
        Assert.False(plain.AllowEmbed);

        // Turning them on; omitting them later keeps them.
        sharing = Body<SharingResponse>(await SessionEndpoints.SetSharingAsync(session.Id.ToString(), new SharingRequest(true, IncludeNotes: true, AllowEmbed: true), principal, _f.Db));
        Assert.True(sharing.IncludeNotes);
        Assert.True(sharing.AllowEmbed);
        sharing = Body<SharingResponse>(await SessionEndpoints.SetSharingAsync(session.Id.ToString(), new SharingRequest(true), principal, _f.Db));
        Assert.True(sharing.IncludeNotes);
        Assert.True(sharing.AllowEmbed);

        var shared = Body<SharedSessionResponse>(await ShareEndpoints.GetAsync(sharing.ShareToken!, _f.Db));
        Assert.True(shared.AllowEmbed);
        Assert.Equal(new[] { "sooner", "later" }, shared.Notes!.Select(n => n.Text));
        Assert.Equal(new[] { 3.0, 9.0 }, shared.Notes!.Select(n => n.TimeSec));

        Assert.True(SessionEndpoints.ToDetail((await _f.Db.Sessions.FindAsync(session.Id))!, 0) is { ShareIncludeNotes: true, ShareAllowEmbed: true });

        // Explicitly off again; the response is an empty list only while notes are shared.
        await SessionEndpoints.SetSharingAsync(session.Id.ToString(), new SharingRequest(true, IncludeNotes: false, AllowEmbed: false), principal, _f.Db);
        var off = Body<SharedSessionResponse>(await ShareEndpoints.GetAsync(sharing.ShareToken!, _f.Db));
        Assert.Null(off.Notes);
        Assert.False(off.AllowEmbed);

        // The anonymous response never carries who wrote the notes.
        await SessionEndpoints.SetSharingAsync(session.Id.ToString(), new SharingRequest(true, IncludeNotes: true), principal, _f.Db);
        (_, string json) = await HttpResultTestHelpers.ExecuteAsync(await ShareEndpoints.GetAsync(sharing.ShareToken!, _f.Db));
        Assert.DoesNotContain("authorUserId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(owner.Id.ToString(), json);
    }

    [Fact]
    public async Task AccountExport_IncludesNotesAndMetadata()
    {
        (User owner, Project project) = await OwnerWithProjectAsync();
        Session session = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now);
        session.Label = "export me";
        session.Tags = ["t1"];
        await _f.Db.SaveChangesAsync();
        await NoteEndpoints.CreateAsync(session.Id.ToString(), new NoteRequest(4, "remember this"), TestPrincipal.For(owner.Id), _f.Db);

        AccountExport.Plan plan = await AccountExport.BuildPlanAsync(_f.Db, _f.Paths, owner);

        using JsonDocument doc = JsonDocument.Parse(plan.AccountJson);
        JsonElement exported = doc.RootElement.GetProperty("projects")[0].GetProperty("sessions")[0];
        Assert.Equal("export me", exported.GetProperty("label").GetString());
        Assert.Equal("t1", exported.GetProperty("tags")[0].GetString());
        JsonElement note = exported.GetProperty("notes")[0];
        Assert.Equal("remember this", note.GetProperty("text").GetString());
        Assert.Equal(4, note.GetProperty("timeSec").GetDouble());
    }

    // ---- notifications -------------------------------------------------------------------------------------

    private async Task<Session> FinishAsync(Project project, SessionStatus status)
    {
        Session session = await _f.AddSessionAsync(project.Id, SessionStatus.Compiling, Now);
        session.Status = status;
        await ReplayNotifications.MarkAsync(_f.Db, session, CancellationToken.None);
        await _f.Db.SaveChangesAsync();
        return session;
    }

    private Task<int> FlushAsync(DateTime at) => ReplayNotifications.FlushAsync(_f.Db, _f.Emails, at, CancellationToken.None);

    [Fact]
    public async Task NotificationSettings_AreOwnerOnly_AndValidated()
    {
        (User owner, Project project) = await OwnerWithProjectAsync();
        User stranger = await _f.AddUserAsync("stranger@example.com");

        Assert.Equal("off", Body<NotificationSettingsResponse>(await ProjectEndpoints.GetNotificationsAsync(project.Id, TestPrincipal.For(owner.Id), _f.Db)).NotifyOnReplay);
        var set = Body<NotificationSettingsResponse>(await ProjectEndpoints.SetNotificationsAsync(project.Id, new NotificationSettingsRequest("Failures"), TestPrincipal.For(owner.Id), _f.Db));
        Assert.Equal("failures", set.NotifyOnReplay);
        Assert.Equal(ReplayNotifyMode.Failures, (await _f.Db.Projects.FindAsync(project.Id))!.NotifyOnReplay);
        Assert.Contains(_f.Db.AuditEvents, e => e.Action == AuditLog.ProjectNotifications && e.UserId == owner.Id);

        Assert.Equal(400, await Phase6Fixture.StatusAsync(await ProjectEndpoints.SetNotificationsAsync(project.Id, new NotificationSettingsRequest("sometimes"), TestPrincipal.For(owner.Id), _f.Db)));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await ProjectEndpoints.SetNotificationsAsync(project.Id, new NotificationSettingsRequest(null), TestPrincipal.For(owner.Id), _f.Db)));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await ProjectEndpoints.SetNotificationsAsync(project.Id, new NotificationSettingsRequest("all"), TestPrincipal.For(stranger.Id), _f.Db)));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await ProjectEndpoints.GetNotificationsAsync(project.Id, TestPrincipal.For(stranger.Id), _f.Db)));
    }

    [Fact]
    public async Task Notifications_OffSendsNothing_FailuresIgnoresReady_AllCoversBoth()
    {
        (User owner, Project project) = await OwnerWithProjectAsync();

        await FinishAsync(project, SessionStatus.Failed);
        Assert.Equal(0, await FlushAsync(Now));
        Assert.Empty(TestEmails.Drain(_f.Emails));

        project.NotifyOnReplay = ReplayNotifyMode.Failures;
        await _f.Db.SaveChangesAsync();
        await FinishAsync(project, SessionStatus.Ready);
        Assert.Equal(0, await FlushAsync(Now));
        Assert.Empty(TestEmails.Drain(_f.Emails));
        await FinishAsync(project, SessionStatus.Failed);
        Assert.Equal(1, await FlushAsync(Now));
        EmailMessage failure = Assert.Single(TestEmails.Drain(_f.Emails));
        Assert.Equal(owner.Email, failure.To);
        Assert.Contains("1 replay failed", failure.TextBody);

        project.NotifyOnReplay = ReplayNotifyMode.All;
        await _f.Db.SaveChangesAsync();
        await FinishAsync(project, SessionStatus.Ready);
        Assert.Equal(1, await FlushAsync(Now.AddHours(1)));
        Assert.Contains("1 replay is ready", Assert.Single(TestEmails.Drain(_f.Emails)).TextBody);
    }

    [Fact]
    public async Task Notifications_AreDebouncedPerProject_AndBatchWhatFinishedMeanwhile()
    {
        (User owner, Project project) = await OwnerWithProjectAsync();
        Project other = await _f.AddProjectAsync(owner, "Other");
        project.NotifyOnReplay = ReplayNotifyMode.All;
        other.NotifyOnReplay = ReplayNotifyMode.All;
        await _f.Db.SaveChangesAsync();

        await FinishAsync(project, SessionStatus.Ready);
        Assert.Equal(1, await FlushAsync(Now));
        Assert.Single(TestEmails.Drain(_f.Emails));

        // Within ten minutes: held back, still pending. A different project is not affected by it.
        await FinishAsync(project, SessionStatus.Ready);
        await FinishAsync(project, SessionStatus.Failed);
        await FinishAsync(other, SessionStatus.Ready);
        Assert.Equal(1, await FlushAsync(Now.AddMinutes(5)));
        EmailMessage otherEmail = Assert.Single(TestEmails.Drain(_f.Emails));
        Assert.Contains("Other", otherEmail.TextBody);
        Assert.Equal(2, await _f.Db.Sessions.CountAsync(s => s.NotificationPending));

        // After the window the held-back ones go out as one email.
        Assert.Equal(1, await FlushAsync(Now.AddMinutes(11)));
        EmailMessage batch = Assert.Single(TestEmails.Drain(_f.Emails));
        Assert.Contains("1 replay is ready and 1 replay failed", batch.TextBody);
        Assert.Equal(0, await _f.Db.Sessions.CountAsync(s => s.NotificationPending));

        Assert.Equal(0, await FlushAsync(Now.AddHours(1)));
        Assert.Empty(TestEmails.Drain(_f.Emails));
    }

    [Fact]
    public async Task Notifications_AreDroppedWhenSwitchedOffBeforeTheFlush()
    {
        (_, Project project) = await OwnerWithProjectAsync();
        project.NotifyOnReplay = ReplayNotifyMode.All;
        await _f.Db.SaveChangesAsync();
        await FinishAsync(project, SessionStatus.Ready);

        project.NotifyOnReplay = ReplayNotifyMode.Off;
        await _f.Db.SaveChangesAsync();
        Assert.Equal(0, await FlushAsync(Now));
        Assert.Empty(TestEmails.Drain(_f.Emails));
        Assert.Equal(0, await _f.Db.Sessions.CountAsync(s => s.NotificationPending));
    }

    // ---- re-invite -------------------------------------------------------------------------------------------

    private async Task<IResult> ReinviteAsync(User admin, Guid id) =>
        await AdminEndpoints.ReinviteAsync(id, TestPrincipal.For(admin.Id), _f.Db, _f.Emails, _f.Config);

    [Fact]
    public async Task Reinvite_IssuesAFreshCode_ThatAcceptsTheInvitation()
    {
        User admin = await _f.AddUserAsync("boss@example.com", admin: true);
        IResult invited = await AdminEndpoints.InviteAsync(new InviteRequest("friend@example.com"), TestPrincipal.For(admin.Id), _f.Db, _f.Emails, _f.Config);
        Assert.Equal(201, await Phase6Fixture.StatusAsync(invited));
        string firstCode = TestEmails.TakeCode(_f.Emails);
        User friend = await _f.Db.Users.SingleAsync(u => u.Email == "friend@example.com");

        // The resend cooldown applies, as for every code.
        Assert.Equal(429, await Phase6Fixture.StatusAsync(await ReinviteAsync(admin, friend.Id)));
        Assert.Empty(TestEmails.Drain(_f.Emails));

        foreach (EmailCode c in _f.Db.EmailCodes)
        {
            c.CreatedAtUtc = DateTime.UtcNow.AddMinutes(-5);
        }

        await _f.Db.SaveChangesAsync();
        Assert.Equal(200, await Phase6Fixture.StatusAsync(await ReinviteAsync(admin, friend.Id)));
        EmailMessage email = Assert.Single(TestEmails.Drain(_f.Emails));
        Assert.Equal("friend@example.com", email.To);
        Assert.Contains("72 hours", email.TextBody);
        Assert.Contains(_f.Db.AuditEvents, e => e.Action == AuditLog.AdminUserReinvite && e.Target == friend.Id.ToString() && e.UserId == admin.Id);

        string newCode = System.Text.RegularExpressions.Regex.Match(email.TextBody, @"\b\d{8}\b").Value;
        Assert.Null(await EmailCodes.VerifyAsync(_f.Db, _f.Config, "friend@example.com", EmailCodePurpose.Invite, firstCode));
        Assert.NotNull(await EmailCodes.VerifyAsync(_f.Db, _f.Config, "friend@example.com", EmailCodePurpose.Invite, newCode));
    }

    [Fact]
    public async Task Reinvite_Refuses_AcceptedAccounts_Admins_AndUnknownIds()
    {
        User admin = await _f.AddUserAsync("boss@example.com", admin: true);
        User accepted = await _f.AddUserAsync("done@example.com");
        accepted.TermsAcceptedAtUtc = Now;
        await _f.Db.SaveChangesAsync();

        Assert.Equal(409, await Phase6Fixture.StatusAsync(await ReinviteAsync(admin, accepted.Id)));
        Assert.Equal(409, await Phase6Fixture.StatusAsync(await ReinviteAsync(admin, admin.Id)));
        Assert.Equal(404, await Phase6Fixture.StatusAsync(await ReinviteAsync(admin, Guid.NewGuid())));
        Assert.Empty(TestEmails.Drain(_f.Emails));
        Assert.DoesNotContain(_f.Db.AuditEvents, e => e.Action == AuditLog.AdminUserReinvite);
    }

    // ---- retention: one warning email per week ------------------------------------------------------------------

    [Fact]
    public async Task RetentionWarnings_AreBatchedToOneEmailPerWeek()
    {
        (await _f.Db.AppSettings.SingleAsync()).RetentionDays = 30;
        await _f.Db.SaveChangesAsync();
        Limits.Invalidate(_f.Cache);
        (User owner, Project project) = await OwnerWithProjectAsync();
        Session first = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-27));
        Session second = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-28));

        await RetentionService.RunOnceAsync(_f.Db, _f.Cache, _f.Emails, _f.Paths, Now);
        Assert.Contains("2 of your recorded sessions", Assert.Single(TestEmails.Drain(_f.Emails)).TextBody);
        Assert.NotNull((await _f.Db.Users.FindAsync(owner.Id))!.RetentionWarningSentAtUtc);

        // A session that comes into range two days later is NOT warned about yet: this account was emailed this week.
        Session late = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-23));
        await RetentionService.RunOnceAsync(_f.Db, _f.Cache, _f.Emails, _f.Paths, Now.AddDays(2));
        Assert.Empty(TestEmails.Drain(_f.Emails));
        Assert.Null((await _f.Db.Sessions.FindAsync(late.Id))!.RetentionWarnedAtUtc);

        // An unwarned session is never deleted, even once due.
        await RetentionService.RunOnceAsync(_f.Db, _f.Cache, _f.Emails, _f.Paths, Now.AddDays(6));
        Assert.True(await _f.Db.Sessions.AnyAsync(s => s.Id == late.Id));
        Assert.False(await _f.Db.Sessions.AnyAsync(s => s.Id == first.Id)); // the warned ones go on schedule
        Assert.False(await _f.Db.Sessions.AnyAsync(s => s.Id == second.Id));
        Assert.Empty(TestEmails.Drain(_f.Emails));

        // A week after the last email the next one lists what is still unwarned.
        await RetentionService.RunOnceAsync(_f.Db, _f.Cache, _f.Emails, _f.Paths, Now.AddDays(7));
        EmailMessage next = Assert.Single(TestEmails.Drain(_f.Emails));
        Assert.Contains("1 of your recorded sessions is", next.TextBody);
        Assert.NotNull((await _f.Db.Sessions.FindAsync(late.Id))!.RetentionWarnedAtUtc);
    }
}
