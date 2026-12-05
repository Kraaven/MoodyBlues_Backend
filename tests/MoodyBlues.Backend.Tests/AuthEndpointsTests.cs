using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;

namespace MoodyBlues.Backend.Tests;

/// <summary>
/// Exercises <see cref="AuthEndpoints"/> directly against an EF Core
/// InMemory-backed <see cref="MoodyBluesDbContext"/> -- no live Postgres or running host needed.
/// Emails are read off the <see cref="EmailQueue"/>.
/// </summary>
public class AuthEndpointsTests
{
    private static readonly ServerConfig Config = new() { JwtSecret = "test-secret-at-least-32-bytes-long!!" };
    private static JwtTokenService Jwt => new(Config);

    private static HttpResponse NewResponse() => new DefaultHttpContext().Response;

    private static readonly MemoryCache Cache = new(new MemoryCacheOptions());

    /// <summary>A request from <paramref name="ip"/>, as <see cref="AuthEndpoints.LoginAsync"/> sees it.</summary>
    private static DefaultHttpContext RequestFrom(string ip = "203.0.113.1")
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ip);
        return context;
    }

    private static string SetCookies(HttpResponse response) => string.Join("\n", response.Headers.SetCookie.ToArray());

    /// <summary>Registers through the whole two-step flow and returns the sign-in response.</summary>
    public static async Task<IResult> RegisterAndVerifyAsync(MoodyBluesDbContext db, string email, string password, HttpResponse? response = null)
    {
        var queue = new EmailQueue();
        await AuthEndpoints.RegisterAsync(new RegisterRequest(email), db, queue, Config, new AccountExistsThrottle());
        string code = TestEmails.TakeCode(queue);
        return await AuthEndpoints.VerifyRegistrationAsync(new VerifyRegistrationRequest(email, code, password, true), response ?? NewResponse(), db, Jwt, Config);
    }

    [Fact]
    public async Task Register_SendsACode_AndCreatesNoUserYet()
    {
        using var db = TestDbContextFactory.Create();
        var queue = new EmailQueue();

        var result = await AuthEndpoints.RegisterAsync(new RegisterRequest("New.User@Example.com"), db, queue, Config, new AccountExistsThrottle());
        var (statusCode, body) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(202, statusCode);
        Assert.Contains("\"email\":\"new.user@example.com\"", body);
        Assert.Contains("\"resendAfterSeconds\":60", body);
        Assert.Empty(db.Users);
        Assert.Empty(db.RefreshTokens);
        EmailCode stored = Assert.Single(db.EmailCodes);
        Assert.Equal(64, stored.CodeHash.Length);
        EmailMessage email = Assert.Single(TestEmails.Drain(queue));
        Assert.Equal("new.user@example.com", email.To);
    }

    [Fact]
    public async Task Verify_CreatesUser_AndSetsAuthCookies()
    {
        using var db = TestDbContextFactory.Create();
        HttpResponse httpResponse = NewResponse();

        var result = await RegisterAndVerifyAsync(db, "New.User@Example.com", "supersecret1", httpResponse);
        var response = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<UserResponse>(result);

        Assert.NotNull(response);
        Assert.Equal("new.user@example.com", response!.Email);
        string cookies = SetCookies(httpResponse);
        Assert.Contains($"{AuthCookies.AccessCookie}=", cookies);
        Assert.Contains($"{AuthCookies.RefreshCookie}=", cookies);
        Assert.Contains("httponly", cookies, StringComparison.OrdinalIgnoreCase);

        User? user = await db.Users.FirstOrDefaultAsync(u => u.Email == "new.user@example.com");
        Assert.NotNull(user);
        Assert.True(PasswordHasher.Verify("supersecret1", user!.PasswordHash));
        Assert.Single(db.RefreshTokens);
    }

    [Fact]
    public async Task Verify_WrongCode_IsRefused_AndCreatesNoUser()
    {
        using var db = TestDbContextFactory.Create();
        var queue = new EmailQueue();
        await AuthEndpoints.RegisterAsync(new RegisterRequest("a@example.com"), db, queue, Config, new AccountExistsThrottle());
        string code = TestEmails.TakeCode(queue);
        string wrong = code == "00000000" ? "00000001" : "00000000";

        var result = await AuthEndpoints.VerifyRegistrationAsync(new VerifyRegistrationRequest("a@example.com", wrong, "supersecret1", true), NewResponse(), db, Jwt, Config);
        var (statusCode, body) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(400, statusCode);
        Assert.Contains(AuthEndpoints.WrongCodeMessage, body);
        Assert.Empty(db.Users);
    }

    [Fact]
    public async Task Verify_WhenTheAccountWasCreatedInTheMeantime_IsRefused()
    {
        using var db = TestDbContextFactory.Create();
        var queue = new EmailQueue();
        await AuthEndpoints.RegisterAsync(new RegisterRequest("race@example.com"), db, queue, Config, new AccountExistsThrottle());
        string code = TestEmails.TakeCode(queue);
        db.Users.Add(new User { Id = Guid.NewGuid(), Email = "race@example.com", PasswordHash = PasswordHasher.Hash("other-password"), CreatedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var result = await AuthEndpoints.VerifyRegistrationAsync(new VerifyRegistrationRequest("race@example.com", code, "supersecret1", true), NewResponse(), db, Jwt, Config);
        var (statusCode, _) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(400, statusCode);
        Assert.True(PasswordHasher.Verify("other-password", (await db.Users.SingleAsync()).PasswordHash));
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public async Task Register_ExistingEmail_SendsAtMostOneNoticePerWindow()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "victim@example.com", "supersecret1");
        var queue = new EmailQueue();
        var time = new ManualTime();
        var throttle = new AccountExistsThrottle(time);

        async Task<int> RegisterAgainAsync()
        {
            var result = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.RegisterAsync(new RegisterRequest("victim@example.com"), db, queue, Config, throttle));
            Assert.Equal(202, result.StatusCode);
            return TestEmails.Drain(queue).Count;
        }

        Assert.Equal(1, await RegisterAgainAsync());
        time.Advance(TimeSpan.FromMinutes(14));
        Assert.Equal(0, await RegisterAgainAsync());
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await RegisterAgainAsync());
    }

    [Fact]
    public async Task Register_AgainWithinCooldown_SendsNoSecondEmail_AndKeepsTheFirstCode()
    {
        using var db = TestDbContextFactory.Create();
        var queue = new EmailQueue();
        var throttle = new AccountExistsThrottle();

        await AuthEndpoints.RegisterAsync(new RegisterRequest("twice@example.com"), db, queue, Config, throttle);
        string code = TestEmails.TakeCode(queue);
        var second = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.RegisterAsync(new RegisterRequest("twice@example.com"), db, queue, Config, throttle));

        Assert.Equal(202, second.StatusCode);
        Assert.Empty(TestEmails.Drain(queue));
        var verified = await AuthEndpoints.VerifyRegistrationAsync(new VerifyRegistrationRequest("twice@example.com", code, "my-password", true), NewResponse(), db, Jwt, Config);
        Assert.Equal(200, (await HttpResultTestHelpers.ExecuteAsync(verified)).StatusCode);
    }

    [Fact]
    public async Task Verify_CreatesTheAccountWithThePasswordSentWithTheCode()
    {
        using var db = TestDbContextFactory.Create();
        var queue = new EmailQueue();
        // An attacker registers the victim's address first; whatever they know is useless, because the
        // register call carries no password and the account only gets the one sent with the code.
        await AuthEndpoints.RegisterAsync(new RegisterRequest("victim2@example.com"), db, queue, Config, new AccountExistsThrottle());
        string code = TestEmails.TakeCode(queue);

        await AuthEndpoints.VerifyRegistrationAsync(new VerifyRegistrationRequest("victim2@example.com", code, "owners-password", true), NewResponse(), db, Jwt, Config);

        User user = await db.Users.SingleAsync();
        Assert.True(PasswordHasher.Verify("owners-password", user.PasswordHash));
    }

    [Fact]
    public async Task Verify_InvalidPassword_IsRefusedBeforeTheCode_AndBurnsNoGuess()
    {
        using var db = TestDbContextFactory.Create();
        var queue = new EmailQueue();
        await AuthEndpoints.RegisterAsync(new RegisterRequest("pw@example.com"), db, queue, Config, new AccountExistsThrottle());
        string code = TestEmails.TakeCode(queue);

        var result = await AuthEndpoints.VerifyRegistrationAsync(new VerifyRegistrationRequest("pw@example.com", code, "short", true), NewResponse(), db, Jwt, Config);
        var (statusCode, body) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(400, statusCode);
        Assert.Contains("Password must be", body);
        Assert.Empty(db.Users);
        EmailCode stored = await db.EmailCodes.SingleAsync();
        Assert.Equal(0, stored.Attempts);
        Assert.Null(stored.ConsumedAtUtc);

        // The same code still works with a valid password.
        var retry = await AuthEndpoints.VerifyRegistrationAsync(new VerifyRegistrationRequest("pw@example.com", code, "long-enough-password", true), NewResponse(), db, Jwt, Config);
        Assert.Equal(200, (await HttpResultTestHelpers.ExecuteAsync(retry)).StatusCode);
    }

    [Fact]
    public async Task Register_ExistingEmail_AnswersIdentically_AndStoresNoCode()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "dup@example.com", "supersecret1");
        int codesBefore = db.EmailCodes.Count();
        var queue = new EmailQueue();

        var fresh = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.RegisterAsync(new RegisterRequest("other@example.com"), db, new EmailQueue(), Config, new AccountExistsThrottle()));
        var taken = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.RegisterAsync(new RegisterRequest("dup@example.com"), db, queue, Config, new AccountExistsThrottle()));

        Assert.Equal(202, taken.StatusCode);
        Assert.Equal(fresh.StatusCode, taken.StatusCode);
        Assert.Equal(fresh.Body.Replace("other@", "dup@"), taken.Body);
        // No code for the taken address; it gets the notice email.
        Assert.Equal(codesBefore + 1, db.EmailCodes.Count());
        Assert.DoesNotContain(db.EmailCodes, c => c.Email == "dup@example.com" && c.ConsumedAtUtc is null);
        EmailMessage email = Assert.Single(TestEmails.Drain(queue));
        Assert.Equal(EmailTemplates.AccountExists("dup@example.com").Subject, email.Subject);
        Assert.DoesNotMatch(@"\b\d{8}\b", email.TextBody);
        Assert.True(PasswordHasher.Verify("supersecret1", (await db.Users.SingleAsync(u => u.Email == "dup@example.com")).PasswordHash));
    }

    [Theory]
    [InlineData("not-an-email")]
    [InlineData("")]
    public async Task Register_InvalidInput_ReturnsBadRequest(string email)
    {
        using var db = TestDbContextFactory.Create();
        var queue = new EmailQueue();

        var result = await AuthEndpoints.RegisterAsync(new RegisterRequest(email), db, queue, Config, new AccountExistsThrottle());
        var (statusCode, _) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(400, statusCode);
        Assert.Empty(TestEmails.Drain(queue));
    }

    [Fact]
    public async Task Login_CorrectPassword_SetsAuthCookies()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "login@example.com", "correct-password");
        HttpResponse httpResponse = RequestFrom().Response;

        var result = await AuthEndpoints.LoginAsync(new LoginRequest("login@example.com", "correct-password"), httpResponse.HttpContext, db, Jwt, Config, new LoginThrottle(), new EmailQueue());
        var response = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<UserResponse>(result);

        Assert.Equal("login@example.com", response!.Email);
        Assert.Contains($"{AuthCookies.AccessCookie}=", SetCookies(httpResponse));
    }

    [Fact]
    public async Task Login_WrongPassword_ReturnsUnauthorized()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "login2@example.com", "correct-password");

        var result = await AuthEndpoints.LoginAsync(new LoginRequest("login2@example.com", "wrong-password"), RequestFrom(), db, Jwt, Config, new LoginThrottle(), new EmailQueue());
        var (statusCode, body) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(401, statusCode);
        Assert.Contains(AuthEndpoints.LoginFailedMessage, body);
    }

    [Fact]
    public async Task Login_UnknownEmail_LooksLikeAWrongPassword()
    {
        using var db = TestDbContextFactory.Create();

        var result = await AuthEndpoints.LoginAsync(new LoginRequest("nobody@example.com", "whatever1"), RequestFrom(), db, Jwt, Config, new LoginThrottle(), new EmailQueue());
        var (statusCode, body) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(401, statusCode);
        Assert.Contains(AuthEndpoints.LoginFailedMessage, body);
    }

    // ---- Password reset ---------------------------------------------------------------------

    [Fact]
    public async Task Forgot_UnknownEmail_Answers202_AndSendsNothing()
    {
        using var db = TestDbContextFactory.Create();
        var queue = new EmailQueue();

        var result = await AuthEndpoints.ForgotPasswordAsync(new ForgotPasswordRequest("nobody@example.com"), db, queue, Config);
        var (statusCode, body) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(202, statusCode);
        Assert.Contains("\"resendAfterSeconds\":60", body);
        Assert.Empty(TestEmails.Drain(queue));
        Assert.Empty(db.EmailCodes);
    }

    [Fact]
    public async Task Reset_SetsPassword_RevokesEveryRefreshToken_AndSignsIn()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "reset@example.com", "old-password");
        User user = await db.Users.SingleAsync();
        await RefreshTokens.IssueAsync(db, Config, user.Id);
        await RefreshTokens.IssueAsync(db, Config, user.Id);
        var queue = new EmailQueue();
        await AuthEndpoints.ForgotPasswordAsync(new ForgotPasswordRequest("Reset@Example.com"), db, queue, Config);
        string code = TestEmails.TakeCode(queue);
        HttpResponse httpResponse = NewResponse();

        var result = await AuthEndpoints.ResetPasswordAsync(new ResetPasswordRequest("reset@example.com", code, "new-password-1"), httpResponse, db, Jwt, Config, Cache);
        var (statusCode, _) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(200, statusCode);
        Assert.Contains($"{AuthCookies.AccessCookie}=", SetCookies(httpResponse));
        await db.Entry(user).ReloadAsync();
        Assert.True(PasswordHasher.Verify("new-password-1", user.PasswordHash));
        Assert.False(PasswordHasher.Verify("old-password", user.PasswordHash));
        // The three older tokens are revoked; only the one issued by the reset's own sign-in is live.
        Assert.Equal(3, db.RefreshTokens.Count(t => t.RevokedAtUtc != null));
        Assert.Single(db.RefreshTokens, t => t.RevokedAtUtc == null);
    }

    [Fact]
    public async Task Reset_WrongCode_IsRefused_AndKeepsThePassword()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "reset2@example.com", "old-password");
        var queue = new EmailQueue();
        await AuthEndpoints.ForgotPasswordAsync(new ForgotPasswordRequest("reset2@example.com"), db, queue, Config);
        string code = TestEmails.TakeCode(queue);
        string wrong = code == "00000000" ? "00000001" : "00000000";

        var result = await AuthEndpoints.ResetPasswordAsync(new ResetPasswordRequest("reset2@example.com", wrong, "new-password-1"), NewResponse(), db, Jwt, Config, Cache);
        var (statusCode, body) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(400, statusCode);
        Assert.Contains(AuthEndpoints.WrongCodeMessage, body);
        Assert.True(PasswordHasher.Verify("old-password", (await db.Users.SingleAsync()).PasswordHash));
    }

    [Fact]
    public async Task Reset_ShortPassword_IsRefused()
    {
        using var db = TestDbContextFactory.Create();

        var result = await AuthEndpoints.ResetPasswordAsync(new ResetPasswordRequest("a@example.com", "12345678", "short"), NewResponse(), db, Jwt, Config, Cache);
        var (statusCode, body) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(400, statusCode);
        Assert.Contains("Password must be", body);
    }

    [Fact]
    public async Task Reset_CodeFromRegistration_CannotResetAPassword()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "purpose@example.com", "old-password");
        db.EmailCodes.RemoveRange(db.EmailCodes); // drop the consumed one, so the resend cooldown does not apply
        await db.SaveChangesAsync();
        string code = (await EmailCodes.IssueAsync(db, Config, "purpose@example.com", EmailCodePurpose.Register))!;

        var result = await AuthEndpoints.ResetPasswordAsync(new ResetPasswordRequest("purpose@example.com", code, "new-password-1"), NewResponse(), db, Jwt, Config, Cache);
        var (statusCode, _) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(400, statusCode);
    }

    // ---- Login throttle: per (email, IP) and per email ---------------------------------------------

    private static async Task<int> LoginStatusAsync(MoodyBluesDbContext db, LoginThrottle throttle, string email, string password, string ip = "203.0.113.1") =>
        (await LoginAsync(db, throttle, email, password, ip)).StatusCode;

    private static async Task<(int StatusCode, string Body)> LoginAsync(MoodyBluesDbContext db, LoginThrottle throttle, string email, string password, string ip = "203.0.113.1") =>
        await HttpResultTestHelpers.ExecuteAsync(
            await AuthEndpoints.LoginAsync(new LoginRequest(email, password), RequestFrom(ip), db, Jwt, Config, throttle, new EmailQueue()));

    [Fact]
    public async Task Login_TenFailuresFromOneIp_Block429_ThatIpOnly_EvenWithTheRightPassword()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "throttle@example.com", "correct-password");
        var throttle = new LoginThrottle();

        for (int i = 0; i < LoginThrottle.MaxFailuresPerClient; i++)
        {
            Assert.Equal(401, await LoginStatusAsync(db, throttle, "throttle@example.com", "wrong-password"));
        }

        var blocked = await LoginAsync(db, throttle, "throttle@example.com", "correct-password");
        Assert.Equal(429, blocked.StatusCode);
        Assert.Contains("Too many sign-in attempts", blocked.Body);
        Assert.Contains("15 minutes", blocked.Body);
        Assert.Contains("reset your password by email", blocked.Body);

        // The owner, from another address, signs in with the right password.
        Assert.Equal(200, await LoginStatusAsync(db, throttle, "throttle@example.com", "correct-password", ip: "198.51.100.7"));
        // Another account from the blocked address is unaffected.
        await RegisterAndVerifyAsync(db, "other-throttle@example.com", "correct-password");
        Assert.Equal(200, await LoginStatusAsync(db, throttle, "other-throttle@example.com", "correct-password"));
    }

    [Fact]
    public async Task Login_BlockedResponse_CarriesRetryAfter_AndCountsDownTheMinutes()
    {
        using var db = TestDbContextFactory.Create();
        var time = new ManualTime();
        var throttle = new LoginThrottle(time);
        for (int i = 0; i < LoginThrottle.MaxFailuresPerClient; i++)
        {
            await LoginStatusAsync(db, throttle, "retry@example.com", "whatever1");
        }

        time.Advance(TimeSpan.FromMinutes(10));
        DefaultHttpContext context = RequestFrom();
        var result = await AuthEndpoints.LoginAsync(new LoginRequest("retry@example.com", "whatever1"), context, db, Jwt, Config, throttle, new EmailQueue());
        var (statusCode, body) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(429, statusCode);
        Assert.Contains("5 minutes", body);
        Assert.Equal("300", context.Response.Headers.RetryAfter.ToString());
    }

    [Fact]
    public async Task Login_FiftyFailuresFromManyIps_BlockTheEmailForEveryone()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "spread@example.com", "correct-password");
        var throttle = new LoginThrottle();

        // Five failures from each of ten addresses: no single address reaches its own limit of 10.
        for (int ip = 1; ip <= 10; ip++)
        {
            for (int i = 0; i < LoginThrottle.MaxFailuresPerEmail / 10; i++)
            {
                Assert.Equal(401, await LoginStatusAsync(db, throttle, "spread@example.com", "wrong-password", ip: $"198.51.100.{ip}"));
            }
        }

        Assert.Equal(429, await LoginStatusAsync(db, throttle, "spread@example.com", "correct-password", ip: "198.51.100.200"));
    }

    [Fact]
    public async Task Login_BlockLiftsAfterTheWindow_AndASuccessResetsThatIpsCount()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "window@example.com", "correct-password");
        var time = new ManualTime();
        var throttle = new LoginThrottle(time);

        for (int i = 0; i < LoginThrottle.MaxFailuresPerClient; i++)
        {
            await LoginStatusAsync(db, throttle, "window@example.com", "wrong-password");
        }

        Assert.Equal(429, await LoginStatusAsync(db, throttle, "window@example.com", "correct-password"));
        time.Advance(LoginThrottle.Window + TimeSpan.FromSeconds(1));
        Assert.Equal(200, await LoginStatusAsync(db, throttle, "window@example.com", "correct-password"));

        // Nine failures, a success, nine more: never blocked, because the success cleared the count.
        for (int round = 0; round < 2; round++)
        {
            for (int i = 0; i < LoginThrottle.MaxFailuresPerClient - 1; i++)
            {
                await LoginStatusAsync(db, throttle, "window@example.com", "wrong-password");
            }

            Assert.Equal(200, await LoginStatusAsync(db, throttle, "window@example.com", "correct-password"));
        }
    }

    [Fact]
    public async Task Login_UnknownEmailsAreThrottledToo_SoTheThrottleRevealsNothing()
    {
        using var db = TestDbContextFactory.Create();
        var throttle = new LoginThrottle();

        for (int i = 0; i < LoginThrottle.MaxFailuresPerClient; i++)
        {
            await LoginStatusAsync(db, throttle, "ghost@example.com", "whatever1");
        }

        Assert.Equal(429, await LoginStatusAsync(db, throttle, "ghost@example.com", "whatever1"));
    }

    // ---- Revocable access tokens (security stamp) ---------------------------------------------------

    private static ClaimsPrincipal Validate(string token) =>
        new JwtSecurityTokenHandler { MapInboundClaims = true }.ValidateToken(token, Jwt.BuildValidationParameters(), out _);

    private static async Task<(User User, string Token)> UserWithTokenAsync(MoodyBluesDbContext db, string email)
    {
        await RegisterAndVerifyAsync(db, email, "old-password");
        User user = await db.Users.SingleAsync(u => u.Email == email);
        return (user, Jwt.IssueToken(user));
    }

    [Fact]
    public async Task Token_WithTheCurrentStamp_IsAccepted_AndTheStampIsCached()
    {
        using var db = TestDbContextFactory.Create();
        var (user, token) = await UserWithTokenAsync(db, "stamp1@example.com");
        using var cache = new MemoryCache(new MemoryCacheOptions());

        Assert.True(await SecurityStamps.IsCurrentAsync(db, cache, Validate(token)));

        // Changed behind the cache's back: the cached stamp still answers, proving a request costs no query.
        user.SecurityStamp = Guid.NewGuid();
        await db.SaveChangesAsync();
        Assert.True(await SecurityStamps.IsCurrentAsync(db, cache, Validate(token)));
    }

    [Fact]
    public async Task Token_IsRejectedAfterRotation_AndTheCacheIsInvalidatedByIt()
    {
        using var db = TestDbContextFactory.Create();
        var (user, oldToken) = await UserWithTokenAsync(db, "stamp2@example.com");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        Assert.True(await SecurityStamps.IsCurrentAsync(db, cache, Validate(oldToken))); // now cached

        Guid? rotated = await SecurityStamps.RotateAsync(db, cache, user.Id);

        Assert.NotNull(rotated);
        Assert.False(await SecurityStamps.IsCurrentAsync(db, cache, Validate(oldToken)));
        Assert.True(await SecurityStamps.IsCurrentAsync(db, cache, Validate(Jwt.IssueToken(await db.Users.SingleAsync()))));
    }

    [Fact]
    public async Task Token_IsRejectedAfterPasswordReset_AndTheResetsOwnTokenWorks()
    {
        using var db = TestDbContextFactory.Create();
        var (_, oldToken) = await UserWithTokenAsync(db, "stamp3@example.com");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        Assert.True(await SecurityStamps.IsCurrentAsync(db, cache, Validate(oldToken)));
        var queue = new EmailQueue();
        await AuthEndpoints.ForgotPasswordAsync(new ForgotPasswordRequest("stamp3@example.com"), db, queue, Config);
        string code = TestEmails.TakeCode(queue);
        HttpResponse httpResponse = NewResponse();

        await AuthEndpoints.ResetPasswordAsync(new ResetPasswordRequest("stamp3@example.com", code, "new-password-1"), httpResponse, db, Jwt, Config, cache);

        Assert.False(await SecurityStamps.IsCurrentAsync(db, cache, Validate(oldToken)));
        string newToken = SetCookies(httpResponse).Split($"{AuthCookies.AccessCookie}=")[1].Split(';')[0];
        Assert.True(await SecurityStamps.IsCurrentAsync(db, cache, Validate(Uri.UnescapeDataString(newToken))));
    }

    [Fact]
    public async Task Token_OfADeletedUser_IsRejected_EvenAfterItWasCached()
    {
        using var db = TestDbContextFactory.Create();
        var (user, token) = await UserWithTokenAsync(db, "stamp4@example.com");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        Assert.True(await SecurityStamps.IsCurrentAsync(db, cache, Validate(token)));

        db.Users.Remove(user);
        await db.SaveChangesAsync();
        Assert.Null(await SecurityStamps.RotateAsync(db, cache, user.Id)); // what account deletion does: drops the cached stamp too

        Assert.False(await SecurityStamps.IsCurrentAsync(db, cache, Validate(token)));
    }

    [Fact]
    public async Task Token_WithoutAStampClaim_IsRejected()
    {
        using var db = TestDbContextFactory.Create();
        var (user, _) = await UserWithTokenAsync(db, "stamp5@example.com");
        using var cache = new MemoryCache(new MemoryCacheOptions());

        Assert.False(await SecurityStamps.IsCurrentAsync(db, cache, TestPrincipal.For(user.Id, stamp: null)));
    }
}
