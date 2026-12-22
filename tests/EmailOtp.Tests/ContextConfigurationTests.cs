using EmailOtp;
using EmailOtp.EntityFramework;
using EmailOtp.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace EmailOtp.Tests;

/// <summary>
/// The attempt cap and one-time use must hold whatever change-tracking settings the consumer's DbContext uses,
/// and common SaveChanges overrides and interceptors must neither hide a lost change nor break a saved one.
/// </summary>
public class ContextConfigurationTests : IDisposable
{
    private const string Email = "user@example.com";
    private const string Pepper = "test-pepper-at-least-16-bytes-long!!";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _conn = new("DataSource=:memory:");
    private readonly TestTimeProvider _clock = new(T0);
    private readonly CapturingEmailOtpSender _sender = new();

    public ContextConfigurationTests()
    {
        _conn.Open();
        using var ctx = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true);
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    public static TheoryData<QueryTrackingBehavior, bool> Settings => new()
    {
        { QueryTrackingBehavior.TrackAll, true },
        { QueryTrackingBehavior.TrackAll, false },
        { QueryTrackingBehavior.NoTracking, true },
        { QueryTrackingBehavior.NoTracking, false },
        { QueryTrackingBehavior.NoTrackingWithIdentityResolution, true },
        { QueryTrackingBehavior.NoTrackingWithIdentityResolution, false },
    };

    private TestEmailOtpDbContext NewContext(
        QueryTrackingBehavior tracking, bool autoDetect, IInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<TestEmailOtpDbContext>()
            .UseSqlite(_conn).UseQueryTrackingBehavior(tracking);
        if (interceptor is not null) builder.AddInterceptors(interceptor);
        var ctx = new TestEmailOtpDbContext(builder.Options);
        ctx.ChangeTracker.AutoDetectChangesEnabled = autoDetect;
        return ctx;
    }

    private EmailOtpService NewService(TestEmailOtpDbContext ctx, IEmailOtpSender? sender = null, string code = "123456")
    {
        var options = Options.Create(new EmailOtpOptions { Secret = Pepper });
        return new EmailOtpService(
            options, new EfEmailOtpStore<TestEmailOtpDbContext>(ctx, _clock), new SequenceEmailOtpCodeGenerator(code),
            new HmacEmailOtpHasher(options), sender ?? _sender, new DefaultEmailOtpEmailNormalizer(options), _clock);
    }

