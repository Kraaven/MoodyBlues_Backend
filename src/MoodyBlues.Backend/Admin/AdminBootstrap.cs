using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;
using MoodyBlues.Backend.Logging;

namespace MoodyBlues.Backend.Admin;

/// <summary>
/// Makes the accounts match the configuration at startup, after the migrations. The admin is defined by
/// <c>MOODYBLUES_ADMIN_EMAIL</c> and nothing else: that account is created when missing (with
/// <c>MOODYBLUES_ADMIN_PASSWORD</c>) and made an admin, and every other account is a plain user, so there is
/// no way to become an admin through the application, and changing the setting moves the role at the next start.
/// The settings row is created too, so the admin dashboard has something to edit.
/// </summary>
public static class AdminBootstrap
{
    public static async Task ApplyAsync(MoodyBluesDbContext db, ServerConfig config)
    {
        if (!await db.AppSettings.AnyAsync())
        {
            db.AppSettings.Add(new AppSettings { UpdatedAtUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        string? adminEmail = config.AdminEmail;
        if (string.IsNullOrEmpty(adminEmail))
        {
            ConsoleLog.Warn("MOODYBLUES_ADMIN_EMAIL is not set: there is no admin account and the admin dashboard is unavailable.");
        }

        List<User> wrongAdmins = await db.Users.Where(u => u.Role == UserRole.Admin && u.Email != adminEmail).ToListAsync();
        foreach (User demoted in wrongAdmins)
        {
            demoted.Role = UserRole.User;
            demoted.SecurityStamp = Guid.NewGuid(); // ends tokens that still carry the admin role claim
            ConsoleLog.Warn($"Account {demoted.Id} is no longer the configured admin and was made a plain user.");
        }

        if (!string.IsNullOrEmpty(adminEmail))
        {
            User? admin = await db.Users.FirstOrDefaultAsync(u => u.Email == adminEmail);
            if (admin is null)
            {
                if (string.IsNullOrEmpty(config.AdminPassword))
                {
                    throw new InvalidOperationException(
                        "MOODYBLUES_ADMIN_PASSWORD must be set: MOODYBLUES_ADMIN_EMAIL names an account that does not exist yet, and it is created with that password.");
                }

                admin = new User
                {
                    Id = Guid.NewGuid(),
                    Email = adminEmail,
                    PasswordHash = PasswordHasher.Hash(config.AdminPassword),
                    CreatedAtUtc = DateTime.UtcNow,
                    Role = UserRole.Admin,
                };
                db.Users.Add(admin);
                ConsoleLog.Info($"Created the admin account {admin.Id}.");
            }
            else if (admin.Role != UserRole.Admin)
            {
                admin.Role = UserRole.Admin;
                admin.SuspendedAtUtc = null;
                admin.SuspendedReason = null;
                ConsoleLog.Info($"Account {admin.Id} is the configured admin and was made an admin.");
            }
        }

        await db.SaveChangesAsync();
    }
}
