using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Logging;

namespace MoodyBlues.Backend.Auth;

/// <summary>
/// Dashboard accounts (security plan phase 3). Signing in sets two httpOnly cookies
/// (<see cref="AuthCookies"/>): a short-lived access token and a rotating refresh token.
/// <list type="bullet">
/// <item><c>POST /auth/register</c>, <c>POST /auth/register/verify</c>: create an account; <c>register</c> takes only the email and sends a code, <c>verify</c> takes the email, code and chosen password, creates the account and signs in.</item>
/// <item><c>POST /auth/login</c>: sign in with a password. For the admin account the password only starts the sign-in: it answers 202 and emails a code, and <c>POST /auth/login/verify</c> (password and code) finishes it.</item>
/// <item><c>POST /auth/password/forgot</c>, <c>POST /auth/password/reset</c>: reset a password with an emailed code.</item>
/// <item><c>POST /auth/refresh</c>: replace both cookies; the dashboard calls it when a request gets a 401.</item>
/// <item><c>POST /auth/logout</c>: revoke the refresh token and clear the cookies.</item>
/// <item><c>GET /auth/me</c>: who is signed in.</item>
/// </list>
/// Login answers the same way, and takes as long, for an unknown email as for a wrong password; repeated failures get 429.
/// A suspended account is refused at sign-in and refresh. Registration answers 403 while an admin has it closed (the default).
/// Register and forgot-password always answer 202, so neither reveals whether an address has an account.
/// </summary>
public static class AuthEndpoints
{
    private const int MinPasswordLength = 8;
    private const int MaxPasswordLength = 1024;

    public const string LoginFailedMessage = "Wrong email or password.";

    public const string RegistrationClosedMessage = "Registration is closed. Ask the administrator of this MoodyBlues server for an invitation.";

    public const string SuspendedMessage = "This account has been suspended.";

    public const string TermsRequiredMessage = "You must accept the terms of service to create an account.";

    public const string WrongCodeMessage = "That code is wrong or has expired. Request a new one.";

    public static void Map(WebApplication app)
    {
        app.MapPost("/auth/register", RegisterAsync).RequireRateLimiting(Common.RateLimits.Email);
        app.MapPost("/auth/register/verify", VerifyRegistrationAsync).RequireRateLimiting(Common.RateLimits.Auth);
        app.MapPost("/auth/invite/accept", AcceptInviteAsync).RequireRateLimiting(Common.RateLimits.Auth);
        app.MapPost("/auth/login", LoginAsync).RequireRateLimiting(Common.RateLimits.Auth);
        app.MapPost("/auth/login/verify", LoginVerifyAsync).RequireRateLimiting(Common.RateLimits.Auth);
        app.MapPost("/auth/password/forgot", ForgotPasswordAsync).RequireRateLimiting(Common.RateLimits.Email);
        app.MapPost("/auth/password/reset", ResetPasswordAsync).RequireRateLimiting(Common.RateLimits.Auth);
        app.MapPost("/auth/refresh", RefreshAsync).RequireRateLimiting(Common.RateLimits.Ingest);
        app.MapPost("/auth/logout", LogoutAsync);
        app.MapGet("/auth/me", MeAsync).RequireAuthorization();
    }

