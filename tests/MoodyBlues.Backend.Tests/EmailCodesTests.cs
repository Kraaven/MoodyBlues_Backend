using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Tests;

public class EmailCodesTests
{
    private static readonly ServerConfig Config = new() { JwtSecret = "test-secret-at-least-32-bytes-long!!" };
    private const string Email = "code@example.com";

    private static string Wrong(string code) => code == "00000000" ? "00000001" : "00000000";

    /// <summary>Makes the stored code look as old as <paramref name="age"/> (so the resend cooldown or expiry has passed).</summary>
    private static async Task AgeAsync(MoodyBluesDbContext db, TimeSpan age)
    {
        foreach (EmailCode c in await db.EmailCodes.ToListAsync())
        {
            c.CreatedAtUtc -= age;
            c.ExpiresAtUtc -= age;
        }

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Issue_ReturnsAnEightDigitCode_AndStoresOnlyAKeyedHash()
    {
        using var db = TestDbContextFactory.Create();

        string? code = await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register);

        Assert.Matches(@"^\d{8}$", code);
        EmailCode stored = Assert.Single(db.EmailCodes);
        Assert.DoesNotContain(code!, stored.CodeHash);
        Assert.NotEqual(Common.Hashing.Sha256Hex(code!), stored.CodeHash);
        Assert.Equal(64, stored.CodeHash.Length);
    }

    [Fact]
    public async Task Verify_RightCode_ReturnsItAndConsumesIt()
    {
        using var db = TestDbContextFactory.Create();
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register))!;

        EmailCode? verified = await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, code);

        Assert.NotNull(verified);
        Assert.NotNull(verified!.ConsumedAtUtc);
        Assert.Null(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, code));
    }

    [Fact]
    public async Task Verify_WrongCode_CountsAnAttempt()
    {
        using var db = TestDbContextFactory.Create();
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register))!;

        Assert.Null(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, Wrong(code)));

        Assert.Equal(1, (await db.EmailCodes.SingleAsync()).Attempts);
    }

    [Fact]
    public async Task Verify_LocksAfterFiveWrongGuesses_EvenForTheRightCode()
    {
        using var db = TestDbContextFactory.Create();
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register))!;

        for (int i = 0; i < EmailCodes.MaxAttempts; i++)
        {
            Assert.Null(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, Wrong(code)));
        }

        Assert.Null(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, code));
        Assert.Equal(EmailCodes.MaxAttempts, (await db.EmailCodes.SingleAsync()).Attempts);
    }

    [Fact]
    public async Task Verify_ExpiredCode_IsRefused()
    {
        using var db = TestDbContextFactory.Create();
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register))!;
        await AgeAsync(db, EmailCodes.Lifetime + TimeSpan.FromSeconds(1));

        Assert.Null(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, code));
    }

    [Fact]
    public async Task Issue_ReplacesTheOldCode()
    {
        using var db = TestDbContextFactory.Create();
        string first = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register))!;
        await AgeAsync(db, EmailCodes.ResendCooldown + TimeSpan.FromSeconds(1));
        string second;
        do
        {
            second = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register))!;
            if (second == first)
            {
                await AgeAsync(db, EmailCodes.ResendCooldown + TimeSpan.FromSeconds(1));
            }
        }
        while (second == first);

        Assert.Equal(2, db.EmailCodes.Count()); // the first stays as issue history, but is no longer usable
        Assert.Null(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, first));
        Assert.NotNull(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, second));
    }

    [Fact]
    public async Task Issue_WithinTheCooldown_ReturnsNull_AndKeepsTheOldCode()
    {
        using var db = TestDbContextFactory.Create();
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register))!;

        Assert.Null(await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register));

        Assert.NotNull(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, code));
    }

    [Fact]
    public async Task Verify_CodeIsBoundToItsPurposeAndEmail()
    {
        using var db = TestDbContextFactory.Create();
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register))!;

        Assert.Null(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.PasswordReset, code));
        Assert.Null(await EmailCodes.VerifyAsync(db, Config, "other@example.com", EmailCodePurpose.Register, code));
    }

    private static async Task IssueAgedAsync(MoodyBluesDbContext db, EmailCodePurpose purpose = EmailCodePurpose.Register)
    {
        Assert.NotNull(await EmailCodes.IssueAsync(db, Config, Email, purpose));
        await AgeAsync(db, EmailCodes.ResendCooldown + TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Issue_StopsAfterFiveCodesInADay_SilentlyAndPerPurpose()
    {
        using var db = TestDbContextFactory.Create();
        for (int i = 0; i < EmailCodes.MaxCodesPerDay; i++)
        {
            await IssueAgedAsync(db);
        }

        Assert.Null(await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register));
        Assert.Equal(EmailCodes.MaxCodesPerDay, db.EmailCodes.Count()); // nothing added, nothing deleted
        // Another purpose and another address have their own allowance.
        Assert.NotNull(await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.PasswordReset));
        Assert.NotNull(await EmailCodes.IssueAsync(db, Config, "else@example.com", EmailCodePurpose.Register));
    }

    [Fact]
    public async Task Issue_AllowanceIsARollingWindow_AndRowsOlderThanItArePruned()
    {
        using var db = TestDbContextFactory.Create();
        for (int i = 0; i < EmailCodes.MaxCodesPerDay; i++)
        {
            await IssueAgedAsync(db);
        }

        await AgeAsync(db, EmailCodes.IssueWindow); // all five are now older than 24 h

        Assert.NotNull(await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register));
        Assert.Single(db.EmailCodes);
    }

    [Fact]
    public async Task Issue_KeepsRecentConsumedCodes_SoUsingACodeDoesNotResetTheAllowance()
    {
        using var db = TestDbContextFactory.Create();
        for (int i = 0; i < EmailCodes.MaxCodesPerDay; i++)
        {
            string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register))!;
            Assert.NotNull(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, code));
            await AgeAsync(db, EmailCodes.ResendCooldown + TimeSpan.FromSeconds(1));
        }

        Assert.Null(await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register));
    }

    [Fact]
    public async Task Verify_EveryGuessIsCounted_AndTheCountNeverPassesTheLimit()
    {
        using var db = TestDbContextFactory.Create();
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register))!;

        for (int i = 0; i < 40; i++)
        {
            await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, Wrong(code));
        }

        Assert.Equal(EmailCodes.MaxAttempts, (await db.EmailCodes.SingleAsync()).Attempts);
    }

    [Fact]
    public async Task Issue_AfterTheLimitWasHit_NewCodeStartsWithAFreshAttemptBudget()
    {
        using var db = TestDbContextFactory.Create();
        string first = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register))!;
        for (int i = 0; i < EmailCodes.MaxAttempts; i++)
        {
            await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, Wrong(first));
        }

        await AgeAsync(db, EmailCodes.ResendCooldown + TimeSpan.FromSeconds(1));
        string second = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register))!;

        Assert.NotNull(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, second));
    }
}
