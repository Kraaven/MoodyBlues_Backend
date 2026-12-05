using System.Security.Claims;
using MoodyBlues.Backend.Auth;

namespace MoodyBlues.Backend.Tests;

/// <summary>Builds a fake authenticated <see cref="ClaimsPrincipal"/> -- mirrors what a validated JWT produces.</summary>
public static class TestPrincipal
{
    public static ClaimsPrincipal For(Guid userId, string email = "user@example.com", Guid? stamp = null)
    {
        var claims = new List<Claim>
        {
            new(JwtTokenService.UserIdClaimType, userId.ToString()),
            new(ClaimTypes.Email, email),
        };
        if (stamp is { } value)
        {
            claims.Add(new Claim(JwtTokenService.SecurityStampClaimType, value.ToString("N")));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "TestAuth"));
    }
}