    /// <summary>
    /// Starts registration: emails a code (or, for an address that already has an account, a notice).
    /// No password is taken or stored here: the account, and its password, come from
    /// <see cref="VerifyRegistrationAsync"/>, so nobody can pre-seed the password of an address they do not control. Public so tests can call it directly.
    /// </summary>
    public static async Task<IResult> RegisterAsync(
        RegisterRequest request,
        MoodyBluesDbContext db,
        EmailQueue emails,
        ServerConfig config,
        AccountExistsThrottle accountExists)
    {
        if (!await RegistrationOpenAsync(db))
        {
            return Results.Json(RegistrationClosedMessage, statusCode: StatusCodes.Status403Forbidden);
        }

        if (!TryNormalizeEmail(request.Email, out string email))
        {
            return Results.BadRequest("A valid email is required.");
        }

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
            string? code = await EmailCodes.IssueAsync(db, config, email, EmailCodePurpose.Register);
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
        if (!await RegistrationOpenAsync(db))
        {
            return Results.Json(RegistrationClosedMessage, statusCode: StatusCodes.Status403Forbidden);
        }

        // Checked before the code, so a bad password does not burn a guess on the code.
        if (!IsValidPassword(request.Password))
        {
            return Results.BadRequest(PasswordLengthMessage);
        }

        if (!request.AcceptTerms)
        {
            return Results.BadRequest(TermsRequiredMessage);
        }

        // Hash before checking the code, so a wrong code is not measurably faster than a right one.
        string passwordHash = PasswordHasher.Hash(request.Password);
        if (!TryNormalizeEmail(request.Email, out string email) ||
            await EmailCodes.VerifyAsync(db, config, email, EmailCodePurpose.Register, request.Code) is null)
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
            PasswordHash = passwordHash,
            CreatedAtUtc = DateTime.UtcNow,
            TermsAcceptedAtUtc = DateTime.UtcNow,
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

    /// <summary>
    /// Finishes an invitation: the emailed code (<see cref="EmailCodePurpose.Invite"/>, valid 72 hours) proves control of the address, the
    /// person chooses their password and accepts the terms, and they are signed in. Only an account that has not accepted the terms
    /// yet can be entered this way, so an old invitation code cannot be used to take over an account that is already in use.
    /// Public so tests can call it directly.
    /// </summary>
    public static async Task<IResult> AcceptInviteAsync(
        AcceptInviteRequest request,
        HttpResponse response,
        MoodyBluesDbContext db,
        JwtTokenService jwt,
        ServerConfig config,
        IMemoryCache cache)
    {
        if (!IsValidPassword(request.Password))
        {
            return Results.BadRequest(PasswordLengthMessage);
        }

        if (!request.AcceptTerms)
        {
            return Results.BadRequest(TermsRequiredMessage);
        }

        // Hash before checking the code, so a wrong code is not measurably faster than a right one.
        string passwordHash = PasswordHasher.Hash(request.Password);
        if (!TryNormalizeEmail(request.Email, out string email) ||
            await EmailCodes.VerifyAsync(db, config, email, EmailCodePurpose.Invite, request.Code) is null)
        {
            return Results.BadRequest(WrongCodeMessage);
        }

        User? user = await db.Users.FirstOrDefaultAsync(u => u.Email == email);
        if (user is null || user.TermsAcceptedAtUtc is not null)
        {
            return Results.BadRequest(WrongCodeMessage);
        }

        if (user.IsSuspended)
        {
            return SuspendedResult(user);
        }

        user.PasswordHash = passwordHash;
        user.TermsAcceptedAtUtc = DateTime.UtcNow;
        await SecurityStamps.RotateAsync(db, cache, user.Id);
        ConsoleLog.Info($"Invitation accepted by account {user.Id}.");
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
        ServerConfig config,
        IMemoryCache cache)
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

        if (user.IsSuspended)
        {
            return SuspendedResult(user);
        }

        // The new stamp (saved together with the password) ends every access token issued before the reset;
        // the sign-in below issues its token after it, so it carries the new one.
        user.PasswordHash = passwordHash;
        await SecurityStamps.RotateAsync(db, cache, user.Id);
        await RefreshTokens.RevokeAllAsync(db, user.Id);
        ConsoleLog.Info($"Password reset for account {user.Id}.");

        // The emailed code alone must not open the admin dashboard: the admin signs in with password and code.
        if (user.IsAdmin)
        {
            return Results.Ok(new PasswordResetNoSignInResponse(SignInRequired: true, user.Email));
        }

        return await SignInAsync(response, db, jwt, config, user);
    }

