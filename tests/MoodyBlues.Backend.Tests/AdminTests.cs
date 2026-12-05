using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using MoodyBlues.Backend.Admin;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Sessions;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Tests;

/// <summary>The admin account, its two-step sign-in, the admin API, suspension, and the audit trail.</summary>
public class AdminTests : IDisposable
{
    private const string AdminEmail = "admin@example.com";
    private const string AdminPassword = "admin-password-1";

    private static readonly ServerConfig Config = new() { JwtSecret = "test-secret-at-least-32-bytes-long!!", AdminEmail = AdminEmail, AdminPassword = AdminPassword };
    private static JwtTokenService Jwt => new(Config);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mb-admin-tests-" + Guid.NewGuid().ToString("N"));
    private readonly IMemoryCache _cache = TestCaches.Fresh();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static DefaultHttpContext Request(string ip = "203.0.113.9")
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
        return context;
    }

    private static string SetCookies(HttpResponse response) => string.Join("\n", response.Headers.SetCookie.ToArray());

    private static async Task<(MoodyBluesDbContext Db, User Admin)> NewAdminDbAsync()
    {
        MoodyBluesDbContext db = TestDbContextFactory.Create(registrationOpen: false);
        await AdminBootstrap.ApplyAsync(db, Config);
        return (db, await db.Users.SingleAsync(u => u.Email == AdminEmail));
    }

    private static async Task<User> AddUserAsync(MoodyBluesDbContext db, string email = "user@example.com", string password = "user-password-1")
    {
        var user = new User { Id = Guid.NewGuid(), Email = email, PasswordHash = PasswordHasher.Hash(password), CreatedAtUtc = DateTime.UtcNow };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private static async Task<int> StatusAsync(IResult result) => (await HttpResultTestHelpers.ExecuteAsync(result)).StatusCode;

    // ---- bootstrap ----------------------------------------------------------------------------

    [Fact]
    public async Task Bootstrap_CreatesTheAdmin_DemotesEveryoneElse_AndOpensNoRegistration()
    {
        using MoodyBluesDbContext db = TestDbContextFactory.Create(registrationOpen: false);
        User old = await AddUserAsync(db, "old-admin@example.com");
        old.Role = UserRole.Admin;
        Guid stampBefore = old.SecurityStamp;
        await db.SaveChangesAsync();

        await AdminBootstrap.ApplyAsync(db, Config);

        User admin = await db.Users.SingleAsync(u => u.Email == AdminEmail);
        Assert.Equal(UserRole.Admin, admin.Role);
        Assert.True(PasswordHasher.Verify(AdminPassword, admin.PasswordHash));
        User demoted = await db.Users.SingleAsync(u => u.Email == "old-admin@example.com");
        Assert.Equal(UserRole.User, demoted.Role);
        Assert.NotEqual(stampBefore, demoted.SecurityStamp);
        Assert.False((await db.AppSettings.SingleAsync()).RegistrationOpen);

        // Existing account with the configured email becomes the admin without a password being needed.
        demoted.Email = "someone@example.com";
        admin.Role = UserRole.User;
        await db.SaveChangesAsync();
        await AdminBootstrap.ApplyAsync(db, new ServerConfig { AdminEmail = AdminEmail });
        Assert.Equal(UserRole.Admin, (await db.Users.SingleAsync(u => u.Email == AdminEmail)).Role);
    }

    [Fact]
    public async Task Bootstrap_RefusesToCreateTheAdminWithoutAPassword()
    {
        using MoodyBluesDbContext db = TestDbContextFactory.Create();
        await Assert.ThrowsAsync<InvalidOperationException>(() => AdminBootstrap.ApplyAsync(db, new ServerConfig { AdminEmail = AdminEmail }));
    }

    [Fact]
    public async Task Bootstrap_MixedCaseConfiguredEmail_MatchesLowercaseAccount()
    {
        var config = new ServerConfig { AdminEmail = "  Support.Moody.Blues@gmail.com ", AdminPassword = AdminPassword };
        Assert.Equal("support.moody.blues@gmail.com", config.AdminEmail);

        MoodyBluesDbContext db = TestDbContextFactory.Create(registrationOpen: false);
        await AdminBootstrap.ApplyAsync(db, config);
        User admin = await db.Users.SingleAsync();
        Assert.Equal("support.moody.blues@gmail.com", admin.Email);

        await AdminBootstrap.ApplyAsync(db, config); // second start: matches, does not create a duplicate
        Assert.Equal(1, await db.Users.CountAsync());
        Assert.Equal(UserRole.Admin, (await db.Users.SingleAsync()).Role);
    }

    [Fact]
    public async Task Bootstrap_WithoutAdminEmail_LeavesNoAdmin()
    {
        using MoodyBluesDbContext db = TestDbContextFactory.Create();
        User user = await AddUserAsync(db);
        user.Role = UserRole.Admin;
        await db.SaveChangesAsync();

        await AdminBootstrap.ApplyAsync(db, new ServerConfig());

        Assert.DoesNotContain(db.Users, u => u.Role == UserRole.Admin);
    }

    [Fact]
    public void StartupChecks_ValidateTheAdminSettings()
    {
        Assert.Throws<InvalidOperationException>(() => StartupChecks.Validate(new ServerConfig { AdminEmail = "not-an-email" }));
        Assert.Throws<InvalidOperationException>(() => StartupChecks.Validate(new ServerConfig { AdminEmail = AdminEmail, AdminPassword = "short" }));
        StartupChecks.Validate(new ServerConfig { AdminEmail = AdminEmail, AdminPassword = AdminPassword });
        StartupChecks.Validate(new ServerConfig());
    }

    // ---- admin sign-in ------------------------------------------------------------------------

    [Fact]
    public async Task AdminLogin_PasswordAlone_Gets202AndNoCookies_AndEmailsACode()
    {
        (MoodyBluesDbContext db, _) = await NewAdminDbAsync();
        using (db)
        {
            var queue = new EmailQueue();
            DefaultHttpContext context = Request();

            IResult result = await AuthEndpoints.LoginAsync(new LoginRequest(AdminEmail, AdminPassword), context, db, Jwt, Config, new LoginThrottle(), queue);
            (int status, string body) = await HttpResultTestHelpers.ExecuteAsync(result);

            Assert.Equal(202, status);
            Assert.Contains("\"otpRequired\":true", body);
            Assert.Contains($"\"email\":\"{AdminEmail}\"", body);
            Assert.Contains("\"resendAfterSeconds\":60", body);
            Assert.Empty(SetCookies(context.Response));
            Assert.Empty(db.RefreshTokens);
            Assert.Null((await db.Users.SingleAsync()).LastLoginAtUtc);
            EmailMessage email = Assert.Single(TestEmails.Drain(queue));
            Assert.Equal(AdminEmail, email.To);
            Assert.Equal(EmailCodePurpose.AdminLogin, (await db.EmailCodes.SingleAsync()).Purpose);
        }
    }

    [Fact]
    public async Task AdminLogin_WrongPassword_IsAnOrdinary401_AndSendsNoCode()
    {
        (MoodyBluesDbContext db, _) = await NewAdminDbAsync();
        using (db)
        {
            var queue = new EmailQueue();
            IResult result = await AuthEndpoints.LoginAsync(new LoginRequest(AdminEmail, "nope-nope-nope"), Request(), db, Jwt, Config, new LoginThrottle(), queue);

            Assert.Equal(401, await StatusAsync(result));
            Assert.Empty(TestEmails.Drain(queue));
        }
    }

    [Fact]
    public async Task AdminLogin_Verify_WithTheRightCode_SignsIn_AndTheCodeWorksOnce()
    {
        (MoodyBluesDbContext db, _) = await NewAdminDbAsync();
        using (db)
        {
            var queue = new EmailQueue();
            await AuthEndpoints.LoginAsync(new LoginRequest(AdminEmail, AdminPassword), Request(), db, Jwt, Config, new LoginThrottle(), queue);
            string code = TestEmails.TakeCode(queue);
            DefaultHttpContext context = Request();

            IResult result = await AuthEndpoints.LoginVerifyAsync(new LoginVerifyRequest(AdminEmail, AdminPassword, code), context, db, Jwt, Config, new LoginThrottle());
            UserResponse? user = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<UserResponse>(result);

            Assert.True(user!.IsAdmin);
            Assert.Contains($"{AuthCookies.AccessCookie}=", SetCookies(context.Response));
            Assert.NotNull((await db.Users.SingleAsync()).LastLoginAtUtc);
            Assert.Contains(db.AuditEvents, e => e.Action == AuditLog.AdminLogin);

            IResult again = await AuthEndpoints.LoginVerifyAsync(new LoginVerifyRequest(AdminEmail, AdminPassword, code), Request(), db, Jwt, Config, new LoginThrottle());
            Assert.Equal(400, await StatusAsync(again));
        }
    }

    [Fact]
    public async Task AdminLogin_Verify_WrongCode_GetsTheGenericCodeError_AndNoCookies()
    {
        (MoodyBluesDbContext db, _) = await NewAdminDbAsync();
        using (db)
        {
            var queue = new EmailQueue();
            await AuthEndpoints.LoginAsync(new LoginRequest(AdminEmail, AdminPassword), Request(), db, Jwt, Config, new LoginThrottle(), queue);
            string code = TestEmails.TakeCode(queue);
            string wrong = code == "00000000" ? "11111111" : "00000000";
            DefaultHttpContext context = Request();

            IResult result = await AuthEndpoints.LoginVerifyAsync(new LoginVerifyRequest(AdminEmail, AdminPassword, wrong), context, db, Jwt, Config, new LoginThrottle());
            (int status, string body) = await HttpResultTestHelpers.ExecuteAsync(result);

            Assert.Equal(400, status);
            Assert.Contains(AuthEndpoints.WrongCodeMessage, body);
            Assert.Empty(SetCookies(context.Response));
        }
    }

    [Fact]
    public async Task AdminLogin_Verify_ChecksThePasswordToo_AndOrdinaryUsersCannotUseIt()
    {
        (MoodyBluesDbContext db, _) = await NewAdminDbAsync();
        using (db)
        {
            var queue = new EmailQueue();
            await AuthEndpoints.LoginAsync(new LoginRequest(AdminEmail, AdminPassword), Request(), db, Jwt, Config, new LoginThrottle(), queue);
            string code = TestEmails.TakeCode(queue);
            await AddUserAsync(db);

            Assert.Equal(401, await StatusAsync(await AuthEndpoints.LoginVerifyAsync(new LoginVerifyRequest(AdminEmail, "wrong-password", code), Request(), db, Jwt, Config, new LoginThrottle())));
            Assert.Equal(401, await StatusAsync(await AuthEndpoints.LoginVerifyAsync(new LoginVerifyRequest("user@example.com", "user-password-1", code), Request(), db, Jwt, Config, new LoginThrottle())));
            Assert.Empty(db.RefreshTokens);
        }
    }

    [Fact]
    public async Task AdminPasswordReset_ChangesThePassword_ButDoesNotSignIn()
    {
        (MoodyBluesDbContext db, _) = await NewAdminDbAsync();
        using (db)
        {
            var queue = new EmailQueue();
            await AuthEndpoints.ForgotPasswordAsync(new ForgotPasswordRequest(AdminEmail), db, queue, Config);
            string code = TestEmails.TakeCode(queue);
            HttpResponse response = Request().Response;

            IResult result = await AuthEndpoints.ResetPasswordAsync(new ResetPasswordRequest(AdminEmail, code, "brand-new-pass-1"), response, db, Jwt, Config, _cache);
            (int status, string body) = await HttpResultTestHelpers.ExecuteAsync(result);

            Assert.Equal(200, status);
            Assert.Contains("\"signInRequired\":true", body);
            Assert.Empty(SetCookies(response));
            Assert.True(PasswordHasher.Verify("brand-new-pass-1", (await db.Users.SingleAsync()).PasswordHash));
        }
    }

    [Fact]
    public async Task Me_ReportsIsAdminFromTheDatabase()
    {
        (MoodyBluesDbContext db, User admin) = await NewAdminDbAsync();
        using (db)
        {
            User user = await AddUserAsync(db);
            Assert.Contains("\"isAdmin\":true", (await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.MeAsync(TestPrincipal.For(admin.Id, AdminEmail), db))).Body);
            Assert.Contains("\"isAdmin\":false", (await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.MeAsync(TestPrincipal.For(user.Id), db))).Body);
        }
    }

    // ---- authorization ------------------------------------------------------------------------

    private static ServiceProvider AuthServices(MoodyBluesDbContext db) => new ServiceCollection()
        .AddLogging()
        .AddAuthorization(options => options.AddPolicy(AdminAccess.Policy, p => p.RequireAuthenticatedUser().AddRequirements(new AdminRequirement())))
        .AddSingleton(db)
        .AddSingleton<IAuthorizationHandler, AdminAuthorizationHandler>()
        .BuildServiceProvider();

    [Fact]
    public async Task AdminPolicy_AllowsOnlyAnAdminWhoIsAdminInTheDatabaseRightNow()
    {
        (MoodyBluesDbContext db, User admin) = await NewAdminDbAsync();
        using (db)
        {
            User user = await AddUserAsync(db);
            using ServiceProvider services = AuthServices(db);
            var auth = services.GetRequiredService<IAuthorizationService>();

            Assert.True((await auth.AuthorizeAsync(TestPrincipal.For(admin.Id, AdminEmail), null, AdminAccess.Policy)).Succeeded);
            Assert.False((await auth.AuthorizeAsync(TestPrincipal.For(user.Id), null, AdminAccess.Policy)).Succeeded);

            // A token minted while the account was admin does not outlive the role: the claim is not trusted.
            var staleClaims = TestPrincipal.For(user.Id);
            ((System.Security.Claims.ClaimsIdentity)staleClaims.Identity!).AddClaim(new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Admin"));
            Assert.False((await auth.AuthorizeAsync(staleClaims, null, AdminAccess.Policy)).Succeeded);

            admin.SuspendedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
            Assert.False((await auth.AuthorizeAsync(TestPrincipal.For(admin.Id, AdminEmail), null, AdminAccess.Policy)).Succeeded);
        }
    }

    [Fact]
    public void EveryAdminRoute_RequiresTheAdminPolicy_AndTheAdminRateLimit()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Services.AddDbContext<MoodyBluesDbContext>(o => o.UseInMemoryDatabase("routes"));
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton(Config);
        builder.Services.AddSingleton<ActiveConnections>();
        builder.Services.AddSingleton<EmailQueue>();
        builder.Services.AddSingleton<LoginThrottle>();
        builder.Services.AddSingleton<StoragePaths>();
        builder.Services.AddSingleton<CompileWorkSignal>();
        builder.Services.AddSingleton<SceneWorkSignal>();
        WebApplication app = builder.Build();
        AdminEndpoints.Map(app);

        List<RouteEndpoint> routes = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText!.StartsWith("/api/admin")).ToList();

        Assert.True(routes.Count >= 14, $"expected the admin routes, found {routes.Count}");
        foreach (RouteEndpoint route in routes)
        {
            Assert.Contains(route.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == AdminAccess.Policy);
            Assert.Contains(route.Metadata, m => m.GetType().Name.Contains("RateLimit"));
        }
    }

    // ---- registration and invites -------------------------------------------------------------

    [Fact]
    public async Task Registration_IsClosedByDefault_With403()
    {
        Assert.False(new AppSettings().RegistrationOpen);
        using MoodyBluesDbContext db = TestDbContextFactory.Create(registrationOpen: false);
        var queue = new EmailQueue();

        var register = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.RegisterAsync(new RegisterRequest("new@example.com"), db, queue, Config, new AccountExistsThrottle()));
        var verify = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.VerifyRegistrationAsync(
            new VerifyRegistrationRequest("new@example.com", "12345678", "long-enough-pass", true), Request().Response, db, Jwt, Config));

        Assert.Equal(403, register.StatusCode);
        Assert.Contains("closed", register.Body);
        Assert.Equal(403, verify.StatusCode);
        Assert.Empty(TestEmails.Drain(queue));
        Assert.Empty(db.Users);
    }

    [Fact]
    public async Task Invite_CreatesAnAccountWhoAcceptsItWithTheTerms()
    {
        (MoodyBluesDbContext db, User admin) = await NewAdminDbAsync();
        using (db)
        {
            var queue = new EmailQueue();
            var inviteResult = await HttpResultTestHelpers.ExecuteAsync(
                await AdminEndpoints.InviteAsync(new InviteRequest("Friend@Example.com"), TestPrincipal.For(admin.Id), db, queue, Config));

            Assert.Equal(201, inviteResult.StatusCode);
            User friend = await db.Users.SingleAsync(u => u.Email == "friend@example.com");
            Assert.Equal(UserRole.User, friend.Role);
            Assert.Contains(db.AuditEvents, e => e.Action == AuditLog.AdminUserInvite && e.Target == friend.Id.ToString() && e.UserId == admin.Id);
            EmailMessage email = Assert.Single(TestEmails.Drain(queue));
            string code = System.Text.RegularExpressions.Regex.Match(email.TextBody, @"\b\d{8}\b").Value;
            Assert.Equal("friend@example.com", email.To);

            // Nobody knows the placeholder password.
            Assert.Equal(401, await StatusAsync(await AuthEndpoints.LoginAsync(new LoginRequest("friend@example.com", "anything-at-all"), Request(), db, Jwt, Config, new LoginThrottle(), queue)));

            // The terms are part of accepting; a refusal does not spend the code.
            Assert.Equal(400, await StatusAsync(await AuthEndpoints.AcceptInviteAsync(
                new AcceptInviteRequest("friend@example.com", code, "my-own-password", false), Request().Response, db, Jwt, Config, _cache)));
            Assert.Null((await db.Users.SingleAsync(u => u.Email == "friend@example.com")).TermsAcceptedAtUtc);

            HttpResponse response = Request().Response;
            IResult accepted = await AuthEndpoints.AcceptInviteAsync(
                new AcceptInviteRequest("friend@example.com", code, "my-own-password", true), response, db, Jwt, Config, _cache);
            Assert.Equal(200, await StatusAsync(accepted));
            Assert.Contains($"{AuthCookies.AccessCookie}=", SetCookies(response));
            Assert.NotNull((await db.Users.SingleAsync(u => u.Email == "friend@example.com")).TermsAcceptedAtUtc);
            // The code worked once.
            Assert.Equal(400, await StatusAsync(await AuthEndpoints.AcceptInviteAsync(
                new AcceptInviteRequest("friend@example.com", code, "another-password", true), Request().Response, db, Jwt, Config, _cache)));
            Assert.Equal(200, await StatusAsync(await AuthEndpoints.LoginAsync(new LoginRequest("friend@example.com", "my-own-password"), Request(), db, Jwt, Config, new LoginThrottle(), queue)));

            Assert.Equal(409, await StatusAsync(await AdminEndpoints.InviteAsync(new InviteRequest("friend@example.com"), TestPrincipal.For(admin.Id), db, queue, Config)));
            Assert.Equal(400, await StatusAsync(await AdminEndpoints.InviteAsync(new InviteRequest("nope"), TestPrincipal.For(admin.Id), db, queue, Config)));
        }
    }

    // ---- suspension ---------------------------------------------------------------------------

    private async Task<(string Refresh, User User)> SignedInUserAsync(MoodyBluesDbContext db, string email = "user@example.com")
    {
        User user = await AddUserAsync(db, email);
        DefaultHttpContext context = Request();
        await AuthEndpoints.LoginAsync(new LoginRequest(email, "user-password-1"), context, db, Jwt, Config, new LoginThrottle(), new EmailQueue());
        string cookies = SetCookies(context.Response);
        string refresh = System.Text.RegularExpressions.Regex.Match(cookies, $"{AuthCookies.RefreshCookie}=([^;]+)").Groups[1].Value;
        return (Uri.UnescapeDataString(refresh), user);
    }

    private static HttpRequest WithRefreshCookie(string token)
    {
        DefaultHttpContext context = Request();
        context.Request.Headers.Cookie = $"{AuthCookies.RefreshCookie}={Uri.EscapeDataString(token)}";
        return context.Request;
    }

    [Fact]
    public async Task Suspend_BlocksLoginAndRefresh_RotatesTheStamp_RevokesTokens_AndAudits()
    {
        (MoodyBluesDbContext db, User admin) = await NewAdminDbAsync();
        using (db)
        {
            (string refresh, User user) = await SignedInUserAsync(db);
            Guid stampBefore = user.SecurityStamp;
            var connections = new ActiveConnections();

            var suspended = await HttpResultTestHelpers.ExecuteAsync(
                await AdminEndpoints.SuspendAsync(user.Id, new SuspendRequest("spam uploads"), TestPrincipal.For(admin.Id), db, _cache, connections));

            Assert.Equal(200, suspended.StatusCode);
            User stored = await db.Users.SingleAsync(u => u.Id == user.Id);
            Assert.NotNull(stored.SuspendedAtUtc);
            Assert.NotEqual(stampBefore, stored.SecurityStamp);
            Assert.All(db.RefreshTokens.Where(t => t.UserId == user.Id), t => Assert.NotNull(t.RevokedAtUtc));
            Assert.Contains(db.AuditEvents, e => e.Action == AuditLog.AdminUserSuspend && e.Target == user.Id.ToString() && e.Detail.Contains("spam uploads"));

            // An access token with the old stamp is no longer current.
            Assert.False(await SecurityStamps.IsCurrentAsync(db, _cache, TestPrincipal.For(user.Id, stamp: stampBefore)));

            var login = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.LoginAsync(
                new LoginRequest("user@example.com", "user-password-1"), Request(), db, Jwt, Config, new LoginThrottle(), new EmailQueue()));
            Assert.Equal(403, login.StatusCode);
            Assert.Contains("suspended", login.Body);
            Assert.Contains("spam uploads", login.Body);

            var refreshed = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.RefreshAsync(WithRefreshCookie(refresh), Request().Response, db, Jwt, Config));
            Assert.Equal(401, refreshed.StatusCode); // the revoked token is simply dead

            // A wrong password still looks like any other wrong password.
            Assert.Equal(401, await StatusAsync(await AuthEndpoints.LoginAsync(
                new LoginRequest("user@example.com", "wrong-password"), Request(), db, Jwt, Config, new LoginThrottle(), new EmailQueue())));

            // Unsuspending rotates the stamp again and restores sign-in.
            Guid stampSuspended = stored.SecurityStamp;
            Assert.Equal(200, await StatusAsync(await AdminEndpoints.UnsuspendAsync(user.Id, TestPrincipal.For(admin.Id), db, _cache)));
            Assert.NotEqual(stampSuspended, (await db.Users.SingleAsync(u => u.Id == user.Id)).SecurityStamp);
            Assert.Contains(db.AuditEvents, e => e.Action == AuditLog.AdminUserUnsuspend);
            Assert.Equal(200, await StatusAsync(await AuthEndpoints.LoginAsync(
                new LoginRequest("user@example.com", "user-password-1"), Request(), db, Jwt, Config, new LoginThrottle(), new EmailQueue())));
        }
    }

    [Fact]
    public async Task Refresh_OfASuspendedAccount_IsRefusedWithTheReason_EvenIfItsTokenWasNotRevoked()
    {
        (MoodyBluesDbContext db, _) = await NewAdminDbAsync();
        using (db)
        {
            (string refresh, User user) = await SignedInUserAsync(db);
            user.SuspendedAtUtc = DateTime.UtcNow;
            user.SuspendedReason = "chargeback";
            await db.SaveChangesAsync();

            var refreshed = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.RefreshAsync(WithRefreshCookie(refresh), Request().Response, db, Jwt, Config));

            Assert.Equal(401, refreshed.StatusCode);
            Assert.Contains("suspended", refreshed.Body);
            Assert.All(db.RefreshTokens, t => Assert.NotNull(t.RevokedAtUtc));
        }
    }

    [Fact]
    public async Task Suspend_RequiresAReason_AndNeverAppliesToTheAdmin()
    {
        (MoodyBluesDbContext db, User admin) = await NewAdminDbAsync();
        using (db)
        {
            User user = await AddUserAsync(db);
            var connections = new ActiveConnections();

            Assert.Equal(400, await StatusAsync(await AdminEndpoints.SuspendAsync(user.Id, new SuspendRequest("  "), TestPrincipal.For(admin.Id), db, _cache, connections)));
            Assert.Equal(409, await StatusAsync(await AdminEndpoints.SuspendAsync(admin.Id, new SuspendRequest("x"), TestPrincipal.For(admin.Id), db, _cache, connections)));
            Assert.Equal(404, await StatusAsync(await AdminEndpoints.SuspendAsync(Guid.NewGuid(), new SuspendRequest("x"), TestPrincipal.For(admin.Id), db, _cache, connections)));
            Assert.Null((await db.Users.SingleAsync(u => u.Id == admin.Id)).SuspendedAtUtc);
            Assert.DoesNotContain(db.AuditEvents, e => e.Action == AuditLog.AdminUserSuspend);
        }
    }

    [Fact]
    public async Task SuspendedOwner_MakesShareLinksUnavailable()
    {
        (MoodyBluesDbContext db, _) = await NewAdminDbAsync();
        using (db)
        {
            Guid projectId = Guid.NewGuid();
            await IngestEndpointsTests.SeedProjectAsync(db, projectId);
            Guid owner = (await db.Projects.SingleAsync()).UserId;
            db.Users.Add(new User { Id = owner, Email = "o@example.com", PasswordHash = "x" });
            string token = ShareTokens.Create();
            db.Sessions.Add(new Session
            {
                Id = Guid.NewGuid(), ProjectId = projectId, SceneId = "scene1", SceneHash = new string('a', 64), ClientSessionId = "c",
                StreamTokenHash = "t", RawLogPath = "x", Status = SessionStatus.Ready, IsPublic = true, ShareToken = token, CreatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();

            Assert.Equal(200, await StatusAsync(await ShareEndpoints.GetAsync(token, db)));

            (await db.Users.SingleAsync(u => u.Id == owner)).SuspendedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
            Assert.Equal(404, await StatusAsync(await ShareEndpoints.GetAsync(token, db)));
        }
    }

    // ---- limits, settings -----------------------------------------------------------------------

    [Fact]
    public async Task SetLimits_StoresOverrides_ShowsDefaultAndEffective_Audits_AndClearsTheCache()
    {
        (MoodyBluesDbContext db, User admin) = await NewAdminDbAsync();
        using (db)
        {
            User user = await AddUserAsync(db);
            Assert.Equal(new AppSettings().MaxProjects, (await Limits.ForUserAsync(db, _cache, user.Id)).MaxProjects); // cached now

            var request = new SetLimitsRequest(StorageBytes: 1234, MaxProjects: 99, null, null, null, null, null, null, null, null, Note: "beta tester");
            (int status, string body) = await HttpResultTestHelpers.ExecuteAsync(await AdminEndpoints.SetLimitsAsync(user.Id, request, TestPrincipal.For(admin.Id), db, _cache));

            Assert.Equal(200, status);
            using JsonDocument json = JsonDocument.Parse(body);
            JsonElement storage = json.RootElement.GetProperty("limits").GetProperty("storageBytes");
            Assert.Equal(new AppSettings().StorageBytes, storage.GetProperty("default").GetInt64());
            Assert.Equal(1234, storage.GetProperty("override").GetInt64());
            Assert.Equal(1234, storage.GetProperty("effective").GetInt64());
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("limits").GetProperty("maxSessionsPerDay").GetProperty("override").ValueKind);
            Assert.Equal("beta tester", json.RootElement.GetProperty("note").GetString());
            Assert.Equal(99, (await Limits.ForUserAsync(db, _cache, user.Id)).MaxProjects);
            AuditEvent audit = Assert.Single(db.AuditEvents, e => e.Action == AuditLog.AdminUserLimits);
            Assert.Equal(user.Id.ToString(), audit.Target);
            Assert.Contains("storageBytes", audit.Detail);

            // PUT replaces the whole set: omitting a field clears it.
            await AdminEndpoints.SetLimitsAsync(user.Id, new SetLimitsRequest(null, null, null, null, null, null, null, null, null, null, null), TestPrincipal.For(admin.Id), db, _cache);
            Assert.Equal(new AppSettings().MaxProjects, (await Limits.ForUserAsync(db, _cache, user.Id)).MaxProjects);

            Assert.Equal(400, await StatusAsync(await AdminEndpoints.SetLimitsAsync(user.Id, new SetLimitsRequest(-1, null, null, null, null, null, null, null, null, null, null), TestPrincipal.For(admin.Id), db, _cache)));
            Assert.Equal(404, await StatusAsync(await AdminEndpoints.SetLimitsAsync(Guid.NewGuid(), request, TestPrincipal.For(admin.Id), db, _cache)));
        }
    }

    [Fact]
    public async Task Settings_NeedThePassword_ApplyImmediately_AndAreAudited()
    {
        (MoodyBluesDbContext db, User admin) = await NewAdminDbAsync();
        using (db)
        {
            var throttle = new LoginThrottle();
            var update = new UpdateSettingsRequest(AdminPassword, RegistrationOpen: true, StorageBytes: 777, null, null, null, null, null, null, null, null, null, null);

            var wrong = await HttpResultTestHelpers.ExecuteAsync(await AdminEndpoints.UpdateSettingsAsync(
                update with { Password = "wrong-password" }, Request(), TestPrincipal.For(admin.Id), db, _cache, Config, throttle));
            var missing = await HttpResultTestHelpers.ExecuteAsync(await AdminEndpoints.UpdateSettingsAsync(
                update with { Password = null }, Request(), TestPrincipal.For(admin.Id), db, _cache, Config, throttle));
            Assert.Equal(403, wrong.StatusCode);
            Assert.Equal(403, missing.StatusCode);
            Assert.False((await db.AppSettings.SingleAsync()).RegistrationOpen);
            Assert.DoesNotContain(db.AuditEvents, e => e.Action == AuditLog.AdminSettings);

            Assert.Equal(200, await StatusAsync(await AdminEndpoints.UpdateSettingsAsync(update, Request(), TestPrincipal.For(admin.Id), db, _cache, Config, throttle)));

            AppSettings stored = await db.AppSettings.SingleAsync();
            Assert.True(stored.RegistrationOpen);
            Assert.Equal(777, stored.StorageBytes);
            Assert.Equal(new AppSettings().MaxProjects, stored.MaxProjects); // not sent, unchanged
            Assert.Equal(777, (await Limits.SettingsAsync(db, _cache)).StorageBytes);
            AuditEvent audit = Assert.Single(db.AuditEvents, e => e.Action == AuditLog.AdminSettings);
            Assert.Contains("registrationOpen", audit.Detail);
            Assert.Equal(admin.Id, audit.UserId);

            var read = await HttpResultTestHelpers.ExecuteAsync(await AdminEndpoints.GetSettingsAsync(db, _cache));
            Assert.Contains("\"registrationOpen\":true", read.Body);
            Assert.Contains($"\"updatedByEmail\":\"{AdminEmail}\"", read.Body);

            Assert.Equal(400, await StatusAsync(await AdminEndpoints.UpdateSettingsAsync(
                update with { MaxProjects = -5 }, Request(), TestPrincipal.For(admin.Id), db, _cache, Config, throttle)));
        }
    }

    // ---- account deletion -----------------------------------------------------------------------

    [Fact]
    public async Task DeleteAccount_NeedsThePassword_RemovesEverything_Audits_AndNeverDeletesTheAdmin()
    {
        (MoodyBluesDbContext db, User admin) = await NewAdminDbAsync();
        using (db)
        {
            var config = new ServerConfig { ScenesDir = Path.Combine(_root, "scenes"), SessionsDir = Path.Combine(_root, "sessions"), AdminEmail = AdminEmail };
            var paths = new StoragePaths(config);
            Guid projectId = Guid.NewGuid();
            await IngestEndpointsTests.SeedRevisionAsync(db, projectId, "scene1", new string('a', 64));
            User user = await AddUserAsync(db, "victim@example.com");
            (await db.Projects.SingleAsync()).UserId = user.Id;
            Session session = new()
            {
                Id = Guid.NewGuid(), ProjectId = projectId, SceneId = "scene1", SceneHash = new string('a', 64), ClientSessionId = "c",
                StreamTokenHash = "t", RawLogPath = "x", Status = SessionStatus.Ready, CreatedAtUtc = DateTime.UtcNow,
            };
            db.Sessions.Add(session);
            db.Sessions.Add(new Session
            {
                Id = Guid.NewGuid(), ProjectId = projectId, SceneId = "never-uploaded", SceneHash = new string('b', 64), ClientSessionId = "d",
                StreamTokenHash = "u", RawLogPath = "y", Status = SessionStatus.WaitingForScene, CreatedAtUtc = DateTime.UtcNow,
            });
            db.UserLimits.Add(new UserLimits { UserId = user.Id, MaxProjects = 3 });
            await db.SaveChangesAsync();
            string sessionDir = paths.SessionFull(projectId.ToString("N"));
            Directory.CreateDirectory(sessionDir);
            File.WriteAllText(Path.Combine(sessionDir, "raw.mblog"), "x");
            var throttle = new LoginThrottle();
            var connections = new ActiveConnections();

            var wrong = await StatusAsync(await AdminEndpoints.DeleteUserAsync(
                user.Id, new PasswordRequest("nope-nope-nope"), Request(), TestPrincipal.For(admin.Id), db, _cache, paths, connections, config, throttle));
            Assert.Equal(403, wrong);
            Assert.True(await db.Users.AnyAsync(u => u.Id == user.Id));

            Assert.Equal(409, await StatusAsync(await AdminEndpoints.DeleteUserAsync(
                admin.Id, new PasswordRequest(AdminPassword), Request(), TestPrincipal.For(admin.Id), db, _cache, paths, connections, config, throttle)));
            Assert.True(await db.Users.AnyAsync(u => u.Id == admin.Id));

            var deleted = await HttpResultTestHelpers.ExecuteAsync(await AdminEndpoints.DeleteUserAsync(
                user.Id, new PasswordRequest(AdminPassword), Request(), TestPrincipal.For(admin.Id), db, _cache, paths, connections, config, throttle));

            Assert.Equal(200, deleted.StatusCode);
            Assert.False(await db.Users.AnyAsync(u => u.Id == user.Id));
            Assert.Empty(db.Projects);
            Assert.Empty(db.Scenes);
            Assert.Empty(db.SceneRevisions);
            Assert.Empty(db.Sessions);
            Assert.Empty(db.UserLimits);
            Assert.False(Directory.Exists(sessionDir));
            AuditEvent audit = Assert.Single(db.AuditEvents, e => e.Action == AuditLog.AdminUserDelete);
            Assert.Equal(user.Id.ToString(), audit.Target);
            Assert.Equal(admin.Id, audit.UserId);
            Assert.Contains("victim@example.com", audit.Detail);
            Assert.Null(await SecurityStamps.GetAsync(db, _cache, user.Id));
        }
    }

    // ---- reads ----------------------------------------------------------------------------------

    [Fact]
    public async Task UsersList_SearchesSortsPages_AndShowsUsage()
    {
        (MoodyBluesDbContext db, _) = await NewAdminDbAsync();
        using (db)
        {
            Guid projectId = Guid.NewGuid();
            await IngestEndpointsTests.SeedRevisionAsync(db, projectId, "scene1", new string('a', 64));
            User big = await AddUserAsync(db, "big@example.com");
            await AddUserAsync(db, "small@example.com");
            (await db.Projects.SingleAsync()).UserId = big.Id;
            (await db.SceneRevisions.SingleAsync()).RawSizeBytes = 5000;
            await db.SaveChangesAsync();

            var all = await Read<AdminUserListResponse>(await AdminEndpoints.ListUsersAsync(null, "storage", "desc", null, null, db, _cache));
            Assert.Equal(3, all.Total);
            Assert.Equal("big@example.com", all.Items[0].Email);
            Assert.Equal(5000, all.Items[0].StorageBytes);
            Assert.Equal(1, all.Items[0].Projects);
            Assert.Equal(1, all.Items[0].Uploads);
            Assert.Equal(new AppSettings().StorageBytes, all.Items[0].StorageLimitBytes);

            var found = await Read<AdminUserListResponse>(await AdminEndpoints.ListUsersAsync("SMALL", null, null, null, null, db, _cache));
            Assert.Equal("small@example.com", Assert.Single(found.Items).Email);

            var paged = await Read<AdminUserListResponse>(await AdminEndpoints.ListUsersAsync(null, "email", "asc", 2, 2, db, _cache));
            Assert.Equal(3, paged.Total);
            Assert.Single(paged.Items);

            var detail = await Read<AdminUserDetailResponse>(await AdminEndpoints.GetUserAsync(big.Id, db, _cache));
            Assert.Equal(5000, detail.Usage.StorageBytes);
            Assert.Single(detail.Projects);
            Assert.Equal(404, await StatusAsync(await AdminEndpoints.GetUserAsync(Guid.NewGuid(), db, _cache)));
        }
    }

    private static async Task<T> Read<T>(IResult result) =>
        (await HttpResultTestHelpers.ExecuteAndDeserializeAsync<T>(result))!;

    [Fact]
    public async Task Overview_CountsStorageByKind_AccountsQueueAndDailySeries()
    {
        (MoodyBluesDbContext db, _) = await NewAdminDbAsync();
        using (db)
        {
            Guid projectId = Guid.NewGuid();
            await IngestEndpointsTests.SeedRevisionAsync(db, projectId, "scene1", new string('a', 64));
            (await db.SceneRevisions.SingleAsync()).RawSizeBytes = 100;
            db.Sessions.Add(new Session
            {
                Id = Guid.NewGuid(), ProjectId = projectId, SceneId = "scene1", SceneHash = new string('a', 64), ClientSessionId = "c", StreamTokenHash = "t",
                RawLogPath = "x", RawLogSizeBytes = 30, ReplaySizeBytes = 20, Status = SessionStatus.Failed, CreatedAtUtc = DateTime.UtcNow,
            });
            await UsageSnapshotService.CaptureAsync(db, DateTime.UtcNow.AddDays(-1));
            (await db.Users.SingleAsync()).LastLoginAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
            var config = new ServerConfig { ScenesDir = Path.Combine(_root, "scenes"), SessionsDir = Path.Combine(_root, "sessions") };

            var overview = await Read<AdminOverviewResponse>(await AdminEndpoints.OverviewAsync(db, _cache, config, new ActiveConnections()));

            Assert.Equal(100, overview.Storage.SceneBytes);
            Assert.Equal(30, overview.Storage.RawLogBytes);
            Assert.Equal(20, overview.Storage.ReplayBytes);
            Assert.Equal(150, overview.Storage.TotalBytes);
            Assert.Equal(1, overview.Accounts.Total);
            Assert.Equal(1, overview.Accounts.Active7d);
            Assert.Equal(1, overview.Accounts.New7d);
            Assert.Equal(1, overview.Sessions);
            Assert.Equal(1, overview.Uploads);
            Assert.Equal(1, overview.Queue.FailedSessions);
            Assert.Equal(0, overview.RecordingsLive);
            Assert.NotNull(overview.Disk.FreeBytes);
            Assert.Equal(30, overview.Daily.Count);
            Assert.Equal(150, overview.Daily[^1].StorageBytes);
            Assert.Equal(1, overview.Daily[^1].Sessions);
            Assert.Equal(0, overview.Daily[^2].StorageBytes); // yesterday's snapshot was taken before the data existed
        }
    }

    [Fact]
    public async Task UsageSnapshot_ReplacesTheSameDaysRow()
    {
        (MoodyBluesDbContext db, _) = await NewAdminDbAsync();
        using (db)
        {
            DateTime now = DateTime.UtcNow;
            await UsageSnapshotService.CaptureAsync(db, now);
            await AddUserAsync(db);
            await UsageSnapshotService.CaptureAsync(db, now);

            UsageSnapshot row = await db.UsageSnapshots.SingleAsync();
            Assert.Equal(2, row.Accounts);
        }
    }

    [Fact]
    public async Task Jobs_ListFailures_AndRetryRequeuesThem()
    {
        (MoodyBluesDbContext db, User admin) = await NewAdminDbAsync();
        using (db)
        {
            Guid projectId = Guid.NewGuid();
            await IngestEndpointsTests.SeedRevisionAsync(db, projectId, "scene1", new string('a', 64));
            SceneRevision revision = await db.SceneRevisions.SingleAsync();
            revision.Status = SceneProcessingStatus.Failed;
            revision.ErrorMessage = "bad";
            var session = new Session
            {
                Id = Guid.NewGuid(), ProjectId = projectId, SceneId = "scene1", SceneHash = revision.Hash, ClientSessionId = "c", StreamTokenHash = "t",
                RawLogPath = "x", Status = SessionStatus.Failed, ErrorMessage = "boom", CreatedAtUtc = DateTime.UtcNow,
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();

            var jobs = await Read<AdminJobsResponse>(await AdminEndpoints.JobsAsync(db));
            Assert.Single(jobs.FailedSessions);
            Assert.Single(jobs.FailedScenes);

            Assert.Equal(202, await StatusAsync(await AdminEndpoints.RetrySessionAsync(session.Id, TestPrincipal.For(admin.Id), db, new CompileWorkSignal())));
            Assert.Equal(202, await StatusAsync(await AdminEndpoints.RetrySceneAsync(projectId, "scene1", revision.Hash, TestPrincipal.For(admin.Id), db, new SceneWorkSignal())));
            Assert.Equal(SessionStatus.Queued, (await db.Sessions.SingleAsync()).Status);
            Assert.Equal(SceneProcessingStatus.Pending, (await db.SceneRevisions.SingleAsync()).Status);
            Assert.Equal(2, db.AuditEvents.Count(e => e.Action == AuditLog.AdminJobRetry));

            Assert.Equal(409, await StatusAsync(await AdminEndpoints.RetrySessionAsync(session.Id, TestPrincipal.For(admin.Id), db, new CompileWorkSignal())));
        }
    }

    [Fact]
    public async Task Audit_FiltersByActorActionAndAccount_NewestFirst()
    {
        (MoodyBluesDbContext db, User admin) = await NewAdminDbAsync();
        using (db)
        {
            User user = await AddUserAsync(db);
            User other = await AddUserAsync(db, "other@example.com");
            var connections = new ActiveConnections();
            await AdminEndpoints.SuspendAsync(user.Id, new SuspendRequest("a"), TestPrincipal.For(admin.Id), db, _cache, connections);
            await AdminEndpoints.UnsuspendAsync(user.Id, TestPrincipal.For(admin.Id), db, _cache);
            await AdminEndpoints.SuspendAsync(other.Id, new SuspendRequest("b"), TestPrincipal.For(admin.Id), db, _cache, connections);

            var byAccount = await Read<AuditListResponse>(await AdminEndpoints.AuditAsync(null, null, user.Id, null, null, null, null, db));
            Assert.Equal(2, byAccount.Total);
            Assert.Equal(AuditLog.AdminUserUnsuspend, byAccount.Items[0].Action);
            Assert.Equal(AdminEmail, byAccount.Items[0].ActorEmail);

            var byAction = await Read<AuditListResponse>(await AdminEndpoints.AuditAsync(null, AuditLog.AdminUserSuspend, null, null, null, null, null, db));
            Assert.Equal(2, byAction.Total);

            var byActor = await Read<AuditListResponse>(await AdminEndpoints.AuditAsync(Guid.NewGuid(), null, null, null, null, null, null, db));
            Assert.Equal(0, byActor.Total);
        }
    }
}
