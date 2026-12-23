using System.Data.Common;
using EmailOtp.IntegrationTests.Databases;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
#if PUBLISHED_PACKAGE
using ActivationRefused = EmailOtp.EmailOtpConcurrencyException; // 0.2.2 and earlier throw the base type
#else
using ActivationRefused = EmailOtp.EmailOtpActivationException;
#endif

namespace EmailOtp.IntegrationTests;

/// <summary>
/// Activation runs after the mail has gone out, so it has to survive retrying execution strategies, transient
/// faults and lost commit responses by itself: the whole request must never be repeated.
/// </summary>
public abstract class ActivationReliabilityTests
{
    private const string Email = "user@example.com";

    protected abstract Task<TestDatabase> CreateDatabaseAsync();

    /// <summary>Turns on the provider's retrying strategy, with division by zero added as a transient error.</summary>
    protected abstract void EnableRetry(TestDatabase database, DbContextOptionsBuilder builder);

    public enum Strategy { Default, Retrying, RetryingInsideSingleAttempt }

    [Theory]
    [InlineData(Strategy.Default)]
    [InlineData(Strategy.Retrying)]
    [InlineData(Strategy.RetryingInsideSingleAttempt)]
    public async Task Codes_are_issued_replaced_and_verified(Strategy strategy)
    {
        await using var database = await CreateDatabaseAsync();
        await using var app = CreateApp(database, strategy);

        var first = await RequestAsync(database, app, strategy);
        var second = await RequestAsync(database, app, strategy);

        Assert.Equal(2, app.Outbox.Count);
        if (first != second)
            Assert.False((await app.VerifyAsync(Email, first)).Succeeded);
        Assert.True((await app.VerifyAsync(Email, second)).Succeeded);
        Assert.False((await app.VerifyAsync(Email, second)).Succeeded);
    }

    [Fact]
    public async Task Transient_faults_repeat_the_activation_but_not_the_mail()
    {
        await using var database = await CreateDatabaseAsync();
        var transient = await Assert.ThrowsAnyAsync<DbException>(() => database.ScalarAsync("SELECT 1/0"));
        var fault = new FailUpdates(transient, times: 2);
        await using var app = CreateApp(database, Strategy.Retrying, fault);

        var code = await app.RequestCodeAsync(Email);

        Assert.Equal(2, fault.Count);
        Assert.Equal(1, app.Outbox.Count);
        Assert.True((await app.VerifyAsync(Email, code)).Succeeded);
    }

    [Fact]
    public async Task Without_a_retrying_strategy_other_faults_are_not_repeated()
    {
        await using var database = await CreateDatabaseAsync();
        var error = await Assert.ThrowsAnyAsync<DbException>(() => database.ScalarAsync("SELECT 1/0"));
        var fault = new FailUpdates(error, times: int.MaxValue);
        await using var app = CreateApp(database, Strategy.Default, fault);

        var thrown = await Assert.ThrowsAsync<DbUpdateException>(() => app.RequestCodeAsync(Email));

        Assert.Same(error, thrown.InnerException);
        Assert.Equal(1, fault.Count);
        Assert.Equal(1, app.Outbox.Count);
    }

    [Theory]
    [InlineData(Strategy.Default, true)]
    [InlineData(Strategy.Default, false)]
    [InlineData(Strategy.Retrying, true)]
    [InlineData(Strategy.Retrying, false)]
    [InlineData(Strategy.RetryingInsideSingleAttempt, true)]
    [InlineData(Strategy.RetryingInsideSingleAttempt, false)]
    public async Task Unknown_commit_outcome_is_settled_without_a_second_mail(Strategy strategy, bool committed)
    {
        await using var database = await CreateDatabaseAsync();
        var fault = new FailCommits(committed, times: 1);
        await using var app = CreateApp(database, strategy, fault);

        var code = await RequestAsync(database, app, strategy);

        Assert.Equal(1, app.Outbox.Count);
        Assert.Equal(committed ? 1 : 2, fault.Commits); // an activation that did commit is not repeated
        Assert.True((await app.VerifyAsync(Email, code)).Succeeded);
        Assert.False((await app.VerifyAsync(Email, code)).Succeeded);
    }

