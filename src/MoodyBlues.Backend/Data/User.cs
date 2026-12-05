namespace MoodyBlues.Backend.Data;

/// <summary>
/// A dashboard account. Registers/logs in via <see cref="MoodyBlues.Backend.Auth.AuthEndpoints"/>
/// and owns zero or more <see cref="Project"/> rows.
/// </summary>
public sealed class User
{
    public required Guid Id { get; set; }

    /// <summary>Stored lowercased -- comparisons/uniqueness are case-insensitive.</summary>
    public required string Email { get; set; }

    /// <summary>PBKDF2 hash, encoded as "{iterations}.{saltBase64}.{hashBase64}" (see <see cref="MoodyBlues.Backend.Auth.PasswordHasher"/>).</summary>
    public required string PasswordHash { get; set; }

    /// <summary>
    /// Changes whenever the account's existing sessions must stop working (password reset, sign out
    /// everywhere, suspension, role change). Every access token carries the value it was issued with and is
    /// refused once it no longer matches (<see cref="MoodyBlues.Backend.Auth.SecurityStamps"/>).
    /// </summary>
    public Guid SecurityStamp { get; set; } = Guid.NewGuid();

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>
    /// Whether the account administers the service. Not a user-editable setting: the configured
    /// <c>MOODYBLUES_ADMIN_EMAIL</c> account is the one admin, and <see cref="Admin.AdminBootstrap"/> enforces that at every startup.
    /// </summary>
    public UserRole Role { get; set; } = UserRole.User;

    /// <summary>Set while an admin has suspended the account: it cannot sign in or refresh, and its project keys are refused.</summary>
    public DateTime? SuspendedAtUtc { get; set; }

    /// <summary>Why it was suspended, shown to the account's owner when sign-in is refused.</summary>
    public string? SuspendedReason { get; set; }

    /// <summary>
    /// When the account accepted the terms of service (at registration or when accepting an invitation). Null for accounts that
    /// predate the terms and for the configured admin account, which is created from configuration.
    /// </summary>
    public DateTime? TermsAcceptedAtUtc { get; set; }

    /// <summary>When the account last signed in (password, or the emailed code for the admin).</summary>
    public DateTime? LastLoginAtUtc { get; set; }

    /// <summary>When the retention warning email was last sent to this account; at most one every 7 days.</summary>
    public DateTime? RetentionWarningSentAtUtc { get; set; }

    public bool IsSuspended => SuspendedAtUtc is not null;

    public bool IsAdmin => Role == UserRole.Admin;
}

public enum UserRole
{
    User = 0,
    Admin = 1,
}
