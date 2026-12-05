using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Account;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Sessions;

namespace MoodyBlues.Backend.Tests;

/// <summary>Account self-service: password, email, sign out everywhere, export, deletion, and the account summary.</summary>
public class AccountTests : IDisposable
{
    private const string Password = "owner-password-1";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private readonly Phase6Fixture _f = new();

    public void Dispose() => _f.Dispose();

    private static string SetCookies(HttpResponse response) => string.Join("\n", response.Headers.SetCookie.ToArray());

    private Task<IResult> ChangePasswordAsync(User user, string current, string next, HttpContext? http = null) =>
        AccountEndpoints.ChangePasswordAsync(
            new ChangePasswordRequest(current, next), http ?? _f.Http(), TestPrincipal.For(user.Id), _f.Db, _f.Cache, _f.Jwt, _f.Config, _f.Throttle, _f.Emails);

    [Fact]
    public async Task Get_ReturnsTheAccountWithUsageAndLimits()
    {
        User user = await _f.AddUserAsync();
        user.TermsAcceptedAtUtc = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        await _f.AddProjectAsync(user);
        await _f.Db.SaveChangesAsync();

        var (status, body) = await HttpResultTestHelpers.ExecuteAsync(await AccountEndpoints.GetAsync(TestPrincipal.For(user.Id), _f.Db, _f.Cache));

        Assert.Equal(200, status);
        var account = JsonSerializer.Deserialize<AccountResponse>(body, Web)!;
        Assert.Equal(user.Email, account.Email);
        Assert.Equal(user.TermsAcceptedAtUtc, account.TermsAcceptedAtUtc);
        Assert.Equal(1, account.Usage.Projects);
        Assert.Equal(new AppSettings().StorageBytes, account.Limits.StorageBytes);
        Assert.Equal(0, account.Limits.RetentionDays);
        Assert.Equal(401, await Phase6Fixture.StatusAsync(await AccountEndpoints.GetAsync(TestPrincipal.For(Guid.NewGuid()), _f.Db, _f.Cache)));
    }

