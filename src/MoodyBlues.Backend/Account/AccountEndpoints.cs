using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MoodyBlues.Backend.Admin;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Email;
using MoodyBlues.Backend.Ingest;
using MoodyBlues.Backend.Logging;
using MoodyBlues.Backend.Scenes;
using MoodyBlues.Backend.Storage;

namespace MoodyBlues.Backend.Account;

/// <summary>
/// Account self-service, <c>/api/account</c>. Every route needs a signed-in user and shares the sign-in rate limit; every change
/// writes an audit entry. Actions that could lock the owner out or destroy data repeat the password (a wrong one answers 403,
/// because 401 makes the dashboard sign the user out). The configured admin account cannot change its email or delete itself
/// here: it is defined by <c>MOODYBLUES_ADMIN_EMAIL</c> (409).
/// <list type="bullet">
/// <item><c>GET /api/account</c>: email, dates, usage and limits.</item>
/// <item><c>PUT /api/account/password</c>: change the password; every other device is signed out, this one stays, a notice is emailed.</item>
/// <item><c>POST /api/account/email</c> and <c>/email/verify</c>: change the email, confirmed by a code sent to the new address; the old address gets a notice.</item>
/// <item><c>POST /api/account/sign-out-everywhere</c>: revoke every sign-in, this one too.</item>
/// <item><c>GET /api/account/export</c>: a zip of the account's data, streamed.</item>
/// <item><c>POST /api/account/delete</c>: delete the account and everything it owns.</item>
/// </list>
/// </summary>
public static class AccountEndpoints
{
    public const string AdminEmailLockedMessage =
        "The admin account's email is set by the server configuration (MOODYBLUES_ADMIN_EMAIL) and cannot be changed here.";

    public const string AdminDeleteMessage = "The admin account cannot be deleted.";

    public const string ExportRunningMessage = "An export of this account is already being prepared. Wait for it to finish.";

    /// <summary>Accounts whose export is being written right now: one at a time each, since an export holds a worker thread.</summary>
    private static readonly ConcurrentDictionary<Guid, byte> ExportsRunning = new();

    public static void Map(WebApplication app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/account")
            .RequireAuthorization();

        group.MapGet("/", GetAsync).RequireRateLimiting(RateLimits.AccountRead);
        group.MapPut("/password", ChangePasswordAsync).RequireRateLimiting(RateLimits.AccountWrite);
        group.MapPost("/email", RequestEmailChangeAsync).RequireRateLimiting(RateLimits.AccountWrite);
        group.MapPost("/email/verify", VerifyEmailChangeAsync).RequireRateLimiting(RateLimits.AccountWrite);
        group.MapPost("/sign-out-everywhere", SignOutEverywhereAsync).RequireRateLimiting(RateLimits.AccountWrite);
        group.MapGet("/export", ExportAsync).RequireRateLimiting(RateLimits.AccountExport);
        group.MapPost("/delete", DeleteAsync).RequireRateLimiting(RateLimits.AccountWrite);
    }

    private static Guid? UserIdOf(ClaimsPrincipal principal) => CurrentUser.TryGetUserId(principal, out Guid id) ? id : null;

    private static async Task<User?> FindUserAsync(ClaimsPrincipal principal, MoodyBluesDbContext db) =>
        UserIdOf(principal) is { } id ? await db.Users.FirstOrDefaultAsync(u => u.Id == id) : null;

    private static bool IsConfiguredAdmin(User user, ServerConfig config) =>
        user.IsAdmin || (!string.IsNullOrEmpty(config.AdminEmail) && user.Email == config.AdminEmail);

    /// <summary>Public so tests can call it directly.</summary>
    public static async Task<IResult> GetAsync(ClaimsPrincipal principal, MoodyBluesDbContext db, IMemoryCache cache)
    {
        User? user = await FindUserAsync(principal, db);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        AccountUsage usage = await ProjectUsage.ForUserAsync(db, user.Id);
        EffectiveLimits limits = await Limits.ForUserAsync(db, cache, user.Id);
        return Results.Ok(new AccountResponse(
            user.Email,
            user.IsAdmin,
            user.CreatedAtUtc,
            user.TermsAcceptedAtUtc,
            new AccountUsageSummary(usage.Projects, usage.StorageBytes, usage.RecordingSessions, usage.SessionsToday, usage.RecordedBytesToday),
            new AccountLimitsSummary(
                limits.StorageBytes, limits.MaxProjects, limits.MaxConcurrentRecordings, limits.MaxSessionsPerDay, limits.MaxRecordedBytesPerDay,
                limits.MaxSessionMinutes, limits.MaxSessionBytes, limits.MaxSceneUploadBytes, limits.MaxRevisionsPerScene, limits.RetentionDays)));
    }

