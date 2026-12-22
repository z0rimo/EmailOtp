using System.Text;
using EmailOtp;
using EmailOtp.EntityFramework;
using EmailOtp.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EmailOtp.Tests;

/// <summary>
/// The email a code was sent to must be exactly the email it verifies, even when the database considers two
/// different strings equal. SQLite compares ordinally by default, so these tests give the slot columns a custom
/// collation that folds case, width and ß/ss the way common SQL Server collations do.
/// </summary>
public class SlotIdentityTests : IDisposable
{
    private const string Victim = "victim@strasse.example";
    private const string Pepper = "test-pepper-at-least-16-bytes-long!!";
    private static readonly byte[] CorrectHash = { 1, 2, 3, 4 };
    private static readonly byte[] WrongHash = { 9, 8, 7, 6 };
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _conn = new("DataSource=:memory:");

    public SlotIdentityTests()
    {
        _conn.Open();
        _conn.CreateCollation("FOLDING", (a, b) => string.CompareOrdinal(Fold(a), Fold(b)));
        using var ctx = NewContext();
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    private static string Fold(string s)
        => s.Normalize(NormalizationForm.FormKC).ToLowerInvariant().Replace("ß", "ss");

    private FoldingDbContext NewContext()
        => new(new DbContextOptionsBuilder<FoldingDbContext>().UseSqlite(_conn).Options);

    private static EfEmailOtpStore<FoldingDbContext> NewStore(FoldingDbContext ctx, DateTimeOffset? now = null)
        => new(ctx, new TestTimeProvider(now ?? T0));

    private readonly CapturingEmailOtpSender _sender = new();

    private EmailOtpService NewService(FoldingDbContext ctx, bool lowerCase, params string[] codes)
    {
        var options = Options.Create(new EmailOtpOptions { Secret = Pepper, NormalizeEmailToLowerInvariant = lowerCase });
        return new EmailOtpService(
            options, NewStore(ctx), new SequenceEmailOtpCodeGenerator(codes), new HmacEmailOtpHasher(options),
            _sender, new DefaultEmailOtpEmailNormalizer(options), new TestTimeProvider(T0));
    }

    private async Task<Guid> SeedActiveAsync(string email, string purpose = "login", byte[]? hash = null)
    {
        var id = Guid.NewGuid();
        await using var ctx = NewContext();
        var store = NewStore(ctx);
        await store.CreatePendingAsync(new EmailOtpPendingChallenge(id, email, purpose, hash ?? CorrectHash, T0.AddMinutes(10), T0));
        await store.ActivateAsync(id, TimeSpan.FromMinutes(10));
        return id;
    }

    private async Task<EmailOtpStoreVerificationOutcome> VerifyAsync(
        string email, byte[] hash, string purpose = "login", DateTimeOffset? now = null)
    {
        await using var ctx = NewContext();
        var result = await NewStore(ctx, now).VerifyAsync(email, purpose, hash, maxAttempts: 3);
        Assert.Empty(ctx.ChangeTracker.Entries()); // nothing left for a later caller SaveChanges to flush
        return result.Outcome;
    }

    private async Task<EmailOtpChallenge> RowAsync(Guid id)
    {
        await using var ctx = NewContext();
        return await ctx.Set<EmailOtpChallenge>().AsNoTracking().SingleAsync(c => c.Id == id);
    }

    [Theory]
    [InlineData("victim@straße.example")]
    [InlineData("ｖictim@strasse.example")]
    [InlineData("VICTIM@strasse.example")]
    public async Task Code_sent_to_a_database_equal_address_does_not_verify_another_address(string sentTo)
    {
        await using (var ctx = NewContext()) // precondition: the database really does treat the two as equal
        {
            await SeedActiveAsync(sentTo);
            Assert.Equal(1, await ctx.Set<EmailOtpChallenge>().CountAsync(c => c.Email == Victim));
        }

        Assert.Equal(EmailOtpStoreVerificationOutcome.NotFound, await VerifyAsync(Victim, CorrectHash));
        Assert.Equal(EmailOtpStoreVerificationOutcome.Success, await VerifyAsync(sentTo, CorrectHash));
        Assert.Equal(EmailOtpStoreVerificationOutcome.NotFound, await VerifyAsync(sentTo, CorrectHash));
    }

    [Fact]
    public async Task Code_issued_for_one_purpose_does_not_verify_a_database_equal_purpose()
    {
        await SeedActiveAsync(Victim, purpose: "Email-Change");

        Assert.Equal(EmailOtpStoreVerificationOutcome.NotFound, await VerifyAsync(Victim, CorrectHash, "email-change"));
        Assert.Equal(EmailOtpStoreVerificationOutcome.Success, await VerifyAsync(Victim, CorrectHash, "Email-Change"));
    }

    [Fact]
    public async Task Attempts_through_another_address_do_not_touch_the_row()
    {
        var id = await SeedActiveAsync("victim@straße.example");
        var before = await RowAsync(id);

        for (var i = 0; i < 5; i++) // more than the cap of 3
            Assert.Equal(EmailOtpStoreVerificationOutcome.NotFound, await VerifyAsync(Victim, WrongHash));
        Assert.Equal(EmailOtpStoreVerificationOutcome.NotFound,
            await VerifyAsync(Victim, CorrectHash, now: T0.AddMinutes(11))); // past expiry: still not this caller's row

        var after = await RowAsync(id);
        Assert.Equal(0, after.AttemptCount);
        Assert.Equal(EmailOtpChallengeStatus.Active, after.Status);
        Assert.Equal(before.RowVersion, after.RowVersion);
    }

    [Fact]
    public async Task Issuing_to_a_database_equal_address_replaces_the_active_code_and_keeps_one_active()
    {
        // The unique index follows the database's comparison, so both rows cannot be active. The newer delivered
        // code wins — as it does for a repeated request to the same address — and neither verifies the other.
        var original = await SeedActiveAsync(Victim, hash: CorrectHash);
        var variant = await SeedActiveAsync("victim@straße.example", hash: WrongHash);

        Assert.Equal(EmailOtpChallengeStatus.Superseded, (await RowAsync(original)).Status);
        Assert.Equal(EmailOtpChallengeStatus.Active, (await RowAsync(variant)).Status);
        Assert.Equal(EmailOtpStoreVerificationOutcome.NotFound, await VerifyAsync(Victim, CorrectHash));
        Assert.Equal(EmailOtpStoreVerificationOutcome.NotFound, await VerifyAsync(Victim, WrongHash));
        Assert.Equal(EmailOtpStoreVerificationOutcome.Success, await VerifyAsync("victim@straße.example", WrongHash));
    }

    [Theory]
    [InlineData(true, true)]   // lower-casing on (default): both spellings normalize to one address
    [InlineData(false, false)] // off: the spellings are different addresses, whatever the database thinks
    public async Task Case_variants_match_only_through_normalization(bool lowerCase, bool expectSuccess)
    {
        await using (var ctx = NewContext())
            await NewService(ctx, lowerCase, "123456").RequestAsync("User@Example.com");

        await using var verifyCtx = NewContext();
        var result = await NewService(verifyCtx, lowerCase).VerifyAsync("user@example.com", "123456");

        Assert.Equal(expectSuccess, result.Succeeded);
        if (!expectSuccess)
            Assert.Equal(EmailOtpFailureReason.NotFound, result.FailureReason);
    }

    [Theory]
    [InlineData("ｕser@example.com", "login")]
    [InlineData("user@example.com", "ｕser-reset")]
    public async Task No_mail_is_sent_when_the_database_stores_a_different_address_or_purpose(string email, string purpose)
    {
        // A non-Unicode column replaces characters it cannot hold (full-width u becomes u). The row would then belong
        // to a different address than the mailbox that gets the code. A trigger stands in for the column here.
        await using var ctx = NewContext();
        await ctx.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER BestFit AFTER INSERT ON EmailOtpChallenges BEGIN UPDATE EmailOtpChallenges " +
            "SET Email = replace(Email, 'ｕ', 'u'), Purpose = replace(Purpose, 'ｕ', 'u') WHERE Id = NEW.Id; END");

        await Assert.ThrowsAsync<ArgumentException>(() => NewService(ctx, lowerCase: true, "123456").RequestAsync(email, purpose));

        Assert.Equal(0, _sender.SendCount);
        Assert.Empty(ctx.ChangeTracker.Entries());
        Assert.Equal(EmailOtpStoreVerificationOutcome.NotFound,
            await VerifyAsync("user@example.com", new HmacEmailOtpHasher(Options.Create(new EmailOtpOptions { Secret = Pepper })).Hash("123456")));

        await NewService(ctx, lowerCase: true, "654321").RequestAsync("user@example.com"); // unaffected addresses still work
        Assert.Equal(1, _sender.SendCount);
    }

    private sealed class FoldingDbContext(DbContextOptions<FoldingDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddEmailOtp();
            modelBuilder.Entity<EmailOtpChallenge>().Property(x => x.Email).UseCollation("FOLDING");
            modelBuilder.Entity<EmailOtpChallenge>().Property(x => x.Purpose).UseCollation("FOLDING");
        }
    }
}
