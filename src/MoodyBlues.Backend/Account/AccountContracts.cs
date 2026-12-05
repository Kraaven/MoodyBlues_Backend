using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Account;

// JSON contracts of /api/account (camelCase). Sizes are bytes. A limit of 0 means unlimited.

/// <summary>What the account has used so far, across all its projects ("sessionsToday" and "recordedBytesToday" are the rolling last 24 hours).</summary>
public sealed record AccountUsageSummary(int Projects, long StorageBytes, int RecordingSessions, int SessionsToday, long RecordedBytesToday);

/// <summary>The limits enforced on the account right now (its admin-set override, else the server default). <c>RetentionDays</c> 0 keeps sessions forever.</summary>
public sealed record AccountLimitsSummary(
    long StorageBytes,
    int MaxProjects,
    int MaxConcurrentRecordings,
    int MaxSessionsPerDay,
    long MaxRecordedBytesPerDay,
    int MaxSessionMinutes,
    long MaxSessionBytes,
    long MaxSceneUploadBytes,
    int MaxRevisionsPerScene,
    int RetentionDays);

/// <summary>The account page: who it is, when it accepted the terms, and how much of its limits it uses.</summary>
public sealed record AccountResponse(
    string Email,
    bool IsAdmin,
    DateTime CreatedAtUtc,
    DateTime? TermsAcceptedAtUtc,
    AccountUsageSummary Usage,
    AccountLimitsSummary Limits);

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

public sealed record ChangeEmailRequest(string NewEmail, string Password);

public sealed record VerifyEmailChangeRequest(string NewEmail, string Code);

/// <summary>Body of <c>POST /api/account/delete</c>: the password, and the account's own email typed to confirm.</summary>
public sealed record DeleteAccountRequest(string Password, string ConfirmEmail);
