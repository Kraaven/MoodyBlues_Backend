namespace MoodyBlues.Backend.Data;

public enum EmailCodePurpose
{
    /// <summary>Proves the address belongs to whoever is creating an account.</summary>
    Register,

    /// <summary>Authorizes setting a new password.</summary>
    PasswordReset,

    /// <summary>The second step of an admin sign-in, after the password: proves the admin controls the admin mailbox.</summary>
    AdminLogin,

    /// <summary>Sent to the NEW address when a signed-in user changes their email: proves they control it.</summary>
    ChangeEmail,

    /// <summary>An admin's invitation: lets the invited person choose a password and accept the terms. Lives much longer than the other codes.</summary>
    Invite,
}

/// <summary>
/// A one-time 8-digit code emailed to prove control of an address (see
/// <see cref="MoodyBlues.Backend.Auth.EmailCodes"/>). Only an HMAC of the code is stored; eight digits
/// are guessable offline from a plain hash, so the HMAC key comes from the server secret.
/// </summary>
public sealed class EmailCode
{
    public required Guid Id { get; set; }

    /// <summary>Lowercased.</summary>
    public required string Email { get; set; }

    public required EmailCodePurpose Purpose { get; set; }

    public required string CodeHash { get; set; }

    /// <summary>Wrong guesses so far; the code stops working at <see cref="MoodyBlues.Backend.Auth.EmailCodes.MaxAttempts"/>.</summary>
    public int Attempts { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public DateTime? ConsumedAtUtc { get; set; }
}
