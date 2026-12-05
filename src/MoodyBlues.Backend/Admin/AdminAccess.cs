using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Admin;

/// <summary>The requirement of the <see cref="AdminAccess.Policy"/> policy: the signed-in account is an admin in the database right now.</summary>
public sealed class AdminRequirement : IAuthorizationRequirement;

/// <summary>
/// Decides the admin policy from the database, not from the token's role claim: the token can be up to its
/// lifetime old, and a change of <c>MOODYBLUES_ADMIN_EMAIL</c> (or a suspension) must apply to the next request.
/// A signed-in user who is not an admin gets 403 from the authorization middleware.
/// </summary>
public sealed class AdminAuthorizationHandler(MoodyBluesDbContext db) : AuthorizationHandler<AdminRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, AdminRequirement requirement)
    {
        if (await AdminAccess.IsAdminAsync(db, context.User))
        {
            context.Succeed(requirement);
        }
    }
}

public static class AdminAccess
{
    public const string Policy = "Admin";

    /// <summary>True when the principal's account exists, is an admin and is not suspended.</summary>
    public static async Task<bool> IsAdminAsync(MoodyBluesDbContext db, ClaimsPrincipal principal)
    {
        if (!CurrentUser.TryGetUserId(principal, out Guid userId))
        {
            return false;
        }

        return await db.Users.AnyAsync(u => u.Id == userId && u.Role == UserRole.Admin && u.SuspendedAtUtc == null);
    }
}