    [Theory]
    [InlineData(Strategy.Default, true)]
    [InlineData(Strategy.Default, false)]
    [InlineData(Strategy.Retrying, true)]
    [InlineData(Strategy.Retrying, false)]
    public async Task Interceptor_that_replaces_the_row_version_does_not_disturb_activation(Strategy strategy, bool committed)
    {
        await using var database = await CreateDatabaseAsync();
        var fault = new FailCommits(committed, times: 1);
        await using var app = CreateApp(database, strategy, new NewVersionInterceptor(), fault);

        await app.RequestCodeAsync(Email); // the first commit fails or its response is lost
        var code = await app.RequestCodeAsync(Email);

        Assert.Equal(2, app.Outbox.Count);
        Assert.Equal(committed ? 2 : 3, fault.Commits);
        Assert.Equal(4, (await app.VerifyAsync(Email, "wrong")).RemainingAttempts);
        Assert.True((await app.VerifyAsync(Email, code)).Succeeded);
        Assert.False((await app.VerifyAsync(Email, code)).Succeeded);
    }

    [Fact]
    public async Task Code_used_before_the_lost_commit_is_settled_counts_as_activated()
    {
        await using var database = await CreateDatabaseAsync();
        await using var other = database.CreateApp();
        EmailOtpApp? app = null;
        var fault = new FailCommits(committed: true, times: 1)
        {
            BeforeFailing = async () => Assert.True((await other.VerifyAsync(Email, app!.Outbox.LastCode(Email))).Succeeded),
        };
        await using var issuing = app = CreateApp(database, Strategy.Default, fault);

        var code = await issuing.RequestCodeAsync(Email); // does not throw

        Assert.Equal(1, issuing.Outbox.Count);
        Assert.False((await issuing.VerifyAsync(Email, code)).Succeeded); // and does not bring the code back
    }

    [Fact]
    public async Task Commits_that_keep_failing_surface_the_original_error_and_keep_the_old_code()
    {
        await using var database = await CreateDatabaseAsync();
        await using var setup = database.CreateApp();
        var old = await setup.RequestCodeAsync(Email);
        var fault = new FailCommits(committed: false, times: int.MaxValue);
        await using var app = CreateApp(database, Strategy.Default, fault);

        await Assert.ThrowsAsync<CommitFault>(() => app.RequestCodeAsync(Email));

        Assert.Equal(2, fault.Commits);
        Assert.Equal(1, app.Outbox.Count);
        Assert.True((await setup.VerifyAsync(Email, old)).Succeeded);
    }

    [Fact]
    public async Task Code_that_expired_after_a_rolled_back_commit_is_not_reported_as_activated()
    {
        await using var database = await CreateDatabaseAsync();
        var transient = await Assert.ThrowsAnyAsync<DbException>(() => database.ScalarAsync("SELECT 1/0"));
        // The promotion is not committed; by the replay the deadline has passed, and the response to committing
        // the expiry is lost as well, so the strategy replays once more and finds the row expired.
        var fault = new ExpireBetweenCommits(transient);
        await using var app = database.CreateApp(o => o.Expiry = ExpireBetweenCommits.Expiry, o =>
        {
            EnableRetry(database, o);
            o.AddInterceptors(fault);
        });

        await Assert.ThrowsAsync<EmailOtpConcurrencyException>(() => app.RequestCodeAsync(Email));

        Assert.Equal(2, fault.Commits);
        Assert.Equal("3", await database.ScalarAsync("""SELECT "Status" FROM "EmailOtpChallenges" """)); // Expired
    }

