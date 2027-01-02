using System.Transactions;
using EmailOtp;
using EmailOtp.EntityFramework;
using EmailOtp.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EmailOtp.Tests;

/// <summary>Issuing and verifying refuse to run inside a transaction the caller opened.</summary>
public class CallerTransactionTests : IDisposable
{
    private const string Pepper = "test-pepper-at-least-16-bytes-long!!";
    private const string Email = "user@example.com";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly SqliteConnection _conn;

    public CallerTransactionTests()
    {
        _conn = new SqliteConnection("DataSource=:memory:");
        _conn.Open();
        using var ctx = NewContext();
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    private TestEmailOtpDbContext NewContext()
        => new(new DbContextOptionsBuilder<TestEmailOtpDbContext>().UseSqlite(_conn).Options);

    private static EmailOtpService NewService(TestEmailOtpDbContext ctx, IEmailOtpSender sender, params string[] codes)
    {
        var options = Options.Create(new EmailOtpOptions { Secret = Pepper });
        return new EmailOtpService(
            options, new EfEmailOtpStore<TestEmailOtpDbContext>(ctx, new TestTimeProvider(T0)),
            new SequenceEmailOtpCodeGenerator(codes), new HmacEmailOtpHasher(options), sender,
            new DefaultEmailOtpEmailNormalizer(options), new TestTimeProvider(T0));
    }

    private static EmailOtpIssuer NewIssuer(TestEmailOtpDbContext ctx, EmailOtpDeliveryKey key, params string[] codes)
    {
        var options = Options.Create(new EmailOtpOptions { Secret = Pepper });
        return new EmailOtpIssuer(
            options, new EfEmailOtpStore<TestEmailOtpDbContext>(ctx, new TestTimeProvider(T0)),
            new SequenceEmailOtpCodeGenerator(codes), new HmacEmailOtpHasher(options),
            new DefaultEmailOtpEmailNormalizer(options), new TestTimeProvider(T0), key);
    }

    private async Task<List<EmailOtpChallenge>> RowsAsync()
    {
        await using var ctx = NewContext();
        return await ctx.Set<EmailOtpChallenge>().AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task Request_inside_a_DbContext_transaction_sends_nothing_and_stores_nothing()
    {
        var sender = new CapturingEmailOtpSender();
        await using var ctx = NewContext();
        await using var tx = await ctx.Database.BeginTransactionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => NewService(ctx, sender, "111111").RequestAsync(Email));

        await tx.RollbackAsync();
        Assert.Equal(0, sender.SendCount);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Verify_inside_a_DbContext_transaction_changes_nothing()
    {
        await using (var setup = NewContext())
            await NewService(setup, new CapturingEmailOtpSender(), "111111").RequestAsync(Email);
        var before = Assert.Single(await RowsAsync());

        await using var ctx = NewContext();
        await using (var tx = await ctx.Database.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => NewService(ctx, new CapturingEmailOtpSender()).VerifyAsync(Email, "000000"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => NewService(ctx, new CapturingEmailOtpSender()).VerifyAsync(Email, "111111"));
            await tx.RollbackAsync();
        }

        var after = Assert.Single(await RowsAsync());
        Assert.Equal(before.AttemptCount, after.AttemptCount);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.RowVersion, after.RowVersion);
        Assert.True((await NewService(ctx, new CapturingEmailOtpSender()).VerifyAsync(Email, "111111")).Succeeded);
    }

    [Fact]
    public async Task An_adopted_transaction_is_refused_too()
    {
        await using var ctx = NewContext();
        await using var dbTx = await _conn.BeginTransactionAsync();
        await ctx.Database.UseTransactionAsync(dbTx);

        await Assert.ThrowsAsync<InvalidOperationException>(() => NewService(ctx, new CapturingEmailOtpSender(), "111111").RequestAsync(Email));
    }

    [Fact]
    public async Task Request_and_verify_inside_a_TransactionScope_are_refused()
    {
        var sender = new CapturingEmailOtpSender();
        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var ctx = NewContext();
            await Assert.ThrowsAsync<InvalidOperationException>(() => NewService(ctx, sender, "111111").RequestAsync(Email));
            await Assert.ThrowsAsync<InvalidOperationException>(() => NewService(ctx, sender).VerifyAsync(Email, "111111"));
        }

        Assert.Equal(0, sender.SendCount);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task A_suppressed_scope_and_no_transaction_work()
    {
        var sender = new CapturingEmailOtpSender();
        using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var ctx = NewContext();
            await NewService(ctx, sender, "111111").RequestAsync(Email);
        }
        await using var plain = NewContext();
        Assert.True((await NewService(plain, sender).VerifyAsync(Email, "111111")).Succeeded);
    }

    [Fact]
    public async Task Issue_inside_a_DbContext_transaction_stores_nothing()
    {
        using var key = new EmailOtpDeliveryKey();
        await using var ctx = NewContext();
        await using var tx = await ctx.Database.BeginTransactionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => NewIssuer(ctx, key, "111111").IssueAsync(Email));

