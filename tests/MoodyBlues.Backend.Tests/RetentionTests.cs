using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Admin;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Sessions;

namespace MoodyBlues.Backend.Tests;

/// <summary>The daily retention job, the "Keep" pin, and what the session lists say about when a session will go.</summary>
public class RetentionTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private readonly Phase6Fixture _f = new();

    public void Dispose() => _f.Dispose();

    private async Task SetDefaultRetentionAsync(int days)
    {
        (await _f.Db.AppSettings.SingleAsync()).RetentionDays = days;
        await _f.Db.SaveChangesAsync();
        Limits.Invalidate(_f.Cache);
    }

    private Task RunAsync() => RetentionService.RunOnceAsync(_f.Db, _f.Cache, _f.Emails, _f.Paths, Now);

    [Fact]
    public async Task OnlyExpiredWarnedUnpinnedFinishedSessionsAreDeleted_AndTheirFilesGo()
    {
        await SetDefaultRetentionAsync(30);
        User owner = await _f.AddUserAsync();
        Project project = await _f.AddProjectAsync(owner);
        DateTime old = Now.AddDays(-40), warned = Now.AddDays(-8);
        Session expiredReady = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, old, replay: [9, 9], warnedAtUtc: warned);
        Session expiredFailed = await _f.AddSessionAsync(project.Id, SessionStatus.Failed, old, warnedAtUtc: warned);
        Session pinned = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, old, pinned: true, warnedAtUtc: warned);
        Session recent = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-10), warnedAtUtc: warned);
        Session stillRecording = await _f.AddSessionAsync(project.Id, SessionStatus.Recording, old, warnedAtUtc: warned);
        Session queued = await _f.AddSessionAsync(project.Id, SessionStatus.Queued, old, warnedAtUtc: warned);

        await RunAsync();

        Assert.False(await _f.Db.Sessions.AnyAsync(s => s.Id == expiredReady.Id));
        Assert.False(await _f.Db.Sessions.AnyAsync(s => s.Id == expiredFailed.Id));
        Assert.False(Directory.Exists(_f.SessionDirFull(expiredReady)));
        foreach (Session kept in new[] { pinned, recent, stillRecording, queued })
        {
            Assert.True(await _f.Db.Sessions.AnyAsync(s => s.Id == kept.Id));
            Assert.True(Directory.Exists(_f.SessionDirFull(kept)));
        }

        // Audited, once per deleted session, with no acting user (the system did it).
        List<AuditEvent> audits = await _f.Db.AuditEvents.Where(e => e.Action == AuditLog.SessionRetentionDelete).ToListAsync();
        Assert.Equal(2, audits.Count);
        Assert.All(audits, a => Assert.Null(a.UserId));
        Assert.Contains(audits, a => a.Target == expiredReady.Id.ToString());
    }

    [Fact]
    public async Task OneWarningEmailPerOwner_AboutSessionsDueWithinAWeek_SentOnce()
    {
        await SetDefaultRetentionAsync(30);
        User owner = await _f.AddUserAsync();
        User other = await _f.AddUserAsync("other@example.com");
        Project project = await _f.AddProjectAsync(owner);
        Project otherProject = await _f.AddProjectAsync(other, "Other");
        Session dueSoonA = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-27));
        Session dueSoonB = await _f.AddSessionAsync(project.Id, SessionStatus.Failed, Now.AddDays(-25));
        Session farAway = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-5));
        Session pinnedSoon = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-28), pinned: true);
        await _f.AddSessionAsync(otherProject.Id, SessionStatus.Ready, Now.AddDays(-2));

        await RunAsync();

        EmailMessage email = Assert.Single(TestEmails.Drain(_f.Emails));
        Assert.Equal(owner.Email, email.To);
        Assert.Contains("2 of your recorded sessions", email.TextBody);
        Assert.Contains("30 days", email.TextBody);
        Assert.NotNull((await _f.Db.Sessions.FindAsync(dueSoonA.Id))!.RetentionWarnedAtUtc);
        Assert.NotNull((await _f.Db.Sessions.FindAsync(dueSoonB.Id))!.RetentionWarnedAtUtc);
        Assert.Null((await _f.Db.Sessions.FindAsync(farAway.Id))!.RetentionWarnedAtUtc);
        Assert.Null((await _f.Db.Sessions.FindAsync(pinnedSoon.Id))!.RetentionWarnedAtUtc);

        // The same sessions are not announced again.
        await RunAsync();
        Assert.Empty(TestEmails.Drain(_f.Emails));
        Assert.Equal(4, await _f.Db.Sessions.CountAsync(s => s.ProjectId == project.Id));
    }

    [Fact]
    public async Task AnExpiredSessionThatWasNeverWarned_IsWarnedFirst_AndDeletedOnlyAfterTheNotice()
    {
        await SetDefaultRetentionAsync(30);
        User owner = await _f.AddUserAsync();
        Project project = await _f.AddProjectAsync(owner);
        Session session = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-90));

        await RunAsync();

        // Lowering retention (or switching it on) must not delete anything the owner has not been told about.
        Assert.True(await _f.Db.Sessions.AnyAsync(s => s.Id == session.Id));
        EmailMessage email = Assert.Single(TestEmails.Drain(_f.Emails));
        Assert.Contains("1 of your recorded sessions is", email.TextBody);

        await RetentionService.RunOnceAsync(_f.Db, _f.Cache, _f.Emails, _f.Paths, Now.AddDays(2));
        Assert.True(await _f.Db.Sessions.AnyAsync(s => s.Id == session.Id));

        await RetentionService.RunOnceAsync(_f.Db, _f.Cache, _f.Emails, _f.Paths, Now.AddDays(6));
        Assert.False(await _f.Db.Sessions.AnyAsync(s => s.Id == session.Id));
        Assert.Empty(TestEmails.Drain(_f.Emails));
    }

    [Fact]
    public async Task RetentionIsOffByDefault_AndAnAccountOverrideAppliesToThatAccountOnly()
    {
        User owner = await _f.AddUserAsync();
        User other = await _f.AddUserAsync("other@example.com");
        Project project = await _f.AddProjectAsync(owner);
        Project otherProject = await _f.AddProjectAsync(other, "Other");
        Session ownerOld = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now.AddDays(-400), warnedAtUtc: Now.AddDays(-10));
        Session otherOld = await _f.AddSessionAsync(otherProject.Id, SessionStatus.Ready, Now.AddDays(-400), warnedAtUtc: Now.AddDays(-10));

        Assert.Equal(0, (await Limits.ForUserAsync(_f.Db, _f.Cache, owner.Id)).RetentionDays);
        await RunAsync();
        Assert.Equal(2, await _f.Db.Sessions.CountAsync());

        _f.Db.UserLimits.Add(new UserLimits { UserId = owner.Id, RetentionDays = 90 });
        await _f.Db.SaveChangesAsync();
        Limits.Invalidate(_f.Cache);
        await RunAsync();

        Assert.False(await _f.Db.Sessions.AnyAsync(s => s.Id == ownerOld.Id));
        Assert.True(await _f.Db.Sessions.AnyAsync(s => s.Id == otherOld.Id));
    }

    [Fact]
    public async Task AdminSettingsAndLimits_CarryRetentionDays()
    {
        User admin = await _f.AddUserAsync(Phase6Fixture.AdminEmail, "admin-password-1", admin: true);
        User user = await _f.AddUserAsync();

        var limits = await HttpResultTestHelpers.ExecuteAsync(await AdminEndpoints.SetLimitsAsync(
            user.Id,
            new SetLimitsRequest(null, null, null, null, null, null, null, null, null, 14, "short-lived"),
            TestPrincipal.For(admin.Id), _f.Db, _f.Cache));
        Assert.Equal(200, limits.StatusCode);
        Assert.Contains("\"retentionDays\":{\"default\":0,\"override\":14,\"effective\":14}", limits.Body);
        Assert.Equal(14, (await Limits.ForUserAsync(_f.Db, _f.Cache, user.Id)).RetentionDays);

        var settings = await HttpResultTestHelpers.ExecuteAsync(await AdminEndpoints.UpdateSettingsAsync(
            new UpdateSettingsRequest("admin-password-1", null, null, null, null, null, null, null, null, null, null, 60, null),
            _f.Http(), TestPrincipal.For(admin.Id), _f.Db, _f.Cache, _f.Config, _f.Throttle));
        Assert.Equal(200, settings.StatusCode);
        Assert.Contains("\"retentionDays\":60", settings.Body);
        Assert.Equal(60, (await Limits.ForUserAsync(_f.Db, _f.Cache, (await _f.AddUserAsync("third@example.com")).Id)).RetentionDays);
        Assert.Equal(14, (await Limits.ForUserAsync(_f.Db, _f.Cache, user.Id)).RetentionDays);

        Assert.Equal(400, await Phase6Fixture.StatusAsync(await AdminEndpoints.SetLimitsAsync(
            user.Id, new SetLimitsRequest(null, null, null, null, null, null, null, null, null, -1, null), TestPrincipal.For(admin.Id), _f.Db, _f.Cache)));
    }

    [Fact]
    public async Task SessionDtos_ExposePinnedAndDeleteAfter_NullWhenKeptForever()
    {
        await SetDefaultRetentionAsync(30);
        User owner = await _f.AddUserAsync();
        Project project = await _f.AddProjectAsync(owner);
        Session ready = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, DateTime.UtcNow.AddDays(-3));
        Session recording = await _f.AddSessionAsync(project.Id, SessionStatus.Recording, DateTime.UtcNow);

        var list = JsonSerializer.Deserialize<List<SessionSummaryResponse>>(
            (await HttpResultTestHelpers.ExecuteAsync(await SessionEndpoints.ListAsync(
                project.Id, "scene1", null, null, TestPrincipal.For(owner.Id), _f.Db, _f.Cache))).Body, Web)!;
        SessionSummaryResponse listed = list.Single(s => s.Id == ready.Id);
        Assert.False(listed.Pinned);
        Assert.Equal(ready.CreatedAtUtc.AddDays(30), listed.DeleteAfterUtc);
        Assert.Null(list.Single(s => s.Id == recording.Id).DeleteAfterUtc); // still recording: never deleted

        // Keeping the session clears its deletion date, in the pin answer and in the detail.
        var pin = JsonSerializer.Deserialize<PinResponse>(
            (await HttpResultTestHelpers.ExecuteAsync(await SessionEndpoints.SetPinAsync(
                ready.Id.ToString(), new PinRequest(true), TestPrincipal.For(owner.Id), _f.Db, _f.Cache))).Body, Web)!;
        Assert.True(pin.Pinned);
        Assert.Null(pin.DeleteAfterUtc);
        var detail = JsonSerializer.Deserialize<SessionDetailResponse>(
            (await HttpResultTestHelpers.ExecuteAsync(await SessionEndpoints.GetAsync(ready.Id.ToString(), TestPrincipal.For(owner.Id), _f.Db, _f.Cache))).Body, Web)!;
        Assert.True(detail.Pinned);
        Assert.Null(detail.DeleteAfterUtc);
        Assert.Contains(await _f.Db.AuditEvents.ToListAsync(), e => e.Action == AuditLog.SessionPin && e.UserId == owner.Id);

        // Unpinned again, with retention off: nothing to announce.
        await SetDefaultRetentionAsync(0);
        var unpinned = JsonSerializer.Deserialize<PinResponse>(
            (await HttpResultTestHelpers.ExecuteAsync(await SessionEndpoints.SetPinAsync(
                ready.Id.ToString(), new PinRequest(false), TestPrincipal.For(owner.Id), _f.Db, _f.Cache))).Body, Web)!;
        Assert.False(unpinned.Pinned);
        Assert.Null(unpinned.DeleteAfterUtc);
    }

    [Fact]
    public async Task OnlyTheOwnerCanPin()
    {
        User owner = await _f.AddUserAsync();
        Project project = await _f.AddProjectAsync(owner);
        Session session = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, Now);

        Assert.Equal(404, await Phase6Fixture.StatusAsync(await SessionEndpoints.SetPinAsync(
            session.Id.ToString(), new PinRequest(true), TestPrincipal.For(Guid.NewGuid()), _f.Db, _f.Cache)));
        Assert.False((await _f.Db.Sessions.FindAsync(session.Id))!.Pinned);
    }
}