    [Fact]
    public async Task Activation_that_waits_past_the_delivery_deadline_leaves_the_current_code()
    {
        await using var database = await CreateDatabaseAsync();
        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var blocker = new HoldRowOnFirstUpdate(database, clock, TimeSpan.FromMinutes(11));
        await using var app = database.CreateApp(configure: o => o.AddInterceptors(blocker), clock: clock);
        await app.RequestCodeAsync(Email);
        var current = await database.ScalarAsync("""SELECT "Id" FROM "EmailOtpChallenges" WHERE "Status" = 0""");

        // Replacing the code has to wait for another transaction's lock on the current row. Meanwhile the new code's
        // delivery deadline (10 minutes) passes.
        blocker.Armed = true;
        var ex = await Assert.ThrowsAsync<ActivationRefused>(() => app.RequestCodeAsync(Email));

        // The same exception as for a deadline that had passed before the activation began. The mail was sent.
        Assert.Contains("deadline has passed", ex.Message);
        Assert.True(blocker.Waited);
        Assert.Equal(2, app.Outbox.Count);
        Assert.Equal(current, await database.ScalarAsync("""SELECT "Id" FROM "EmailOtpChallenges" WHERE "Status" = 0"""));
        Assert.Equal("1", await database.ScalarAsync("""SELECT COUNT(*) FROM "EmailOtpChallenges" WHERE "Status" = 3""")); // Expired
        Assert.Equal("2", await database.ScalarAsync("""SELECT COUNT(*) FROM "EmailOtpChallenges" """));
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>
    /// Once armed, makes the first UPDATE wait: another transaction locks the active row, advances the clock and
    /// commits after a short delay.
    /// </summary>
    private sealed class HoldRowOnFirstUpdate(TestDatabase database, ManualClock clock, TimeSpan advance) : DbCommandInterceptor
    {
        private int _tripped;

        public bool Armed { get; set; }

        public bool Waited { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await HoldAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await HoldAsync(command);
            return result;
        }

        private async Task HoldAsync(DbCommand command)
        {
            if (!Armed || !command.CommandText.Contains("UPDATE ", StringComparison.Ordinal)
                || Interlocked.Exchange(ref _tripped, 1) != 0)
                return;

            var other = database.CreateContext();
            var tx = await other.Database.BeginTransactionAsync();
            await other.Database.ExecuteSqlRawAsync(
                """UPDATE "EmailOtpChallenges" SET "UpdatedAt" = "UpdatedAt" WHERE "Status" = 0""");
            _ = Task.Run(async () =>
            {
                await Task.Delay(500);
                clock.Advance(advance);
                Waited = true;
                await tx.CommitAsync();
                await tx.DisposeAsync();
                await other.DisposeAsync();
            });
        }
    }

    [Fact]
    public async Task Code_revoked_after_a_rolled_back_commit_is_not_reported_as_activated()
    {
        await using var database = await CreateDatabaseAsync();
        await using var setup = database.CreateApp();
        var old = await setup.RequestCodeAsync(Email);
        var fault = new FailCommits(committed: false, times: 1)
        {
            // What a concurrent InvalidateAsync does to a pending challenge (6), once the locks are gone.
            AfterRollback = () => database.ScalarAsync("""UPDATE "EmailOtpChallenges" SET "Status" = 7 WHERE "Status" = 6"""),
        };
        await using var app = CreateApp(database, Strategy.Default, fault);

        await Assert.ThrowsAsync<ActivationRefused>(() => app.RequestCodeAsync(Email));

        Assert.False((await app.VerifyAsync(Email, app.Outbox.LastCode(Email))).Succeeded);
        Assert.True((await setup.VerifyAsync(Email, old)).Succeeded); // never replaced
    }

    protected EmailOtpApp CreateApp(TestDatabase database, Strategy strategy, params IInterceptor[] interceptors)
        => database.CreateApp(configure: o =>
        {
            if (strategy != Strategy.Default)
                EnableRetry(database, o);
            o.AddInterceptors(interceptors);
        });

    /// <summary>Requests a code, inside a single-attempt strategy if asked: the workaround applications used.</summary>
    private static async Task<string> RequestAsync(TestDatabase database, EmailOtpApp app, Strategy strategy)
    {
        if (strategy != Strategy.RetryingInsideSingleAttempt)
            return await app.RequestCodeAsync(Email);
        await using var context = database.CreateContext();
        return await new SingleAttempt(context).ExecuteAsync(() => app.RequestCodeAsync(Email));
    }

    private sealed class SingleAttempt(DbContext context) : ExecutionStrategy(context, 0, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => false;
    }

    private sealed class NewVersionInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var entry in eventData.Context!.ChangeTracker.Entries())
                if (entry.State is EntityState.Added or EntityState.Modified)
                    entry.Property("RowVersion").CurrentValue = Guid.NewGuid().ToByteArray();
            return new(result);
        }
    }

    private sealed class CommitFault() : Exception("The connection was lost during commit.");

    /// <summary>Fails commits, either after the server committed (lost response) or instead of committing.</summary>
    private sealed class FailCommits(bool committed, int times) : DbTransactionInterceptor
    {
        public int Commits { get; private set; }

        public Func<Task>? BeforeFailing { get; init; }

        public Func<Task>? AfterRollback { get; init; }

        public override Task TransactionRolledBackAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
            => Commits == 1 && AfterRollback is not null ? AfterRollback() : Task.CompletedTask;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            Commits++;
            return !committed && Commits <= times ? throw new CommitFault() : new(result);
        }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (!committed || Commits > times)
                return;
            if (BeforeFailing is not null)
                await BeforeFailing();
            throw new CommitFault();
        }
    }

    private sealed class ExpireBetweenCommits(Exception transient) : DbTransactionInterceptor
    {
        public static readonly TimeSpan Expiry = TimeSpan.FromSeconds(3);

        public int Commits { get; private set; }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (++Commits > 1)
                return result;
            await Task.Delay(Expiry, cancellationToken);
            throw transient;
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
            => Commits == 2 ? throw transient : Task.CompletedTask;
    }

    /// <summary>Fails the first updates; only activation updates rows while a code is being issued.</summary>
    private sealed class FailUpdates(Exception error, int times) : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("UPDATE ", StringComparison.Ordinal) || Count >= times)
                return new(result);
            Count++;
            throw error;
        }
    }
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerActivationReliabilityTests : ActivationReliabilityTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqlServerDatabase.CreateAsync();

    protected override void EnableRetry(TestDatabase database, DbContextOptionsBuilder builder)
        => builder.UseSqlServer(((SqlServerDatabase)database).ConnectionString,
            o => o.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), [8134]));

    [Theory]
    [InlineData(Strategy.Default)]
    [InlineData(Strategy.Retrying)]
    public async Task Connection_killed_at_commit_is_recovered(Strategy strategy)
    {
        await using var database = await CreateDatabaseAsync();
        await using var app = CreateApp(database, strategy, new KillSessionAtCommit(database));

        var code = await app.RequestCodeAsync("user@example.com");

        Assert.Equal(1, app.Outbox.Count);
        Assert.True((await app.VerifyAsync("user@example.com", code)).Succeeded);
    }

    /// <summary>Ends the server session just before the first commit, so the driver reports a real broken connection.</summary>
    private sealed class KillSessionAtCommit(TestDatabase database) : DbTransactionInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (_done)
                return result;
            _done = true;
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT @@SPID";
            var session = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
            await database.ScalarAsync($"KILL {session}");
            return result;
        }
    }
}

[Trait("Database", "PostgreSQL")]
public sealed class PostgreSqlActivationReliabilityTests : ActivationReliabilityTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await PostgreSqlDatabase.CreateAsync();

    protected override void EnableRetry(TestDatabase database, DbContextOptionsBuilder builder)
        => builder.UseNpgsql(((PostgreSqlDatabase)database).ConnectionString,
            o => o.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), ["22012"]));
}
