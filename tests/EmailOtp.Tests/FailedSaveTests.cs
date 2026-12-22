using EmailOtp;
using EmailOtp.EntityFramework;
using EmailOtp.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace EmailOtp.Tests;

/// <summary>
/// When a save fails for a reason other than a concurrency conflict, the error reaches the caller and nothing of
/// the attempted change stays behind in the caller's DbContext, where its next SaveChanges would write it. Rows the
/// caller tracks itself stay tracked.
/// </summary>
public class FailedSaveTests : IDisposable
{
    private const string Email = "user@example.com";
    private const string Pepper = "test-pepper-at-least-16-bytes-long!!";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _conn = new("DataSource=:memory:");
    private readonly TestTimeProvider _clock = new(T0);
    private readonly CapturingEmailOtpSender _sender = new();
    private readonly FailUpdatesInterceptor _failUpdates = new();

    public FailedSaveTests()
    {
        _conn.Open();
        using var ctx = NewContext();
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    /// <summary>Fails every save that changes an existing challenge while armed; inserts still go through.</summary>
    private sealed class FailUpdatesInterceptor : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<EmailOtpChallenge>().Any(e => e.State == EntityState.Modified))
                throw new DbUpdateException("simulated database failure");
            return ValueTask.FromResult(result);
        }
    }

    private TestEmailOtpDbContext NewContext()
        => new(new DbContextOptionsBuilder<TestEmailOtpDbContext>().UseSqlite(_conn).AddInterceptors(_failUpdates).Options);

    private EmailOtpService NewService(TestEmailOtpDbContext ctx, IEmailOtpSender? sender = null, string code = "123456")
    {
        var options = Options.Create(new EmailOtpOptions { Secret = Pepper });
        return new EmailOtpService(
            options, new EfEmailOtpStore<TestEmailOtpDbContext>(ctx, _clock), new SequenceEmailOtpCodeGenerator(code),
            new HmacEmailOtpHasher(options), sender ?? _sender, new DefaultEmailOtpEmailNormalizer(options), _clock);
    }

    private async Task<List<EmailOtpChallenge>> RowsAsync()
    {
        await using var ctx = NewContext();
        return await ctx.Set<EmailOtpChallenge>().AsNoTracking().ToListAsync();
    }

    [Theory]
    [InlineData("123456")]
    [InlineData("000000")]
    public async Task Failed_verification_leaves_nothing_for_the_callers_next_save(string submitted)
    {
        await using var ctx = NewContext(); // one context throughout, as a scoped service would
        var svc = NewService(ctx);
        await svc.RequestAsync(Email);

        _failUpdates.Armed = true;
        await Assert.ThrowsAsync<DbUpdateException>(() => svc.VerifyAsync(Email, submitted));
        _failUpdates.Armed = false;

        Assert.Empty(ctx.ChangeTracker.Entries<EmailOtpChallenge>());
        await ctx.SaveChangesAsync();
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(EmailOtpChallengeStatus.Active, row.Status);
        Assert.Equal(0, row.AttemptCount);
        Assert.True((await svc.VerifyAsync(Email, "123456")).Succeeded);
    }

    [Fact]
    public async Task Failed_replacement_keeps_the_previous_code()
    {
        await using var ctx = NewContext();
        await NewService(ctx, code: "111111").RequestAsync(Email);

        _failUpdates.Armed = true;
        await Assert.ThrowsAsync<DbUpdateException>(() => NewService(ctx, code: "222222").RequestAsync(Email));
        _failUpdates.Armed = false;

        Assert.Empty(ctx.ChangeTracker.Entries<EmailOtpChallenge>());
        await ctx.SaveChangesAsync();
        var rows = await RowsAsync();
        Assert.Single(rows, r => r.Status == EmailOtpChallengeStatus.Active);
        Assert.Single(rows, r => r.Status == EmailOtpChallengeStatus.PendingDelivery);
        Assert.False((await NewService(ctx).VerifyAsync(Email, "222222")).Succeeded);
        Assert.True((await NewService(ctx).VerifyAsync(Email, "111111")).Succeeded);
    }

    [Fact]
    public async Task Failed_invalidation_after_a_failed_delivery_reports_the_delivery_error()
    {
        await using var ctx = NewContext();
        var sender = new CallbackThenThrowEmailOtpSender(() =>
        {
            _failUpdates.Armed = true;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<ThrowingEmailOtpSender.DeliveryException>(
            () => NewService(ctx, sender, code: "123456").RequestAsync(Email));
        _failUpdates.Armed = false;

        Assert.Empty(ctx.ChangeTracker.Entries<EmailOtpChallenge>());
        await ctx.SaveChangesAsync();
        Assert.Equal(EmailOtpChallengeStatus.PendingDelivery, Assert.Single(await RowsAsync()).Status);
        Assert.Equal(EmailOtpFailureReason.NotFound, (await NewService(ctx).VerifyAsync(Email, "123456")).FailureReason);
    }

    [Fact]
    public async Task Rows_the_caller_tracks_stay_tracked()
    {
        await using (var setup = NewContext())
            await NewService(setup, code: "999999").RequestAsync("other@example.com");

        await using var ctx = NewContext();
        var callers = await ctx.Set<EmailOtpChallenge>().AsTracking().SingleAsync();
        await NewService(ctx, code: "111111").RequestAsync(Email);
        await NewService(ctx, code: "222222").RequestAsync(Email); // replaces the active code
        Assert.True((await NewService(ctx).VerifyAsync(Email, "222222")).Succeeded);

        var entry = Assert.Single(ctx.ChangeTracker.Entries<EmailOtpChallenge>());
        Assert.Same(callers, entry.Entity);
        Assert.Equal(EntityState.Unchanged, entry.State);
    }
}