    /// <summary>
    /// Signs in with a password, throttled per (email, client IP) and per email (<see cref="LoginThrottle"/>).
    /// A blocked caller gets 429 with the time left; a wrong password and an unknown email both get the same
    /// 401 after the same amount of work. A suspended account gets 403 with the reason, but only after its
    /// password was right. The admin account is not signed in by its password: a code is emailed (<see cref="EmailCodePurpose.AdminLogin"/>),
    /// the answer is 202 <see cref="AdminOtpRequiredResponse"/>, and <see cref="LoginVerifyAsync"/> finishes the sign-in.
    /// Public so it can be exercised directly in tests without a live Postgres.
    /// </summary>
    public static async Task<IResult> LoginAsync(
        LoginRequest request,
        HttpContext httpContext,
        MoodyBluesDbContext db,
        JwtTokenService jwt,
        ServerConfig config,
        LoginThrottle throttle,
        EmailQueue emails)
    {
        (User? user, IResult? failure) = await CheckPasswordAsync(request.Email, request.Password, httpContext, db, config, throttle);
        if (user is null)
        {
            return failure!;
        }

        if (user.IsAdmin)
        {
            // A code still inside its resend cooldown is not replaced (IssueAsync answers null); the one already sent works.
            string? code = await EmailCodes.IssueAsync(db, config, user.Email, EmailCodePurpose.AdminLogin);
            if (code is not null)
            {
                emails.Enqueue(EmailTemplates.AdminLoginCode(user.Email, code));
            }

            return Results.Accepted(null, new AdminOtpRequiredResponse(OtpRequired: true, user.Email, (int)EmailCodes.ResendCooldown.TotalSeconds));
        }

        return await SignInAsync(httpContext.Response, db, jwt, config, user);
    }

    /// <summary>
    /// Finishes the admin's sign-in: the password is checked again (same throttle as <see cref="LoginAsync"/>), then the
    /// emailed code. A wrong or expired code gets the same 400 as every other code flow; any other account gets the
    /// ordinary 401, since only the admin has a second step. Public so tests can call it directly.
    /// </summary>
    public static async Task<IResult> LoginVerifyAsync(
        LoginVerifyRequest request,
        HttpContext httpContext,
        MoodyBluesDbContext db,
        JwtTokenService jwt,
        ServerConfig config,
        LoginThrottle throttle)
    {
        (User? user, IResult? failure) = await CheckPasswordAsync(request.Email, request.Password, httpContext, db, config, throttle);
        if (user is null)
        {
            return failure!;
        }

        if (!user.IsAdmin)
        {
            return Results.Json(LoginFailedMessage, statusCode: StatusCodes.Status401Unauthorized);
        }

        if (await EmailCodes.VerifyAsync(db, config, user.Email, EmailCodePurpose.AdminLogin, request.Code) is null)
        {
            return Results.BadRequest(WrongCodeMessage);
        }

        AuditLog.Add(db, user.Id, AuditLog.AdminLogin, user.Id.ToString(), "admin signed in");
        return await SignInAsync(httpContext.Response, db, jwt, config, user);
    }