        await tx.RollbackAsync();
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Confirm_inside_a_DbContext_transaction_changes_nothing_and_works_outside_it()
    {
        using var key = new EmailOtpDeliveryKey();
        await using (var setup = NewContext())
            await NewService(setup, new CapturingEmailOtpSender(), "111111").RequestAsync(Email);
        EmailOtpIssuedCode issued;
        await using (var setup = NewContext())
            issued = await NewIssuer(setup, key, "222222").IssueAsync(Email);
        var before = await RowsAsync();

        await using (var ctx = NewContext())
        await using (var tx = await ctx.Database.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => NewIssuer(ctx, key).ConfirmDeliveredAsync(issued.Ticket));
            await tx.RollbackAsync();
        }

        Assert.Equal(
            before.OrderBy(r => r.Id).Select(r => (r.Status, r.RowVersion)),
            (await RowsAsync()).OrderBy(r => r.Id).Select(r => (r.Status, r.RowVersion)));
        await using var plain = NewContext();
        Assert.True((await NewService(plain, new CapturingEmailOtpSender()).VerifyAsync(Email, "111111")).Succeeded);

        // The refused call left the ticket as issued, so it can be confirmed outside the transaction.
        await using var again = NewContext();
        Assert.Equal(EmailOtpDeliveryStatus.Activated,
            (await NewIssuer(again, key).ConfirmDeliveredAsync(issued.Ticket)).Status);
    }

    [Fact]
    public async Task Report_inside_a_DbContext_transaction_changes_nothing_and_works_outside_it()
    {
        using var key = new EmailOtpDeliveryKey();
        EmailOtpIssuedCode issued;
        await using (var setup = NewContext())
            issued = await NewIssuer(setup, key, "222222").IssueAsync(Email);

        await using (var ctx = NewContext())
        await using (var tx = await ctx.Database.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => NewIssuer(ctx, key).ReportDeliveryFailedAsync(issued.Ticket));
            await tx.RollbackAsync();
        }
        Assert.Equal(EmailOtpChallengeStatus.PendingDelivery, Assert.Single(await RowsAsync()).Status);

        await using var again = NewContext();
        await NewIssuer(again, key).ReportDeliveryFailedAsync(issued.Ticket);
        Assert.Equal(EmailOtpChallengeStatus.DeliveryFailed, Assert.Single(await RowsAsync()).Status);
    }

    [Fact]
    public async Task Issue_confirm_and_report_inside_a_TransactionScope_are_refused()
    {
        using var key = new EmailOtpDeliveryKey();
        EmailOtpIssuedCode issued;
        await using (var setup = NewContext())
            issued = await NewIssuer(setup, key, "222222").IssueAsync(Email);

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var ctx = NewContext();
            await Assert.ThrowsAsync<InvalidOperationException>(() => NewIssuer(ctx, key, "333333").IssueAsync(Email));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => NewIssuer(ctx, key).ConfirmDeliveredAsync(issued.Ticket));
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => NewIssuer(ctx, key).ReportDeliveryFailedAsync(issued.Ticket));
        }

        Assert.Equal(EmailOtpChallengeStatus.PendingDelivery, Assert.Single(await RowsAsync()).Status);
    }

    [Fact]
    public async Task The_issuer_works_in_a_suppressed_scope()
    {
        using var key = new EmailOtpDeliveryKey();
        using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var ctx = NewContext();
            var issued = await NewIssuer(ctx, key, "111111").IssueAsync(Email);
            Assert.Equal(EmailOtpDeliveryStatus.Activated,
                (await NewIssuer(ctx, key).ConfirmDeliveredAsync(issued.Ticket)).Status);
        }
        await using var plain = NewContext();
        Assert.True((await NewService(plain, new CapturingEmailOtpSender()).VerifyAsync(Email, "111111")).Succeeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_v2_verification_or_one_with_previous_secrets_is_refused_inside_a_transaction(bool previous)
    {
        var options = Options.Create(new EmailOtpOptions { Secret = Pepper, HashFormat = EmailOtpHashFormat.V2 });
        if (previous)
            options.Value.PreviousSecrets.Add(new EmailOtpPreviousSecret(2, "previous-pepper-at-least-16-bytes"));
        EmailOtpService Service(TestEmailOtpDbContext ctx, params string[] codes) => new(
            options, new EfEmailOtpStore<TestEmailOtpDbContext>(ctx, new TestTimeProvider(T0)),
            new SequenceEmailOtpCodeGenerator(codes), new HmacEmailOtpHasher(options), new CapturingEmailOtpSender(),
            new DefaultEmailOtpEmailNormalizer(options), new TestTimeProvider(T0));
        await using (var setup = NewContext())
            await Service(setup, "111111").RequestAsync(Email);
        var before = Assert.Single(await RowsAsync());
        Assert.Equal(50, before.CodeHash.Length);

        await using var ctx = NewContext();
        await using (var tx = await ctx.Database.BeginTransactionAsync())
        {
            foreach (var code in new[] { "000000", "111111" })
            {
                var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Service(ctx).VerifyAsync(Email, code));
                Assert.StartsWith("EmailOtp must not be called inside a transaction you opened", e.Message);
            }
            await tx.RollbackAsync();
        }

        var after = Assert.Single(await RowsAsync());
        Assert.Equal(before.AttemptCount, after.AttemptCount);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.RowVersion, after.RowVersion);
        Assert.True((await Service(ctx).VerifyAsync(Email, "111111")).Succeeded);
    }
}
