namespace MoodyBlues.Backend.Auth;

public sealed record RegisterRequest(string Email);

/// <summary><c>AcceptTerms</c> must be true: creating the account is agreeing to the terms of service.</summary>
public sealed record VerifyRegistrationRequest(string Email, string Code, string Password, bool AcceptTerms);

/// <summary>Body of <c>POST /auth/invite/accept</c>: the emailed invitation code, the password the person chooses, and acceptance of the terms (must be true).</summary>
public sealed record AcceptInviteRequest(string Email, string Code, string Password, bool AcceptTerms);

public sealed record LoginRequest(string Email, string Password);

/// <summary>Second step of an admin sign-in: the password again, plus the code emailed after the first step.</summary>
public sealed record LoginVerifyRequest(string Email, string Password, string Code);

/// <summary>
/// The answer (202) to an admin's password: they are not signed in yet; a code was emailed (unless one was sent less than
/// <paramref name="ResendAfterSeconds"/> ago, in which case that one still works). Finish with <c>POST /auth/login/verify</c>.
/// </summary>
public sealed record AdminOtpRequiredResponse(bool OtpRequired, string Email, int ResendAfterSeconds);

/// <summary>
/// The answer to a password reset by the admin account: the password was changed but, unlike for other accounts, nobody is
/// signed in, because a mailbox code alone must not open the admin dashboard. Sign in normally (password, then emailed code).
/// </summary>
public sealed record PasswordResetNoSignInResponse(bool SignInRequired, string Email);

public sealed record ForgotPasswordRequest(string Email);

public sealed record ResetPasswordRequest(string Email, string Code, string NewPassword);

/// <summary>
/// The answer to registering or asking for a password reset: a code may have been emailed. It is the
/// same whether or not the address has an account, so it reveals nothing about it.
/// </summary>
public sealed record PendingVerificationResponse(string Email, int ResendAfterSeconds);

/// <summary>
/// The signed-in user: the body of a sign-in, a refresh and <c>GET /auth/me</c>. The tokens themselves are only in httpOnly cookies.
/// <c>IsAdmin</c> only decides whether the dashboard shows the admin link; the admin routes check the role themselves.
/// </summary>
public sealed record UserResponse(Guid UserId, string Email, bool IsAdmin);
