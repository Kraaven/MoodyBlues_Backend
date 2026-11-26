using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Logging;

namespace MoodyBlues.Backend.Auth;

/// <summary>
/// Dashboard accounts (security plan phase 3). Signing in sets two httpOnly cookies
/// (<see cref="AuthCookies"/>): a short-lived access token and a rotating refresh token.
/// <list type="bullet">
/// <item><c>POST /auth/register</c>, <c>POST /auth/register/verify</c>: create an account; the address is proven by an emailed code, then the user is signed in.</item>
/// <item><c>POST /auth/login</c>: sign in with a password.</item>
/// <item><c>POST /auth/password/forgot</c>, <c>POST /auth/password/reset</c>: reset a password with an emailed code.</item>
/// <item><c>POST /auth/refresh</c>: replace both cookies; the dashboard calls it when a request gets a 401.</item>
/// <item><c>POST /auth/logout</c>: revoke the refresh token and clear the cookies.</item>
/// <item><c>GET /auth/me</c>: who is signed in.</item>
/// </list>
/// Login answers the same way, and takes as long, for an unknown email as for a wrong password.
/// Register and forgot-password always answer 202, so neither reveals whether an address has an account.
/// </summary>
public static class AuthEndpoints
{
    private const int MinPasswordLength = 8;
    private const int MaxPasswordLength = 1024;

    public const string LoginFailedMessage = "Wrong email or password.";

    public const string WrongCodeMessage = "That code is wrong or has expired. Request a new one.";

    public static void Map(WebApplication app)
    {
        app.MapPost("/auth/register", RegisterAsync).RequireRateLimiting(Common.RateLimits.Email);
        app.MapPost("/auth/register/verify", VerifyRegistrationAsync).RequireRateLimiting(Common.RateLimits.Auth);
        app.MapPost("/auth/login", LoginAsync).RequireRateLimiting(Common.RateLimits.Auth);
        app.MapPost("/auth/password/forgot", ForgotPasswordAsync).RequireRateLimiting(Common.RateLimits.Email);
        app.MapPost("/auth/password/reset", ResetPasswordAsync).RequireRateLimiting(Common.RateLimits.Auth);
        app.MapPost("/auth/refresh", RefreshAsync).RequireRateLimiting(Common.RateLimits.Ingest);
        app.MapPost("/auth/logout", LogoutAsync);
        app.MapGet("/auth/me", Me).RequireAuthorization();
    }

    /// <summary>
    /// Starts registration: emails a code (or, for an address that already has an account, a notice).
    /// The account is created by <see cref="VerifyRegistrationAsync"/>. Public so tests can call it directly.
    /// </summary>
    public static async Task<IResult> RegisterAsync(
        RegisterRequest request,
        MoodyBluesDbContext db,
        EmailQueue emails,
        ServerConfig config,
        AccountExistsThrottle accountExists)
    {
        if (!TryNormalizeEmail(request.Email, out string email))
        {
            return Results.BadRequest("A valid email is required.");
        }

        if (!IsValidPassword(request.Password))
        {
            return Results.BadRequest(PasswordLengthMessage);
        }

        // Hash first, so a taken email does not answer measurably faster than a new one.
        string passwordHash = PasswordHasher.Hash(request.Password);
        if (await db.Users.AnyAsync(u => u.Email == email))
        {
            // At most one notice per address per 15 minutes, or this endpoint could be used to spam a victim.
            if (accountExists.TryAcquire(email))
            {
                emails.Enqueue(EmailTemplates.AccountExists(email));
            }
        }
        else
        {
            string? code = await EmailCodes.IssueAsync(db, config, email, EmailCodePurpose.Register, passwordHash);
            if (code is not null)
            {
                emails.Enqueue(EmailTemplates.RegisterCode(email, code));
            }
        }

        return Pending(email);
    }

    /// <summary>Finishes registration with the emailed code, creates the account and signs in. Public so tests can call it directly.</summary>
    public static async Task<IResult> VerifyRegistrationAsync(
        VerifyRegistrationRequest request,
        HttpResponse response,
        MoodyBluesDbContext db,
        JwtTokenService jwt,
        ServerConfig config)
    {
        if (!TryNormalizeEmail(request.Email, out string email))
        {
            return Results.BadRequest(WrongCodeMessage);
        }

        EmailCode? verified = await EmailCodes.VerifyAsync(db, config, email, EmailCodePurpose.Register, request.Code);
        if (verified?.PendingPasswordHash is null)
        {
            return Results.BadRequest(WrongCodeMessage);
        }

        if (await db.Users.AnyAsync(u => u.Email == email))
        {
            // Created in the meantime.
            return Results.BadRequest(WrongCodeMessage);
        }

        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = email,
            PasswordHash = verified.PendingPasswordHash,
            CreatedAtUtc = DateTime.UtcNow,
        };

