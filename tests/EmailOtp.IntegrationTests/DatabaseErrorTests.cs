using System.Data.Common;
using EmailOtp.IntegrationTests.Databases;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace EmailOtp.IntegrationTests;

/// <summary>
/// Conflicts the store resolves by retrying must be recognized whatever language the server reports them in,
/// and must not send a second mail or count an attempt twice.
/// </summary>
[Trait("Database", "SqlServer")]
public class SqlServerErrorTests
{
    private const string Email = "user@example.com";

    public static TheoryData<string> Languages => new() { "us_english", "한국어", "日本語", "Deutsch" };

    [Theory, MemberData(nameof(Languages))]
    public async Task Activation_recovers_from_a_duplicate_key(string language)
    {
        await using var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(Language: language));
        await DuplicateKey.AssertRecoversAsync(database);
    }

    [Theory, MemberData(nameof(Languages))]
    public async Task Deadlocked_wrong_code_is_counted_once(string language)
    {
        await using var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(Language: language));
        await using var setup = database.CreateApp();
        var code = await setup.RequestCodeAsync(Email);
        var deadlock = await DeadlockAsync(database);

        foreach (var command in new[] { "SELECT", "UPDATE" })
        {
            await using var app = database.CreateApp(configure: o => o.AddInterceptors(new FailCommand(command, deadlock, times: 1)));
            Assert.Equal(EmailOtpFailureReason.CodeMismatch, (await app.VerifyAsync(Email, "wrong")).FailureReason);
        }

        Assert.Equal("2", await database.ScalarAsync("SELECT AttemptCount FROM EmailOtpChallenges"));
        await using var verify = database.CreateApp(configure: o => o.AddInterceptors(new FailCommand("UPDATE", deadlock, times: 1)));
        Assert.True((await verify.VerifyAsync(Email, code)).Succeeded);
        Assert.False((await verify.VerifyAsync(Email, code)).Succeeded);
    }

    [Fact]
    public async Task Persistent_deadlock_is_reported_as_a_concurrency_failure()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        await using var setup = database.CreateApp();
        await setup.RequestCodeAsync(Email);
        var fail = new FailCommand("UPDATE", await DeadlockAsync(database), times: int.MaxValue);
        await using var app = database.CreateApp(configure: o => o.AddInterceptors(fail));

        await Assert.ThrowsAsync<EmailOtpConcurrencyException>(() => app.VerifyAsync(Email, "wrong"));

        Assert.InRange(fail.Count, 2, 20); // retried, but bounded
        Assert.Equal("0", await database.ScalarAsync("SELECT AttemptCount FROM EmailOtpChallenges"));
    }

    [Fact]
    public async Task Caller_transaction_is_refused_before_anything_is_written()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        await using var setup = database.CreateApp();
        await setup.RequestCodeAsync(Email);
        var fail = new FailCommand("UPDATE", await DeadlockAsync(database), times: 1);
        await using var context = database.CreateContext(o => o.AddInterceptors(fail));
        await using var services = new ServiceCollection()
            .AddSingleton(context)
            .AddEmailOtp(o => o.Secret = "integration-test-secret-0123456789").UseEntityFramework<TestDbContext>().Services
            .BuildServiceProvider();
        await using var transaction = await context.Database.BeginTransactionAsync();

        // A rollback of the caller's transaction would undo the counted attempt, so the store does not start.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => services.GetRequiredService<IEmailOtpStore>()
            .VerifyAsync(Email, EmailOtpPurposes.Login, new byte[32], 5));

        Assert.StartsWith("EmailOtp must not be called inside a transaction you opened", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, fail.Count);
        Assert.Equal("0", await database.ScalarAsync("SELECT AttemptCount FROM EmailOtpChallenges"));
    }

    [Fact]
    public async Task Other_database_errors_are_not_retried()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        await using var setup = database.CreateApp();
        await setup.RequestCodeAsync(Email);
        var divideByZero = await Assert.ThrowsAsync<SqlException>(() => database.ScalarAsync("SELECT 1/0"));
        var fail = new FailCommand("UPDATE", divideByZero, times: int.MaxValue);
        await using var app = database.CreateApp(configure: o => o.AddInterceptors(fail));

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => app.VerifyAsync(Email, "wrong"));

        Assert.Same(divideByZero, error.InnerException);
        Assert.Equal(1, fail.Count);
    }

    /// <summary>A genuine error 1205 from this server, in this database's session language.</summary>
    private static async Task<SqlException> DeadlockAsync(SqlServerDatabase database)
    {
        await using var victim = new SqlConnection(database.ConnectionString);
        await using var other = new SqlConnection(database.ConnectionString);
        await victim.OpenAsync();
        await other.OpenAsync();
        Task Run(SqlConnection connection, string sql) => new SqlCommand(sql, connection).ExecuteNonQueryAsync();

        await Run(victim, "CREATE TABLE A (Id int); INSERT A VALUES (1); CREATE TABLE B (Id int); INSERT B VALUES (1)");
        await Run(victim, "SET DEADLOCK_PRIORITY LOW; BEGIN TRAN; UPDATE A SET Id = 2");
        await Run(other, "BEGIN TRAN; UPDATE B SET Id = 2");
        var blocked = Run(other, "UPDATE A SET Id = 3; ROLLBACK");
        var error = await Assert.ThrowsAsync<SqlException>(() => Run(victim, "UPDATE B SET Id = 3"));
        await blocked;
        Assert.Equal(1205, error.Number);
        return error;
    }

    /// <summary>Fails the first matching commands on the challenge table, as if the server had rolled them back.</summary>
    private sealed class FailCommand(string verb, Exception error, int times) : DbCommandInterceptor
    {
        private int _count;

        public int Count => _count;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(verb + " ", StringComparison.Ordinal)
                && (verb != "SELECT" || !command.CommandText.Contains("UPDATE ", StringComparison.Ordinal))
                && _count < times)
            {
                _count++;
                throw error;
            }
            return new(result);
        }
    }
}

[Trait("Database", "PostgreSQL")]
public class PostgreSqlErrorTests
{
    [Fact]
    public async Task Activation_recovers_from_a_duplicate_key()
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        await DuplicateKey.AssertRecoversAsync(database);
    }
}

/// <summary>
/// Makes another request win the slot between activation's read and its write, so the unique index rejects the
/// write with the provider's own duplicate-key error.
/// </summary>
internal static class DuplicateKey
{
    public static async Task AssertRecoversAsync(TestDatabase database)
    {
        const string email = "user@example.com";
        await using var setup = database.CreateApp();
        Assert.True((await setup.VerifyAsync(email, await setup.RequestCodeAsync(email))).Succeeded); // a used row to revive

        var race = new ActivateRivalBeforeFirstUpdate(database);
        await using var app = database.CreateApp(configure: o => o.AddInterceptors(race));
        var code = await app.RequestCodeAsync(email);

        Assert.True(race.Fired);
        Assert.Equal(1, app.Outbox.Count);
        Assert.Equal("1", await database.ScalarAsync("SELECT COUNT(*) FROM \"EmailOtpChallenges\" WHERE \"Status\" = 0"));
        Assert.True((await app.VerifyAsync(email, code)).Succeeded);
    }

    private sealed class ActivateRivalBeforeFirstUpdate(TestDatabase database) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.Contains("UPDATE ", StringComparison.Ordinal))
            {
                Fired = true;
                await database.ScalarAsync("UPDATE \"EmailOtpChallenges\" SET \"Status\" = 0 WHERE \"Status\" = 1");
            }
            return result;
        }
    }
}