    [Fact]
    public async Task ChangePassword_NeedsTheCurrentPassword_AndAValidNewOne()
    {
        User user = await _f.AddUserAsync();
        string hash = user.PasswordHash;

        Assert.Equal(403, await Phase6Fixture.StatusAsync(await ChangePasswordAsync(user, "not-my-password", "brand-new-password")));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await ChangePasswordAsync(user, Password, "short")));

        Assert.Equal(hash, (await _f.Db.Users.FindAsync(user.Id))!.PasswordHash);
        Assert.Empty(TestEmails.Drain(_f.Emails));
        Assert.Empty(_f.Db.AuditEvents);
    }

    [Fact]
    public async Task ChangePassword_SignsEveryOtherDeviceOut_KeepsThisOne_AndEmailsANotice()
    {
        User user = await _f.AddUserAsync();
        Guid oldStamp = user.SecurityStamp;
        RefreshTokens.Issued otherDevice = await RefreshTokens.IssueAsync(_f.Db, _f.Config, user.Id);
        RefreshTokens.Issued thisBrowser = await RefreshTokens.IssueAsync(_f.Db, _f.Config, user.Id);

        DefaultHttpContext http = _f.Http();
        var result = await HttpResultTestHelpers.ExecuteAsync(await ChangePasswordAsync(user, Password, "brand-new-password", http));

        Assert.Equal(200, result.StatusCode);
        User stored = (await _f.Db.Users.FindAsync(user.Id))!;
        Assert.True(PasswordHasher.Verify("brand-new-password", stored.PasswordHash));
        Assert.False(PasswordHasher.Verify(Password, stored.PasswordHash));

        // Every access token issued before is dead; every earlier refresh token is revoked; this browser got a fresh pair.
        Assert.NotEqual(oldStamp, stored.SecurityStamp);
        Assert.False(await SecurityStamps.IsCurrentAsync(_f.Db, _f.Cache, TestPrincipal.For(user.Id, stamp: oldStamp)));
        Assert.True(await SecurityStamps.IsCurrentAsync(_f.Db, _f.Cache, TestPrincipal.For(user.Id, stamp: stored.SecurityStamp)));
        Assert.Null(await RefreshTokens.RotateAsync(_f.Db, _f.Config, otherDevice.Token));
        Assert.Null(await RefreshTokens.RotateAsync(_f.Db, _f.Config, thisBrowser.Token));
        string cookies = SetCookies(http.Response);
        Assert.Contains($"{AuthCookies.AccessCookie}=", cookies);
        Assert.Contains($"{AuthCookies.RefreshCookie}=", cookies);
        Assert.Single(_f.Db.RefreshTokens, t => t.RevokedAtUtc == null);

        EmailMessage notice = Assert.Single(TestEmails.Drain(_f.Emails));
        Assert.Equal(user.Email, notice.To);
        Assert.Contains("password", notice.Subject, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(await _f.Db.AuditEvents.ToListAsync(), e => e.Action == AuditLog.AccountPasswordChange && e.UserId == user.Id);
    }

    [Fact]
    public async Task ChangeEmail_SendsACodeToTheNewAddress_ThenSwitchesAndNoticesTheOldOne()
    {
        User user = await _f.AddUserAsync();
        Guid oldStamp = user.SecurityStamp;

        var request = await HttpResultTestHelpers.ExecuteAsync(await AccountEndpoints.RequestEmailChangeAsync(
            new ChangeEmailRequest("New@Example.com", Password), _f.Http(), TestPrincipal.For(user.Id), _f.Db, _f.Config, _f.Throttle, _f.Emails, new AccountExistsThrottle()));
        Assert.Equal(202, request.StatusCode);
        EmailMessage codeMail = Assert.Single(TestEmails.Drain(_f.Emails));
        Assert.Equal("new@example.com", codeMail.To);
        string code = System.Text.RegularExpressions.Regex.Match(codeMail.TextBody, @"\b\d{8}\b").Value;
        Assert.Equal(user.Email, (await _f.Db.Users.FindAsync(user.Id))!.Email); // nothing changes until the code is entered

        Assert.Equal(400, await Phase6Fixture.StatusAsync(await AccountEndpoints.VerifyEmailChangeAsync(
            new VerifyEmailChangeRequest("new@example.com", "00000000"), _f.Http(), TestPrincipal.For(user.Id), _f.Db, _f.Cache, _f.Jwt, _f.Config, _f.Emails)));

        DefaultHttpContext http = _f.Http();
        var verified = await HttpResultTestHelpers.ExecuteAsync(await AccountEndpoints.VerifyEmailChangeAsync(
            new VerifyEmailChangeRequest("new@example.com", code), http, TestPrincipal.For(user.Id), _f.Db, _f.Cache, _f.Jwt, _f.Config, _f.Emails));

        Assert.Equal(200, verified.StatusCode);
        Assert.Contains("new@example.com", verified.Body);
        User stored = (await _f.Db.Users.FindAsync(user.Id))!;
        Assert.Equal("new@example.com", stored.Email);
        Assert.NotEqual(oldStamp, stored.SecurityStamp);
        Assert.Contains($"{AuthCookies.AccessCookie}=", SetCookies(http.Response));
        EmailMessage notice = Assert.Single(TestEmails.Drain(_f.Emails));
        Assert.Equal("owner@example.com", notice.To); // the OLD address
        Assert.Contains("new@example.com", notice.TextBody);
        Assert.Contains(await _f.Db.AuditEvents.ToListAsync(), e => e.Action == AuditLog.AccountEmailChange && e.Detail.Contains("owner@example.com -> new@example.com"));

        // The code worked once.
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await AccountEndpoints.VerifyEmailChangeAsync(
            new VerifyEmailChangeRequest("new@example.com", code), _f.Http(), TestPrincipal.For(user.Id), _f.Db, _f.Cache, _f.Jwt, _f.Config, _f.Emails)));
    }

    [Fact]
    public async Task ChangeEmail_RefusesAWrongPassword_ASameAddress_AndSaysNothingAboutTakenAddresses()
    {
        User user = await _f.AddUserAsync();
        await _f.AddUserAsync("taken@example.com");
        var throttle = new AccountExistsThrottle();

        Task<IResult> Ask(string email, string password) => AccountEndpoints.RequestEmailChangeAsync(
            new ChangeEmailRequest(email, password), _f.Http(), TestPrincipal.For(user.Id), _f.Db, _f.Config, _f.Throttle, _f.Emails, throttle);

        Assert.Equal(403, await Phase6Fixture.StatusAsync(await Ask("new@example.com", "wrong-password-1")));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await Ask(user.Email, Password)));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await Ask("not-an-email", Password)));
        Assert.Empty(TestEmails.Drain(_f.Emails));

        // A taken address answers exactly like a free one, but the code never goes out; the owner of that address is told instead.
        Assert.Equal(202, await Phase6Fixture.StatusAsync(await Ask("taken@example.com", Password)));
        EmailMessage mail = Assert.Single(TestEmails.Drain(_f.Emails));
        Assert.Equal("taken@example.com", mail.To);
        Assert.DoesNotContain(await _f.Db.EmailCodes.ToListAsync(), c => c.Purpose == EmailCodePurpose.ChangeEmail);
    }

    [Fact]
    public async Task TheAdminAccount_CannotChangeItsEmailOrDeleteItself()
    {
        User admin = await _f.AddUserAsync(Phase6Fixture.AdminEmail, Password, admin: true);

        var change = await HttpResultTestHelpers.ExecuteAsync(await AccountEndpoints.RequestEmailChangeAsync(
            new ChangeEmailRequest("other@example.com", Password), _f.Http(), TestPrincipal.For(admin.Id), _f.Db, _f.Config, _f.Throttle, _f.Emails, new AccountExistsThrottle()));
        Assert.Equal(409, change.StatusCode);
        Assert.Contains("MOODYBLUES_ADMIN_EMAIL", change.Body);
        Assert.Equal(409, await Phase6Fixture.StatusAsync(await AccountEndpoints.VerifyEmailChangeAsync(
            new VerifyEmailChangeRequest("other@example.com", "12345678"), _f.Http(), TestPrincipal.For(admin.Id), _f.Db, _f.Cache, _f.Jwt, _f.Config, _f.Emails)));

        Assert.Equal(409, await Phase6Fixture.StatusAsync(await AccountEndpoints.DeleteAsync(
            new DeleteAccountRequest(Password, admin.Email), _f.Http(), TestPrincipal.For(admin.Id), _f.Db, _f.Cache, _f.Paths, new ActiveConnections(), _f.Config, _f.Throttle)));
        Assert.True(await _f.Db.Users.AnyAsync(u => u.Id == admin.Id));
        Assert.Empty(TestEmails.Drain(_f.Emails));
    }

    [Fact]
    public async Task SignOutEverywhere_RevokesRefreshTokens_KillsAccessTokens_AndClearsCookies()
    {
        User user = await _f.AddUserAsync();
        Guid stamp = user.SecurityStamp;
        RefreshTokens.Issued a = await RefreshTokens.IssueAsync(_f.Db, _f.Config, user.Id);
        RefreshTokens.Issued b = await RefreshTokens.IssueAsync(_f.Db, _f.Config, user.Id);
        Assert.True(await SecurityStamps.IsCurrentAsync(_f.Db, _f.Cache, TestPrincipal.For(user.Id, stamp: stamp)));

        DefaultHttpContext http = _f.Http();
        Assert.Equal(204, await Phase6Fixture.StatusAsync(await AccountEndpoints.SignOutEverywhereAsync(http, TestPrincipal.For(user.Id), _f.Db, _f.Cache, _f.Config)));

        Assert.False(await SecurityStamps.IsCurrentAsync(_f.Db, _f.Cache, TestPrincipal.For(user.Id, stamp: stamp)));
        Assert.Null(await RefreshTokens.RotateAsync(_f.Db, _f.Config, a.Token));
        Assert.Null(await RefreshTokens.RotateAsync(_f.Db, _f.Config, b.Token));
        Assert.All(_f.Db.RefreshTokens, t => Assert.NotNull(t.RevokedAtUtc));
        string cookies = SetCookies(http.Response);
        Assert.Contains($"{AuthCookies.AccessCookie}=;", cookies);
        Assert.Contains($"{AuthCookies.RefreshCookie}=;", cookies);
        Assert.Contains(await _f.Db.AuditEvents.ToListAsync(), e => e.Action == AuditLog.AccountSignOutEverywhere && e.UserId == user.Id);
    }

    [Fact]
    public async Task Export_IsAZipWithAccountJson_TheOptimizedSceneFiles_AndTheReplays()
    {
        User owner = await _f.AddUserAsync();
        User stranger = await _f.AddUserAsync("stranger@example.com");
        Project project = await _f.AddProjectAsync(owner, "My Game");
        Project strangerProject = await _f.AddProjectAsync(stranger, "Not Mine");
        byte[] optimized = Enumerable.Range(0, 3000).Select(i => (byte)(i % 11)).ToArray();
        byte[] replay = Enumerable.Range(0, 2000).Select(i => (byte)(i % 5)).ToArray();
        string hash = new('a', 64);
        await _f.AddRevisionAsync(project.Id, "scene1", hash, 1, optimized);
        await _f.AddRevisionAsync(strangerProject.Id, "scene1", hash, 1, [7, 7, 7]);
        Session ready = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, DateTime.UtcNow, replay: replay, pinned: true);
        Session failed = await _f.AddSessionAsync(project.Id, SessionStatus.Failed, DateTime.UtcNow);
        ready.IsPublic = true;
        ready.ShareToken = ShareTokens.Create();
        await _f.Db.SaveChangesAsync();

        DefaultHttpContext http = _f.Http();
        IResult result = await AccountEndpoints.ExportAsync(http, TestPrincipal.For(owner.Id), _f.Db, _f.Paths);
        byte[] bytes = await Phase6Fixture.BodyBytesAsync(result, http);

        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        string p = project.Id.ToString("N");
        Assert.Equal(
            new[] { "account.json", $"projects/{p}/scenes/scene1/v1.glb", $"projects/{p}/sessions/{ready.Id:N}.mbr" }.Order(),
            zip.Entries.Select(e => e.FullName).Order());

        byte[] ReadEntry(string name)
        {
            using Stream s = zip.GetEntry(name)!.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        Assert.Equal(optimized, ReadEntry($"projects/{p}/scenes/scene1/v1.glb")); // decoded: usable on its own
        Assert.Equal(replay, ReadEntry($"projects/{p}/sessions/{ready.Id:N}.mbr"));

        string json = System.Text.Encoding.UTF8.GetString(ReadEntry("account.json"));
        using JsonDocument doc = JsonDocument.Parse(json);
        Assert.Equal("owner@example.com", doc.RootElement.GetProperty("account").GetProperty("email").GetString());
        JsonElement exportedProject = Assert.Single(doc.RootElement.GetProperty("projects").EnumerateArray());
        Assert.Equal("My Game", exportedProject.GetProperty("name").GetString());
        Assert.Single(exportedProject.GetProperty("scenes").EnumerateArray());
        Assert.Equal(2, exportedProject.GetProperty("sessions").GetArrayLength());
        Assert.Contains(failed.Id.ToString(), json);
        Assert.True(exportedProject.GetProperty("sessions").EnumerateArray().Single(s => s.GetProperty("id").GetString() == ready.Id.ToString()).GetProperty("pinned").GetBoolean());
        // Nothing of another account, and no secret: no share token, no project keys.
        Assert.DoesNotContain("Not Mine", json);
        Assert.DoesNotContain(ready.ShareToken!, json);
        Assert.DoesNotContain(project.RecordKeyHash, json);
        Assert.Contains(await _f.Db.AuditEvents.ToListAsync(), e => e.Action == AuditLog.AccountExport && e.UserId == owner.Id);
        Assert.Equal("application/zip", ((Microsoft.AspNetCore.Http.HttpResults.FileStreamHttpResult)result).ContentType);
    }

    [Fact]
    public async Task Export_OfAnEmptyAccount_IsAZipWithOnlyAccountJson()
    {
        User owner = await _f.AddUserAsync();
        DefaultHttpContext http = _f.Http();

        byte[] bytes = await Phase6Fixture.BodyBytesAsync(await AccountEndpoints.ExportAsync(http, TestPrincipal.For(owner.Id), _f.Db, _f.Paths), http);

        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        Assert.Equal("account.json", Assert.Single(zip.Entries).FullName);
    }

    [Fact]
    public async Task DeleteAccount_NeedsPasswordAndTypedEmail_RemovesRowsAndFiles_EndsShareLinks_ClearsCookies_AndAudits()
    {
        User owner = await _f.AddUserAsync();
        Project project = await _f.AddProjectAsync(owner);
        string hash = new('a', 64);
        await _f.AddRevisionAsync(project.Id, "scene1", hash, 1, [1, 2, 3, 4]);
        Session session = await _f.AddSessionAsync(project.Id, SessionStatus.Ready, DateTime.UtcNow, replay: [5, 6, 7]);
        SharingResponse shared = (await HttpResultTestHelpers.ExecuteAndDeserializeAsync<SharingResponse>(
            await SessionEndpoints.SetSharingAsync(session.Id.ToString(), new SharingRequest(true), TestPrincipal.For(owner.Id), _f.Db)))!;
        Assert.Equal(200, (await HttpResultTestHelpers.ExecuteAsync(await ShareEndpoints.GetAsync(shared.ShareToken!, _f.Db))).StatusCode);
        string sessionDir = _f.Paths.SessionFull(project.Id.ToString("N"));
        string sceneDir = _f.Paths.SceneFull(project.Id.ToString("N"));
        Assert.True(Directory.Exists(sessionDir) && Directory.Exists(sceneDir));
        RefreshTokens.Issued token = await RefreshTokens.IssueAsync(_f.Db, _f.Config, owner.Id);
        var connections = new ActiveConnections();

        Task<IResult> Delete(string password, string confirm, HttpContext? http = null) => AccountEndpoints.DeleteAsync(
            new DeleteAccountRequest(password, confirm), http ?? _f.Http(), TestPrincipal.For(owner.Id), _f.Db, _f.Cache, _f.Paths, connections, _f.Config, _f.Throttle);

        Assert.Equal(403, await Phase6Fixture.StatusAsync(await Delete("wrong-password-1", owner.Email)));
        Assert.Equal(400, await Phase6Fixture.StatusAsync(await Delete(Password, "someone-else@example.com")));
        Assert.True(await _f.Db.Users.AnyAsync(u => u.Id == owner.Id));

        DefaultHttpContext http = _f.Http();
        var deleted = await HttpResultTestHelpers.ExecuteAsync(await Delete(Password, "OWNER@example.com", http));

        Assert.Equal(200, deleted.StatusCode);
        Assert.False(await _f.Db.Users.AnyAsync());
        Assert.Empty(_f.Db.Projects);
        Assert.Empty(_f.Db.Scenes);
        Assert.Empty(_f.Db.SceneRevisions);
        Assert.Empty(_f.Db.Sessions);
        Assert.Empty(_f.Db.RefreshTokens);
        Assert.False(Directory.Exists(sessionDir));
        Assert.False(Directory.Exists(sceneDir));
        // The share link stopped working with the session; the refresh token is gone.
        Assert.Equal(404, (await HttpResultTestHelpers.ExecuteAsync(await ShareEndpoints.GetAsync(shared.ShareToken!, _f.Db))).StatusCode);
        Assert.Null(await RefreshTokens.RotateAsync(_f.Db, _f.Config, token.Token));
        Assert.Contains($"{AuthCookies.AccessCookie}=;", SetCookies(http.Response));
        AuditEvent audit = Assert.Single(_f.Db.AuditEvents, e => e.Action == AuditLog.AccountDelete);
        Assert.Equal(owner.Id, audit.UserId);
        Assert.Equal(owner.Id.ToString(), audit.Target);
        Assert.DoesNotContain(_f.Db.AuditEvents, e => e.Action == AuditLog.AdminUserDelete);
    }
}