        db.Users.Add(user);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Lost a race with another registration of the same email.
            return Results.BadRequest(WrongCodeMessage);
        }

        ConsoleLog.Info($"Registered new account {user.Id}.");
        return await SignInAsync(response, db, jwt, config, user);
    }

    /// <summary>Emails a reset code if the address has an account; answers 202 either way. Public so tests can call it directly.</summary>
    public static async Task<IResult> ForgotPasswordAsync(
        ForgotPasswordRequest request,
        MoodyBluesDbContext db,
        EmailQueue emails,
        ServerConfig config)
    {
        if (!TryNormalizeEmail(request.Email, out string email))
        {
            return Results.BadRequest("A valid email is required.");
        }

        if (await db.Users.AnyAsync(u => u.Email == email))
        {
            string? code = await EmailCodes.IssueAsync(db, config, email, EmailCodePurpose.PasswordReset);
            if (code is not null)
            {
                emails.Enqueue(EmailTemplates.PasswordResetCode(email, code));
            }
        }

        return Pending(email);
    }

    /// <summary>Sets a new password with the emailed code, signs every other browser out and signs this one in. Public so tests can call it directly.</summary>
    public static async Task<IResult> ResetPasswordAsync(
        ResetPasswordRequest request,
        HttpResponse response,
        MoodyBluesDbContext db,
        JwtTokenService jwt,
        ServerConfig config)
    {
        if (!IsValidPassword(request.NewPassword))
        {
            return Results.BadRequest(PasswordLengthMessage);
        }

        // Hash before checking the code, so a wrong code is not measurably faster than a right one.
        string passwordHash = PasswordHasher.Hash(request.NewPassword);
        if (!TryNormalizeEmail(request.Email, out string email) ||
            await EmailCodes.VerifyAsync(db, config, email, EmailCodePurpose.PasswordReset, request.Code) is null)
        {
            return Results.BadRequest(WrongCodeMessage);
        }

        User? user = await db.Users.FirstOrDefaultAsync(u => u.Email == email);
        if (user is null)
        {
            return Results.BadRequest(WrongCodeMessage);
        }

        user.PasswordHash = passwordHash;
        await db.SaveChangesAsync();
        await RefreshTokens.RevokeAllAsync(db, user.Id);
        ConsoleLog.Info($"Password reset for account {user.Id}.");
        return await SignInAsync(response, db, jwt, config, user);
    }

    /// <summary>Public so it can be exercised directly in tests without a live Postgres.</summary>
    public static async Task<IResult> LoginAsync(
        LoginRequest request,
        HttpResponse response,
        MoodyBluesDbContext db,
        JwtTokenService jwt,
        ServerConfig config)
    {
        string email = request.Email?.Trim().ToLowerInvariant() ?? string.Empty;
        string password = request.Password ?? string.Empty;
        if (password.Length > MaxPasswordLength)
        {
            return Results.Json(LoginFailedMessage, statusCode: StatusCodes.Status401Unauthorized);
        }

        User? user = await db.Users.FirstOrDefaultAsync(u => u.Email == email);
        if (user is null)
        {
            PasswordHasher.VerifyDummy(password);
            return Results.Json(LoginFailedMessage, statusCode: StatusCodes.Status401Unauthorized);
        }

        if (!PasswordHasher.Verify(password, user.PasswordHash))
        {
            return Results.Json(LoginFailedMessage, statusCode: StatusCodes.Status401Unauthorized);
        }

        return await SignInAsync(response, db, jwt, config, user);
    }

    public static async Task<IResult> RefreshAsync(
        HttpRequest request,
        HttpResponse response,
        MoodyBluesDbContext db,
        JwtTokenService jwt,
        ServerConfig config)
    {
        var rotated = await RefreshTokens.RotateAsync(db, config, request.Cookies[AuthCookies.RefreshCookie]);
        if (rotated is null)
        {
            AuthCookies.Clear(response, config);
            return Results.Json("Your session expired. Sign in again.", statusCode: StatusCodes.Status401Unauthorized);
        }

        (User user, RefreshTokens.Issued token) = rotated.Value;
        AuthCookies.Set(response, config, jwt.IssueToken(user), token.Token, token.ExpiresAtUtc);
        return Results.Ok(new UserResponse(user.Id, user.Email));
    }

    public static async Task<IResult> LogoutAsync(HttpRequest request, HttpResponse response, MoodyBluesDbContext db, ServerConfig config)
    {
        await RefreshTokens.RevokeAsync(db, request.Cookies[AuthCookies.RefreshCookie]);
        AuthCookies.Clear(response, config);
        return Results.NoContent();
    }

    /// <summary>Starts a sign-in: a new refresh token family and both cookies.</summary>
    private static async Task<IResult> SignInAsync(HttpResponse response, MoodyBluesDbContext db, JwtTokenService jwt, ServerConfig config, User user)
    {
        RefreshTokens.Issued refresh = await RefreshTokens.IssueAsync(db, config, user.Id);
        AuthCookies.Set(response, config, jwt.IssueToken(user), refresh.Token, refresh.ExpiresAtUtc);
        return Results.Ok(new UserResponse(user.Id, user.Email));
    }

    private static string PasswordLengthMessage => $"Password must be {MinPasswordLength} to {MaxPasswordLength} characters.";

    private static bool IsValidPassword(string? password) =>
        !string.IsNullOrWhiteSpace(password) && password.Length >= MinPasswordLength && password.Length <= MaxPasswordLength;

    private static IResult Pending(string email) =>
        Results.Accepted(null, new PendingVerificationResponse(email, (int)EmailCodes.ResendCooldown.TotalSeconds));

    /// <summary>Trims and lowercases; false when it is not plausibly an email address.</summary>
    internal static bool TryNormalizeEmail(string? raw, out string email)
    {
        email = raw?.Trim().ToLowerInvariant() ?? string.Empty;
        return email.Length is > 0 and <= 320 && email.Contains('@') && !email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
    }

    private static IResult Me(ClaimsPrincipal principal)
    {
        if (!CurrentUser.TryGetUserId(principal, out Guid userId))
        {
            return Results.Unauthorized();
        }

        string email = principal.FindFirstValue(ClaimTypes.Email) ?? string.Empty;
        return Results.Ok(new UserResponse(userId, email));
    }
}
