namespace MoodyBlues.Backend.Auth;

public sealed record RegisterRequest(string Email, string Password);

public sealed record VerifyRegistrationRequest(string Email, string Code);

public sealed record LoginRequest(string Email, string Password);

public sealed record ForgotPasswordRequest(string Email);

public sealed record ResetPasswordRequest(string Email, string Code, string NewPassword);

/// <summary>
/// The answer to registering or asking for a password reset: a code may have been emailed. It is the
/// same whether or not the address has an account, so it reveals nothing about it.
/// </summary>
public sealed record PendingVerificationResponse(string Email, int ResendAfterSeconds);

/// <summary>The signed-in user: the body of a sign-in, a refresh and <c>GET /auth/me</c>. The tokens themselves are only in httpOnly cookies.</summary>
public sealed record UserResponse(Guid UserId, string Email);