    /// <summary>
    /// Changes the password after checking the current one. The new security stamp ends every access token and all refresh tokens are
    /// revoked, so every other device must sign in again; this browser gets a fresh sign-in (new cookies) and stays signed in.
    /// The account's address is emailed a notice. Public so tests can call it directly.
    /// </summary>
    public static async Task<IResult> ChangePasswordAsync(
        ChangePasswordRequest request,
        HttpContext httpContext,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db,
        IMemoryCache cache,
        JwtTokenService jwt,
        ServerConfig config,
        LoginThrottle throttle,
        EmailQueue emails)
    {
        User? user = await FindUserAsync(principal, db);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (!AuthEndpoints.IsValidPassword(request.NewPassword))
        {
            return Results.BadRequest(AuthEndpoints.PasswordLengthMessage);
        }

        if (Reauthentication.Check(request.CurrentPassword, httpContext, user, config, throttle) is { } denied)
        {
            return denied;
        }

        user.PasswordHash = PasswordHasher.Hash(request.NewPassword);
        AuditLog.Add(db, user.Id, AuditLog.AccountPasswordChange, user.Id.ToString(), "password changed; other sign-ins revoked");
        await SecurityStamps.RotateAsync(db, cache, user.Id);
        await RefreshTokens.RevokeAllAsync(db, user.Id);
        emails.Enqueue(EmailTemplates.PasswordChanged(user.Email));

        await SignInThisBrowserAsync(httpContext.Response, db, jwt, config, user);
        return Results.Ok(new UserResponse(user.Id, user.Email, user.IsAdmin));
    }

    /// <summary>
    /// First step of an email change: after checking the password, emails a code to the new address. Answers 202 whether or not the
    /// address is free (a taken one is told by email instead, as at registration), so it does not reveal which addresses have accounts.
    /// </summary>
    public static async Task<IResult> RequestEmailChangeAsync(
        ChangeEmailRequest request,
        HttpContext httpContext,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db,
        ServerConfig config,
        LoginThrottle throttle,
        EmailQueue emails,
        AccountExistsThrottle accountExists)
    {
        User? user = await FindUserAsync(principal, db);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (IsConfiguredAdmin(user, config))
        {
            return Results.Conflict(AdminEmailLockedMessage);
        }

        if (!AuthEndpoints.TryNormalizeEmail(request.NewEmail, out string newEmail))
        {
            return Results.BadRequest("A valid email is required.");
        }

        if (newEmail == user.Email)
        {
            return Results.BadRequest("That is already your email address.");
        }

        if (Reauthentication.Check(request.Password, httpContext, user, config, throttle) is { } denied)
        {
            return denied;
        }

        if (await db.Users.AnyAsync(u => u.Email == newEmail))
        {
            if (accountExists.TryAcquire(newEmail))
            {
                emails.Enqueue(EmailTemplates.AccountExists(newEmail));
            }
        }
        else
        {
            string? code = await EmailCodes.IssueAsync(db, config, newEmail, EmailCodePurpose.ChangeEmail);
            if (code is not null)
            {
                emails.Enqueue(EmailTemplates.ChangeEmailCode(newEmail, code));
            }
        }

        AuditLog.Add(db, user.Id, AuditLog.AccountEmailChangeRequest, user.Id.ToString(), $"asked to change the email to {newEmail}");
        await db.SaveChangesAsync();
        return Results.Accepted(null, new PendingVerificationResponse(newEmail, (int)EmailCodes.ResendCooldown.TotalSeconds));
    }

    /// <summary>
    /// Second step: the code from the new address switches the account to it. The security stamp changes (the access token carries the
    /// email), this browser gets fresh cookies, and the OLD address is emailed a notice so a hijacked account cannot move silently.
    /// </summary>
    public static async Task<IResult> VerifyEmailChangeAsync(
        VerifyEmailChangeRequest request,
        HttpContext httpContext,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db,
        IMemoryCache cache,
        JwtTokenService jwt,
        ServerConfig config,
        EmailQueue emails)
    {
        User? user = await FindUserAsync(principal, db);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (IsConfiguredAdmin(user, config))
        {
            return Results.Conflict(AdminEmailLockedMessage);
        }

        if (!AuthEndpoints.TryNormalizeEmail(request.NewEmail, out string newEmail) ||
            await EmailCodes.VerifyAsync(db, config, newEmail, EmailCodePurpose.ChangeEmail, request.Code) is null)
        {
            return Results.BadRequest(AuthEndpoints.WrongCodeMessage);
        }

        if (await db.Users.AnyAsync(u => u.Email == newEmail))
        {
            // Taken in the meantime.
            return Results.BadRequest(AuthEndpoints.WrongCodeMessage);
        }

        string oldEmail = user.Email;
        user.Email = newEmail;
        AuditLog.Add(db, user.Id, AuditLog.AccountEmailChange, user.Id.ToString(), $"{oldEmail} -> {newEmail}");
        try
        {
            await SecurityStamps.RotateAsync(db, cache, user.Id);
        }
        catch (DbUpdateException)
        {
            // Lost a race with another account taking the address.
            return Results.BadRequest(AuthEndpoints.WrongCodeMessage);
        }

        emails.Enqueue(EmailTemplates.EmailChanged(oldEmail, newEmail));
        await SignInThisBrowserAsync(httpContext.Response, db, jwt, config, user);
        return Results.Ok(new UserResponse(user.Id, user.Email, user.IsAdmin));
    }