    /// <summary>
    /// The password check shared by both steps of a sign-in: the throttle, the equal-work answers for an unknown email or a
    /// wrong password, and the suspension refusal. Returns the user when the password is right and the account may sign in,
    /// otherwise the failure to answer with.
    /// </summary>
    private static async Task<(User? User, IResult? Failure)> CheckPasswordAsync(
        string? rawEmail,
        string? rawPassword,
        HttpContext httpContext,
        MoodyBluesDbContext db,
        ServerConfig config,
        LoginThrottle throttle)
    {
        string email = rawEmail?.Trim().ToLowerInvariant() ?? string.Empty;
        string password = rawPassword ?? string.Empty;
        if (password.Length > MaxPasswordLength || email.Length > 320)
        {
            return (null, Results.Json(LoginFailedMessage, statusCode: StatusCodes.Status401Unauthorized));
        }

        string client = RateLimits.ClientKey(httpContext, config.TrustCloudflare);

        // A blocked caller still pays for a full hash, so the timing of a 429 matches that of a 401 and does
        // not tell anyone whether the email has an account.
        TimeSpan? blockedFor = throttle.BlockedFor(email, client);
        User? user = await db.Users.FirstOrDefaultAsync(u => u.Email == email);
        bool passwordOk;
        if (user is null)
        {
            PasswordHasher.VerifyDummy(password);
            passwordOk = false;
        }
        else
        {
            passwordOk = PasswordHasher.Verify(password, user.PasswordHash);
        }

        if (blockedFor is { } wait)
        {
            int minutes = Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes));
            ConsoleLog.Warn($"Login blocked for {client}: too many failed attempts (retry in {minutes} min).");
            httpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return (null, Results.Json(
                $"Too many sign-in attempts. Try again in {minutes} {(minutes == 1 ? "minute" : "minutes")}, or reset your password by email.",
                statusCode: StatusCodes.Status429TooManyRequests));
        }

        if (!passwordOk)
        {
            throttle.RecordFailure(email, client);
            return (null, Results.Json(LoginFailedMessage, statusCode: StatusCodes.Status401Unauthorized));
        }

        throttle.Reset(email, client);
        if (user!.IsSuspended)
        {
            return (null, SuspendedResult(user));
        }

        return (user, null);
    }

    private static IResult SuspendedResult(User user) => Results.Json(
        string.IsNullOrWhiteSpace(user.SuspendedReason) ? SuspendedMessage : $"{SuspendedMessage} Reason: {user.SuspendedReason}",
        statusCode: StatusCodes.Status403Forbidden);

    private static async Task<bool> RegistrationOpenAsync(MoodyBluesDbContext db) =>
        await db.AppSettings.AsNoTracking().Select(a => a.RegistrationOpen).FirstOrDefaultAsync();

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
        if (user.IsSuspended)
        {
            // Suspension also rotates the stamp and revokes the tokens; this covers a refresh that raced it.
            await RefreshTokens.RevokeAllAsync(db, user.Id);
            AuthCookies.Clear(response, config);
            return Results.Json(
                string.IsNullOrWhiteSpace(user.SuspendedReason) ? SuspendedMessage : $"{SuspendedMessage} Reason: {user.SuspendedReason}",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        AuthCookies.Set(response, config, jwt.IssueToken(user), token.Token, token.ExpiresAtUtc);
        return Results.Ok(new UserResponse(user.Id, user.Email, user.IsAdmin));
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
        // Saved together with the new refresh token.
        user.LastLoginAtUtc = DateTime.UtcNow;
        RefreshTokens.Issued refresh = await RefreshTokens.IssueAsync(db, config, user.Id);
        AuthCookies.Set(response, config, jwt.IssueToken(user), refresh.Token, refresh.ExpiresAtUtc);
        return Results.Ok(new UserResponse(user.Id, user.Email, user.IsAdmin));
    }

    internal static string PasswordLengthMessage => $"Password must be {MinPasswordLength} to {MaxPasswordLength} characters.";

    internal static bool IsValidPassword(string? password) =>
        !string.IsNullOrWhiteSpace(password) && password.Length >= MinPasswordLength && password.Length <= MaxPasswordLength;

    private static IResult Pending(string email) =>
        Results.Accepted(null, new PendingVerificationResponse(email, (int)EmailCodes.ResendCooldown.TotalSeconds));

    /// <summary>Trims and lowercases; false when it is not plausibly an email address.</summary>
    internal static bool TryNormalizeEmail(string? raw, out string email)
    {
        email = raw?.Trim().ToLowerInvariant() ?? string.Empty;
        return email.Length is > 0 and <= 320 && email.Contains('@') && !email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));
    }

    /// <summary>Public so tests can call it directly. The role comes from the database, so a change of admin shows at once.</summary>
    public static async Task<IResult> MeAsync(ClaimsPrincipal principal, MoodyBluesDbContext db)
    {
        if (!CurrentUser.TryGetUserId(principal, out Guid userId))
        {
            return Results.Unauthorized();
        }

        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.Email, u.Role }).FirstOrDefaultAsync();
        return user is null ? Results.Unauthorized() : Results.Ok(new UserResponse(userId, user.Email, user.Role == UserRole.Admin));
    }
}
