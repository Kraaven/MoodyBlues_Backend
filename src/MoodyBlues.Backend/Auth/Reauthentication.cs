using Microsoft.AspNetCore.Http;
using MoodyBlues.Backend.Common;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Auth;

/// <summary>
/// Re-checks the signed-in user's password before a destructive or security-sensitive action, with the sign-in throttle so the
/// endpoint cannot be used to guess a password. A wrong password is 403, not 401, because 401 makes the dashboard sign the user out.
/// </summary>
public static class Reauthentication
{
    public const string WrongPasswordMessage = "The password is wrong.";

    /// <summary>The error to answer with, or null when <paramref name="password"/> is the user's password.</summary>
    public static IResult? Check(
        string? password, HttpContext httpContext, User user, ServerConfig config, LoginThrottle throttle)
    {
        string client = RateLimits.ClientKey(httpContext, config.TrustCloudflare);
        TimeSpan? blocked = throttle.BlockedFor(user.Email, client);
        bool ok = !string.IsNullOrEmpty(password) && password.Length <= 1024 && PasswordHasher.Verify(password, user.PasswordHash);
        if (blocked is { } wait)
        {
            return Results.Json(
                $"Too many wrong passwords. Try again in {Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))} minute(s).",
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        if (!ok)
        {
            throttle.RecordFailure(user.Email, client);
            return Results.Json(WrongPasswordMessage, statusCode: StatusCodes.Status403Forbidden);
        }

        throttle.Reset(user.Email, client);
        return null;
    }
}
