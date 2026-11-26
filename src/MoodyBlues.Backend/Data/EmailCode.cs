namespace MoodyBlues.Backend.Data;

public enum EmailCodePurpose
{
    /// <summary>Proves the address belongs to whoever is creating an account.</summary>
    Register,

    /// <summary>Authorizes setting a new password.</summary>
    PasswordReset,
}

/// <summary>
/// A one-time 6-digit code emailed to prove control of an address (see
/// <see cref="MoodyBlues.Backend.Auth.EmailCodes"/>). Only an HMAC of the code is stored; six digits
/// are guessable offline from a plain hash, so the HMAC key comes from the server secret.
/// </summary>
public sealed class EmailCode
{
    public required Guid Id { get; set; }

    /// <summary>Lowercased.</summary>
    public required string Email { get; set; }

    public required EmailCodePurpose Purpose { get; set; }

    public required string CodeHash { get; set; }

    /// <summary>
    /// Register codes only: the PBKDF2 hash of the password chosen at registration, held here until
    /// the code proves the address, so the account is created without asking for the password twice.
    /// </summary>
    public string? PendingPasswordHash { get; set; }

    /// <summary>Wrong guesses so far; the code stops working at <see cref="MoodyBlues.Backend.Auth.EmailCodes.MaxAttempts"/>.</summary>
    public int Attempts { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public DateTime? ConsumedAtUtc { get; set; }
}
