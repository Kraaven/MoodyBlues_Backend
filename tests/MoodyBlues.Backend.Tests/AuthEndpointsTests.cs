using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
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

    private static string SetCookies(HttpResponse response) => string.Join("\n", response.Headers.SetCookie.ToArray());

    /// <summary>Registers through the whole two-step flow and returns the sign-in response.</summary>
    public static async Task<IResult> RegisterAndVerifyAsync(MoodyBluesDbContext db, string email, string password, HttpResponse? response = null)
    {
        var queue = new EmailQueue();
        await AuthEndpoints.RegisterAsync(new RegisterRequest(email, password), db, queue, Config, new AccountExistsThrottle());
        string code = TestEmails.TakeCode(queue);
        return await AuthEndpoints.VerifyRegistrationAsync(new VerifyRegistrationRequest(email, code), response ?? NewResponse(), db, Jwt, Config);
    }

    [Fact]
    public async Task Register_SendsACode_AndCreatesNoUserYet()
    {
        using var db = TestDbContextFactory.Create();
        var queue = new EmailQueue();

        var result = await AuthEndpoints.RegisterAsync(new RegisterRequest("New.User@Example.com", "supersecret1"), db, queue, Config, new AccountExistsThrottle());
        var (statusCode, body) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(202, statusCode);
        Assert.Contains("\"email\":\"new.user@example.com\"", body);
        Assert.Contains("\"resendAfterSeconds\":60", body);
        Assert.Empty(db.Users);
        Assert.Empty(db.RefreshTokens);
        EmailCode stored = Assert.Single(db.EmailCodes);
        Assert.NotNull(stored.PendingPasswordHash);
        Assert.NotEqual("supersecret1", stored.PendingPasswordHash);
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
        await AuthEndpoints.RegisterAsync(new RegisterRequest("a@example.com", "supersecret1"), db, queue, Config, new AccountExistsThrottle());
        string code = TestEmails.TakeCode(queue);
        string wrong = code == "000000" ? "000001" : "000000";

        var result = await AuthEndpoints.VerifyRegistrationAsync(new VerifyRegistrationRequest("a@example.com", wrong), NewResponse(), db, Jwt, Config);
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
        await AuthEndpoints.RegisterAsync(new RegisterRequest("race@example.com", "supersecret1"), db, queue, Config, new AccountExistsThrottle());
        string code = TestEmails.TakeCode(queue);
        db.Users.Add(new User { Id = Guid.NewGuid(), Email = "race@example.com", PasswordHash = PasswordHasher.Hash("other-password"), CreatedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var result = await AuthEndpoints.VerifyRegistrationAsync(new VerifyRegistrationRequest("race@example.com", code), NewResponse(), db, Jwt, Config);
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
            var result = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.RegisterAsync(new RegisterRequest("victim@example.com", "anotherpass"), db, queue, Config, throttle));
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
    public async Task Register_AgainWithinCooldown_LatestPasswordWins_WithoutAnotherEmail()
    {
        using var db = TestDbContextFactory.Create();
        var queue = new EmailQueue();
        var throttle = new AccountExistsThrottle();

        await AuthEndpoints.RegisterAsync(new RegisterRequest("twice@example.com", "first-password"), db, queue, Config, throttle);
        string code = TestEmails.TakeCode(queue);
        var second = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.RegisterAsync(new RegisterRequest("twice@example.com", "second-password"), db, queue, Config, throttle));

        Assert.Equal(202, second.StatusCode);
        Assert.Empty(TestEmails.Drain(queue));

        await AuthEndpoints.VerifyRegistrationAsync(new VerifyRegistrationRequest("twice@example.com", code), NewResponse(), db, Jwt, Config);
        User user = await db.Users.SingleAsync(u => u.Email == "twice@example.com");
        Assert.True(PasswordHasher.Verify("second-password", user.PasswordHash));
        Assert.False(PasswordHasher.Verify("first-password", user.PasswordHash));
    }

    [Fact]
    public async Task Register_ExistingEmail_AnswersIdentically_AndStoresNoCode()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "dup@example.com", "supersecret1");
        int codesBefore = db.EmailCodes.Count();
        var queue = new EmailQueue();

        var fresh = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.RegisterAsync(new RegisterRequest("other@example.com", "anotherpass"), db, new EmailQueue(), Config, new AccountExistsThrottle()));
        var taken = await HttpResultTestHelpers.ExecuteAsync(await AuthEndpoints.RegisterAsync(new RegisterRequest("dup@example.com", "anotherpass"), db, queue, Config, new AccountExistsThrottle()));

        Assert.Equal(202, taken.StatusCode);
        Assert.Equal(fresh.StatusCode, taken.StatusCode);
        Assert.Equal(fresh.Body.Replace("other@", "dup@"), taken.Body);
        // No code (and so no pending password) for the taken address; it gets the notice email.
        Assert.Equal(codesBefore + 1, db.EmailCodes.Count());
        Assert.DoesNotContain(db.EmailCodes, c => c.Email == "dup@example.com" && c.PendingPasswordHash is not null && c.ConsumedAtUtc is null);
        EmailMessage email = Assert.Single(TestEmails.Drain(queue));
        Assert.Equal(EmailTemplates.AccountExists("dup@example.com").Subject, email.Subject);
        Assert.DoesNotMatch(@"\b\d{6}\b", email.TextBody);
        Assert.True(PasswordHasher.Verify("supersecret1", (await db.Users.SingleAsync(u => u.Email == "dup@example.com")).PasswordHash));
    }

    [Theory]
    [InlineData("not-an-email", "supersecret1")]
    [InlineData("valid@example.com", "short")]
    public async Task Register_InvalidInput_ReturnsBadRequest(string email, string password)
    {
        using var db = TestDbContextFactory.Create();
        var queue = new EmailQueue();

        var result = await AuthEndpoints.RegisterAsync(new RegisterRequest(email, password), db, queue, Config, new AccountExistsThrottle());
        var (statusCode, _) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(400, statusCode);
        Assert.Empty(TestEmails.Drain(queue));
    }

    [Fact]
    public async Task Login_CorrectPassword_SetsAuthCookies()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "login@example.com", "correct-password");
        HttpResponse httpResponse = NewResponse();

        var result = await AuthEndpoints.LoginAsync(new LoginRequest("login@example.com", "correct-password"), httpResponse, db, Jwt, Config);
        var response = await HttpResultTestHelpers.ExecuteAndDeserializeAsync<UserResponse>(result);

        Assert.Equal("login@example.com", response!.Email);
        Assert.Contains($"{AuthCookies.AccessCookie}=", SetCookies(httpResponse));
    }

    [Fact]
    public async Task Login_WrongPassword_ReturnsUnauthorized()
    {
        using var db = TestDbContextFactory.Create();
        await RegisterAndVerifyAsync(db, "login2@example.com", "correct-password");

        var result = await AuthEndpoints.LoginAsync(new LoginRequest("login2@example.com", "wrong-password"), NewResponse(), db, Jwt, Config);
        var (statusCode, body) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(401, statusCode);
        Assert.Contains(AuthEndpoints.LoginFailedMessage, body);
    }

    [Fact]
    public async Task Login_UnknownEmail_LooksLikeAWrongPassword()
    {
        using var db = TestDbContextFactory.Create();

        var result = await AuthEndpoints.LoginAsync(new LoginRequest("nobody@example.com", "whatever1"), NewResponse(), db, Jwt, Config);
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

        var result = await AuthEndpoints.ResetPasswordAsync(new ResetPasswordRequest("reset@example.com", code, "new-password-1"), httpResponse, db, Jwt, Config);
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
        string wrong = code == "000000" ? "000001" : "000000";

        var result = await AuthEndpoints.ResetPasswordAsync(new ResetPasswordRequest("reset2@example.com", wrong, "new-password-1"), NewResponse(), db, Jwt, Config);
        var (statusCode, body) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(400, statusCode);
        Assert.Contains(AuthEndpoints.WrongCodeMessage, body);
        Assert.True(PasswordHasher.Verify("old-password", (await db.Users.SingleAsync()).PasswordHash));
    }

    [Fact]
    public async Task Reset_ShortPassword_IsRefused()
    {
        using var db = TestDbContextFactory.Create();

        var result = await AuthEndpoints.ResetPasswordAsync(new ResetPasswordRequest("a@example.com", "123456", "short"), NewResponse(), db, Jwt, Config);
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
        string code = (await EmailCodes.IssueAsync(db, Config, "purpose@example.com", EmailCodePurpose.Register, "x"))!;

        var result = await AuthEndpoints.ResetPasswordAsync(new ResetPasswordRequest("purpose@example.com", code, "new-password-1"), NewResponse(), db, Jwt, Config);
        var (statusCode, _) = await HttpResultTestHelpers.ExecuteAsync(result);

        Assert.Equal(400, statusCode);
    }
}