    private async Task<List<EmailOtpChallenge>> RowsAsync()
    {
        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true);
        return await ctx.Set<EmailOtpChallenge>().AsNoTracking().ToListAsync();
    }

    [Theory, MemberData(nameof(Settings))]
    public async Task Delivered_code_verifies_exactly_once(QueryTrackingBehavior tracking, bool autoDetect)
    {
        await using (var ctx = NewContext(tracking, autoDetect))
            await NewService(ctx).RequestAsync(Email);

        var results = new List<bool>();
        for (var i = 0; i < 3; i++)
        {
            await using var ctx = NewContext(tracking, autoDetect);
            results.Add((await NewService(ctx).VerifyAsync(Email, "123456")).Succeeded);
        }

        Assert.Equal([true, false, false], results);
        Assert.Equal(EmailOtpChallengeStatus.Verified, Assert.Single(await RowsAsync()).Status);
    }

    [Theory, MemberData(nameof(Settings))]
    public async Task Wrong_codes_lock_at_the_cap(QueryTrackingBehavior tracking, bool autoDetect)
    {
        await using var ctx = NewContext(tracking, autoDetect); // one context throughout, as a scoped service would
        var svc = NewService(ctx);
        await svc.RequestAsync(Email);

        var remaining = new List<int>();
        for (var i = 0; i < 5; i++)
            remaining.Add((await svc.VerifyAsync(Email, "000000")).RemainingAttempts);
        var afterLock = await svc.VerifyAsync(Email, "123456");

        Assert.Equal([4, 3, 2, 1, 0], remaining);
        Assert.Equal(EmailOtpFailureReason.NotFound, afterLock.FailureReason);
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(EmailOtpChallengeStatus.Locked, row.Status);
        Assert.Equal(5, row.AttemptCount);
        Assert.Empty(ctx.ChangeTracker.Entries());
        Assert.Equal(tracking, ctx.ChangeTracker.QueryTrackingBehavior); // the caller's settings are left alone
        Assert.Equal(autoDetect, ctx.ChangeTracker.AutoDetectChangesEnabled);
    }

    [Theory, MemberData(nameof(Settings))]
    public async Task Reissue_supersedes_the_previous_code(QueryTrackingBehavior tracking, bool autoDetect)
    {
        await using (var ctx = NewContext(tracking, autoDetect))
            await NewService(ctx, code: "111111").RequestAsync(Email);
        await using (var ctx = NewContext(tracking, autoDetect))
            await NewService(ctx, code: "222222").RequestAsync(Email);

        var rows = await RowsAsync();
        Assert.Single(rows, r => r.Status == EmailOtpChallengeStatus.Active);
        Assert.Single(rows, r => r.Status == EmailOtpChallengeStatus.Superseded);
        await using var verifyCtx = NewContext(tracking, autoDetect);
        Assert.False((await NewService(verifyCtx).VerifyAsync(Email, "111111")).Succeeded);
        Assert.True((await NewService(verifyCtx).VerifyAsync(Email, "222222")).Succeeded);
    }

    [Theory, MemberData(nameof(Settings))]
    public async Task Failed_delivery_is_recorded(QueryTrackingBehavior tracking, bool autoDetect)
    {
        await using var ctx = NewContext(tracking, autoDetect);

        await Assert.ThrowsAsync<ThrowingEmailOtpSender.DeliveryException>(
            () => NewService(ctx, new ThrowingEmailOtpSender()).RequestAsync(Email));

        Assert.Equal(EmailOtpChallengeStatus.DeliveryFailed, Assert.Single(await RowsAsync()).Status);
    }

    [Theory, MemberData(nameof(Settings))]
    public async Task Expiry_is_recorded(QueryTrackingBehavior tracking, bool autoDetect)
    {
        await using var ctx = NewContext(tracking, autoDetect);
        var svc = NewService(ctx);
        await svc.RequestAsync(Email);
        _clock.Advance(TimeSpan.FromMinutes(11));

        Assert.Equal(EmailOtpFailureReason.Expired, (await svc.VerifyAsync(Email, "123456")).FailureReason);
        Assert.Equal(EmailOtpChallengeStatus.Expired, Assert.Single(await RowsAsync()).Status);
    }

    [Theory, MemberData(nameof(Settings))]
    public async Task Late_activation_is_recorded_as_expired(QueryTrackingBehavior tracking, bool autoDetect)
    {
        await using var ctx = NewContext(tracking, autoDetect);
        var store = new EfEmailOtpStore<TestEmailOtpDbContext>(ctx, _clock);
        var id = Guid.NewGuid();
        await store.CreatePendingAsync(new EmailOtpPendingChallenge(id, Email, "login", [1, 2, 3, 4], T0.AddMinutes(1), T0));
        _clock.Advance(TimeSpan.FromMinutes(2));

        await Assert.ThrowsAsync<EmailOtpConcurrencyException>(() => store.ActivateAsync(id, TimeSpan.FromMinutes(10)));

        Assert.Equal(EmailOtpChallengeStatus.Expired, Assert.Single(await RowsAsync()).Status);
    }

    // A consumer interceptor can cancel the save and still report rows as written.

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Verify_never_reports_a_result_that_was_not_written(int claimedRows)
    {
        await using (var ctx = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true))
            await NewService(ctx).RequestAsync(Email);

        await using var suppressed = NewContext(
            QueryTrackingBehavior.TrackAll, autoDetect: true, new SuppressSaveInterceptor(claimedRows));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NewService(suppressed).VerifyAsync(Email, "123456"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => NewService(suppressed).VerifyAsync(Email, "000000"));

        Assert.Empty(suppressed.ChangeTracker.Entries());
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(EmailOtpChallengeStatus.Active, row.Status);
        Assert.Equal(0, row.AttemptCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task No_mail_is_sent_when_the_pending_row_was_not_written(int claimedRows)
    {
        await using var ctx = NewContext(
            QueryTrackingBehavior.TrackAll, autoDetect: true, new SuppressSaveInterceptor(claimedRows));

        await Assert.ThrowsAsync<InvalidOperationException>(() => NewService(ctx).RequestAsync(Email));

        Assert.Equal(0, _sender.SendCount);
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Failed_save_leaves_nothing_for_the_callers_next_save()
    {
        var suppress = new SuppressSaveInterceptor(0);
        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true, suppress);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NewService(ctx).RequestAsync(Email));

        suppress.Enabled = false;
        await ctx.SaveChangesAsync(); // the caller goes on to save something of its own

        Assert.Empty(ctx.ChangeTracker.Entries());
        Assert.Empty(await RowsAsync());
    }

    [Fact]
    public async Task Cancelled_save_consumes_nothing_and_leaves_nothing_behind()
    {
        await using (var ctx = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true))
            await NewService(ctx).RequestAsync(Email);
        using var cts = new CancellationTokenSource();
        await using var cancelled = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true, new CancelOnSaveInterceptor(cts));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => NewService(cancelled).VerifyAsync(Email, "123456", cancellationToken: cts.Token));
        await cancelled.SaveChangesAsync();

        Assert.Empty(cancelled.ChangeTracker.Entries());
        Assert.Equal(EmailOtpChallengeStatus.Active, Assert.Single(await RowsAsync()).Status);
    }

    [Theory]
    [InlineData(SaveStyle.Twice)]
    [InlineData(SaveStyle.WithoutAccepting)]
    [InlineData(SaveStyle.ReportsZero)]
    [InlineData(SaveStyle.ClearsTracker)]
    [InlineData(SaveStyle.WritesDirectly)]
    public async Task Unusual_SaveChanges_overrides_that_do_save_keep_working(SaveStyle style)
    {
        await using var ctx = NewOverridingContext(style);
        EmailOtpService Service(string code = "000000") => new(
            _options, new EfEmailOtpStore<OverridingDbContext>(ctx, _clock), new SequenceEmailOtpCodeGenerator(code),
            new HmacEmailOtpHasher(_options), _sender, new DefaultEmailOtpEmailNormalizer(_options), _clock);

        await Service("111111").RequestAsync(Email);
        await Service("222222").RequestAsync(Email); // supersedes, then activates: two saves in one transaction

        Assert.Equal(4, (await Service().VerifyAsync(Email, "111111")).RemainingAttempts);
        Assert.True((await Service().VerifyAsync(Email, "222222")).Succeeded);
        Assert.False((await Service().VerifyAsync(Email, "222222")).Succeeded);
        Assert.Equal(1, Assert.Single(await RowsAsync(), r => r.Status == EmailOtpChallengeStatus.Verified).AttemptCount);
    }

    [Theory]
    [InlineData(false)] // the caller's hook undoes our change as soon as it is detected
    [InlineData(true)]  // the caller's override drops it from the tracker just before saving
    public async Task Saving_only_the_callers_rows_is_not_mistaken_for_saving_ours(bool clearBeforeSaving)
    {
        await using (var setup = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true))
            await NewService(setup).RequestAsync(Email);
        await using var ctx = NewOverridingContext(clearBeforeSaving ? SaveStyle.DropsOtpRow : SaveStyle.Normal);
        if (!clearBeforeSaving)
            ctx.ChangeTracker.StateChanged += (_, e) =>
            {
                if (e.Entry.Entity is EmailOtpChallenge && e.NewState == EntityState.Modified)
                    e.Entry.State = EntityState.Unchanged;
            };
        ctx.Add(new CallerRow());
        var store = new EfEmailOtpStore<OverridingDbContext>(ctx, _clock);
        var hash = new HmacEmailOtpHasher(_options).Hash("123456");

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.VerifyAsync(Email, "login", hash, 5));

        Assert.Equal(EmailOtpChallengeStatus.Active, Assert.Single(await RowsAsync()).Status);
    }

    [Theory]
    [InlineData(SaveStyle.UndoesOtpChange, false)]
    [InlineData(SaveStyle.UndoesOtpChange, true)] // still writes a row of the caller's, so the count is not zero
    [InlineData(SaveStyle.AcceptsWithoutSaving, false)]
    public async Task Change_dropped_during_the_save_is_not_reported_as_written(SaveStyle style, bool callerRow)
    {
        await using (var setup = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true))
            await NewService(setup).RequestAsync(Email);
        await using var ctx = NewOverridingContext(style);
        if (callerRow) ctx.Add(new CallerRow());
        var store = new EfEmailOtpStore<OverridingDbContext>(ctx, _clock);
        var hash = new HmacEmailOtpHasher(_options).Hash("123456");

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.VerifyAsync(Email, "login", hash, 5));

        Assert.Equal(EmailOtpChallengeStatus.Active, Assert.Single(await RowsAsync()).Status);
    }

    [Theory]
    [InlineData(SaveStyle.Normal)]
    [InlineData(SaveStyle.Twice)]
    [InlineData(SaveStyle.WithoutAccepting)]
    [InlineData(SaveStyle.ReportsZero)]
    [InlineData(SaveStyle.ClearsTracker)]
    public async Task Interceptor_that_replaces_the_row_version_does_not_look_like_a_conflict(SaveStyle style)
    {
        await using var ctx = NewOverridingContext(style, new NewVersionInterceptor());
        EmailOtpService Service(string code = "000000") => new(
            _options, new EfEmailOtpStore<OverridingDbContext>(ctx, _clock), new SequenceEmailOtpCodeGenerator(code),
            new HmacEmailOtpHasher(_options), _sender, new DefaultEmailOtpEmailNormalizer(_options), _clock);

        await Service("111111").RequestAsync(Email);
        await Service("222222").RequestAsync(Email);
        Assert.True((await Service().VerifyAsync(Email, "222222")).Succeeded);
        Assert.False((await Service().VerifyAsync(Email, "222222")).Succeeded);

        await Service("333333").RequestAsync(Email);
        for (var remaining = 4; remaining >= 0; remaining--)
            Assert.Equal(remaining, (await Service().VerifyAsync(Email, "wrong")).RemainingAttempts);
        Assert.False((await Service().VerifyAsync(Email, "333333")).Succeeded);
    }

    [Theory]
    [InlineData(SaveStyle.UndoesOtpChange)]
    [InlineData(SaveStyle.AcceptsWithoutSaving)]
    public async Task Replacing_the_row_version_does_not_hide_a_dropped_change(SaveStyle style)
    {
        await using (var setup = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true))
            await NewService(setup).RequestAsync(Email);
        await using var ctx = NewOverridingContext(style, new NewVersionInterceptor());
        var store = new EfEmailOtpStore<OverridingDbContext>(ctx, _clock);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.VerifyAsync(Email, "login", new HmacEmailOtpHasher(_options).Hash("123456"), 5));

        Assert.Equal(EmailOtpChallengeStatus.Active, Assert.Single(await RowsAsync()).Status);
    }

    [Theory]
    [InlineData(SaveStyle.Normal)]
    [InlineData(SaveStyle.ReportsZero)] // the outcome is read back after the cancellation
    public async Task Cancellation_after_the_save_does_not_hide_the_result(SaveStyle style)
    {
        await using (var setup = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true))
            await NewService(setup).RequestAsync(Email);
        using var cts = new CancellationTokenSource();
        await using var ctx = NewOverridingContext(style, new CancelAfterSaveInterceptor(cts));
        var store = new EfEmailOtpStore<OverridingDbContext>(ctx, _clock);

        var result = await store.VerifyAsync(Email, "login", new HmacEmailOtpHasher(_options).Hash("123456"), 5, cts.Token);

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(EmailOtpStoreVerificationOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task Unconfirmed_save_that_lost_a_race_is_retried()
    {
        // The save does nothing and another request changes the row first: neither the old nor the new version is
        // there, so the store reloads and decides again instead of guessing.
        await using (var setup = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true))
            await NewService(setup).RequestAsync(Email);
        await using var ctx = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true, new SuppressSaveInterceptor(0)
        {
            OnFirst = async () =>
            {
                await using var other = NewContext(QueryTrackingBehavior.TrackAll, autoDetect: true);
                Assert.True((await NewService(other).VerifyAsync(Email, "123456")).Succeeded);
            },
        });

        Assert.Equal(EmailOtpFailureReason.NotFound, (await NewService(ctx).VerifyAsync(Email, "123456")).FailureReason);
    }

    private static readonly IOptions<EmailOtpOptions> _options = Options.Create(new EmailOtpOptions { Secret = Pepper });

    private OverridingDbContext NewOverridingContext(SaveStyle style, params IInterceptor[] interceptors)
    {
        var ctx = new OverridingDbContext(
            new DbContextOptionsBuilder<OverridingDbContext>().UseSqlite(_conn).AddInterceptors(interceptors).Options, style);
        ctx.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS CallerRow (Id INTEGER PRIMARY KEY)");
        return ctx;
    }

    public enum SaveStyle { Normal, Twice, WithoutAccepting, ReportsZero, ClearsTracker, DropsOtpRow, UndoesOtpChange, AcceptsWithoutSaving, WritesDirectly }

    private sealed class CallerRow { public int Id { get; set; } }

    private sealed class OverridingDbContext(DbContextOptions<OverridingDbContext> options, SaveStyle style) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddEmailOtp();
            modelBuilder.Entity<CallerRow>().ToTable("CallerRow");
        }

        public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            if (style == SaveStyle.AcceptsWithoutSaving) // e.g. a dry run
            {
                ChangeTracker.AcceptAllChanges();
                return 0;
            }
            if (style == SaveStyle.WritesDirectly && ChangeTracker.Entries<EmailOtpChallenge>()
                    .SingleOrDefault(e => e.State == EntityState.Modified) is { } modified) // e.g. a bulk library: no EF events
            {
                var (row, previousVersion) = (modified.Entity, modified.Property(c => c.RowVersion).OriginalValue);
                var count = await Set<EmailOtpChallenge>()
                    .Where(c => c.Id == row.Id && c.RowVersion == previousVersion)
                    .ExecuteUpdateAsync(update => update
                        .SetProperty(c => c.Status, row.Status)
                        .SetProperty(c => c.AttemptCount, row.AttemptCount)
                        .SetProperty(c => c.ExpiresAt, row.ExpiresAt)
                        .SetProperty(c => c.UpdatedAt, row.UpdatedAt)
                        .SetProperty(c => c.RowVersion, row.RowVersion), cancellationToken);
                ChangeTracker.AcceptAllChanges();
                return count;
            }
            if (style is SaveStyle.DropsOtpRow or SaveStyle.UndoesOtpChange)
                foreach (var entry in ChangeTracker.Entries<EmailOtpChallenge>().ToList())
                    entry.State = style == SaveStyle.DropsOtpRow ? EntityState.Detached : EntityState.Unchanged;
            var written = await base.SaveChangesAsync(
                acceptAllChangesOnSuccess && style != SaveStyle.WithoutAccepting, cancellationToken);
            if (style == SaveStyle.ClearsTracker) ChangeTracker.Clear();
            return style switch
            {
                SaveStyle.Twice => await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken), // e.g. an outbox
                SaveStyle.ReportsZero => 0,
                _ => written,
            };
        }
    }

    private sealed class SuppressSaveInterceptor(int claimedRows) : SaveChangesInterceptor
    {
        public bool Enabled { get; set; } = true;
        public Func<Task>? OnFirst { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (OnFirst is { } action)
            {
                OnFirst = null;
                await action();
            }
            return Enabled ? InterceptionResult<int>.SuppressWithResult(claimedRows) : result;
        }
    }

    /// <summary>Gives every changed row a version of its own, as applications do for providers without rowversion.</summary>
    private sealed class NewVersionInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var entry in eventData.Context!.ChangeTracker.Entries<EmailOtpChallenge>())
                if (entry.State is EntityState.Added or EntityState.Modified)
                    entry.Property(c => c.RowVersion).CurrentValue = Guid.NewGuid().ToByteArray();
            return new(result);
        }
    }

    private sealed class CancelAfterSaveInterceptor(CancellationTokenSource cts) : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            return new(result);
        }
    }

    private sealed class CancelOnSaveInterceptor(CancellationTokenSource cts) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            return new(result);
        }
    }
}