    /// <summary>Revokes every refresh token (this browser's too), rotates the stamp so access tokens stop working, and clears the cookies.</summary>
    public static async Task<IResult> SignOutEverywhereAsync(
        HttpContext httpContext, ClaimsPrincipal principal, MoodyBluesDbContext db, IMemoryCache cache, ServerConfig config)
    {
        User? user = await FindUserAsync(principal, db);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        AuditLog.Add(db, user.Id, AuditLog.AccountSignOutEverywhere, user.Id.ToString(), "every sign-in revoked");
        await SecurityStamps.RotateAsync(db, cache, user.Id);
        await RefreshTokens.RevokeAllAsync(db, user.Id);
        AuthCookies.Clear(httpContext.Response, config);
        return Results.NoContent();
    }

    /// <summary>
    /// A zip of the account's data (see <see cref="AccountExport"/>), streamed. One export per account at a time (409).
    /// </summary>
    public static async Task<IResult> ExportAsync(HttpContext httpContext, ClaimsPrincipal principal, MoodyBluesDbContext db, StoragePaths paths)
    {
        User? user = await FindUserAsync(principal, db);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (!ExportsRunning.TryAdd(user.Id, 0))
        {
            return Results.Conflict(ExportRunningMessage);
        }

        try
        {
            AccountExport.Plan plan = await AccountExport.BuildPlanAsync(db, paths, user);
            AuditLog.Add(db, user.Id, AuditLog.AccountExport, user.Id.ToString(), $"exported {plan.Files.Count} file(s)");
            await db.SaveChangesAsync();

            Guid id = user.Id;
            Stream zip = AccountExport.Stream(plan, httpContext.RequestAborted, () => ExportsRunning.TryRemove(id, out _));
            return Results.Stream(zip, "application/zip", $"moodyblues-export-{DateTime.UtcNow:yyyyMMdd}.zip");
        }
        catch
        {
            ExportsRunning.TryRemove(user.Id, out _);
            throw;
        }
    }

    /// <summary>
    /// Deletes the account and everything it owns (<see cref="AccountDeletion"/>): needs the password and the account's email typed
    /// to confirm. Its projects, scenes, sessions and files go, so its public share links stop working at once, and the cookies are cleared.
    /// </summary>
    public static async Task<IResult> DeleteAsync(
        DeleteAccountRequest request,
        HttpContext httpContext,
        ClaimsPrincipal principal,
        MoodyBluesDbContext db,
        IMemoryCache cache,
        StoragePaths paths,
        ActiveConnections connections,
        ServerConfig config,
        LoginThrottle throttle)
    {
        User? user = await FindUserAsync(principal, db);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (IsConfiguredAdmin(user, config))
        {
            return Results.Conflict(AdminDeleteMessage);
        }

        if (Reauthentication.Check(request.Password, httpContext, user, config, throttle) is { } denied)
        {
            return denied;
        }

        if (!string.Equals(request.ConfirmEmail?.Trim(), user.Email, StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest("Type your email address to confirm the deletion.");
        }

        DeletionResult result = await AccountDeletion.DeleteAsync(db, cache, paths, connections, user, user.Id, AuditLog.AccountDelete);
        AuthCookies.Clear(httpContext.Response, config);
        return Results.Ok(new DeleteResponse(result.Versions, result.Sessions, result.Bytes));
    }

    /// <summary>A new sign-in (refresh token family and both cookies) for the browser that just changed something about its account.</summary>
    private static async Task SignInThisBrowserAsync(HttpResponse response, MoodyBluesDbContext db, JwtTokenService jwt, ServerConfig config, User user)
    {
        RefreshTokens.Issued refresh = await RefreshTokens.IssueAsync(db, config, user.Id);
        AuthCookies.Set(response, config, jwt.IssueToken(user), refresh.Token, refresh.ExpiresAtUtc);
    }
}
