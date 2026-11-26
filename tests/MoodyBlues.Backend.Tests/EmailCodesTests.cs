using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Auth;
using MoodyBlues.Backend.Config;
using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Tests;

public class EmailCodesTests
{
    private static readonly ServerConfig Config = new() { JwtSecret = "test-secret-at-least-32-bytes-long!!" };
    private const string Email = "code@example.com";

    private static string Wrong(string code) => code == "000000" ? "000001" : "000000";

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
    public async Task Issue_ReturnsASixDigitCode_AndStoresOnlyAKeyedHash()
    {
        using var db = TestDbContextFactory.Create();

        string? code = await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register, "pending");

        Assert.Matches(@"^\d{6}$", code);
        EmailCode stored = Assert.Single(db.EmailCodes);
        Assert.DoesNotContain(code!, stored.CodeHash);
        Assert.NotEqual(Common.Hashing.Sha256Hex(code!), stored.CodeHash);
        Assert.Equal(64, stored.CodeHash.Length);
        Assert.Equal("pending", stored.PendingPasswordHash);
    }

    [Fact]
    public async Task Verify_RightCode_ReturnsItAndConsumesIt()
    {
        using var db = TestDbContextFactory.Create();
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register, "pending"))!;

        EmailCode? verified = await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, code);

        Assert.NotNull(verified);
        Assert.NotNull(verified!.ConsumedAtUtc);
        Assert.Null(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, code));
    }

    [Fact]
    public async Task Verify_WrongCode_CountsAnAttempt()
    {
        using var db = TestDbContextFactory.Create();
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register, "pending"))!;

        Assert.Null(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, Wrong(code)));

        Assert.Equal(1, (await db.EmailCodes.SingleAsync()).Attempts);
    }

    [Fact]
    public async Task Verify_LocksAfterFiveWrongGuesses_EvenForTheRightCode()
    {
        using var db = TestDbContextFactory.Create();
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register, "pending"))!;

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
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register, "pending"))!;
        await AgeAsync(db, EmailCodes.Lifetime + TimeSpan.FromSeconds(1));

        Assert.Null(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, code));
    }

    [Fact]
    public async Task Issue_ReplacesTheOldCode()
    {
        using var db = TestDbContextFactory.Create();
        string first = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register, "pending"))!;
        await AgeAsync(db, EmailCodes.ResendCooldown + TimeSpan.FromSeconds(1));
        string second;
        do
        {
            second = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register, "pending"))!;
            if (second == first)
            {
                await AgeAsync(db, EmailCodes.ResendCooldown + TimeSpan.FromSeconds(1));
            }
        }
        while (second == first);

        Assert.Single(db.EmailCodes);
        Assert.Null(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, first));
        Assert.NotNull(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, second));
    }

    [Fact]
    public async Task Issue_WithinTheCooldown_ReturnsNull_AndKeepsTheOldCode()
    {
        using var db = TestDbContextFactory.Create();
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register, "pending"))!;

        Assert.Null(await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register, "pending"));

        Assert.NotNull(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.Register, code));
    }

    [Fact]
    public async Task Verify_CodeIsBoundToItsPurposeAndEmail()
    {
        using var db = TestDbContextFactory.Create();
        string code = (await EmailCodes.IssueAsync(db, Config, Email, EmailCodePurpose.Register, "pending"))!;

        Assert.Null(await EmailCodes.VerifyAsync(db, Config, Email, EmailCodePurpose.PasswordReset, code));
        Assert.Null(await EmailCodes.VerifyAsync(db, Config, "other@example.com", EmailCodePurpose.Register, code));
    }
}
