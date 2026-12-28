using EmailOtp.IntegrationTests.Databases;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace EmailOtp.IntegrationTests;

/// <summary>The guarantees every supported database must keep, through the public API.</summary>
public abstract class InvariantTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly ITestOutputHelper _output = output;

    private const string Email = "user@example.com";

    private TestDatabase _database = null!;

    protected abstract Task<TestDatabase> CreateDatabaseAsync();

    public async Task InitializeAsync() => _database = await CreateDatabaseAsync();

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    [Fact]
    public async Task Code_succeeds_once()
    {
        await using var app = _database.CreateApp();
        var code = await app.RequestCodeAsync(Email);

        Assert.True((await app.VerifyAsync(Email, code)).Succeeded);
        Assert.Equal(EmailOtpFailureReason.NotFound, (await app.VerifyAsync(Email, code)).FailureReason);
    }

    [Fact]
    public async Task New_code_replaces_the_previous_one()
    {
        await using var app = _database.CreateApp(o => o.CodeLength = 12);
        var first = await app.RequestCodeAsync(Email);
        var second = await app.RequestCodeAsync(Email);

        Assert.Equal(EmailOtpFailureReason.CodeMismatch, (await app.VerifyAsync(Email, first)).FailureReason);
        Assert.True((await app.VerifyAsync(Email, second)).Succeeded);
    }

    [Fact]
    public async Task Correct_code_is_refused_after_the_attempt_limit()
    {
        await using var app = _database.CreateApp(o => o.MaxAttempts = 3);
        var code = await app.RequestCodeAsync(Email);

        Assert.Equal(2, (await app.VerifyAsync(Email, "wrong")).RemainingAttempts);
        Assert.Equal(1, (await app.VerifyAsync(Email, "wrong")).RemainingAttempts);
        Assert.Equal(EmailOtpFailureReason.MaxAttemptsExceeded, (await app.VerifyAsync(Email, "wrong")).FailureReason);
        Assert.False((await app.VerifyAsync(Email, code)).Succeeded);
    }

    [Fact]
    public async Task Parallel_verification_succeeds_exactly_once()
    {
        await using var app = _database.CreateApp();
        var code = await app.RequestCodeAsync(Email);

        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => app.VerifyAsync(Email, code))));

        Assert.Single(results, r => r.Succeeded);
    }

    [Fact]
    public async Task Parallel_wrong_codes_never_exceed_the_attempt_limit()
    {
        const int max = 5;
        await using var app = _database.CreateApp(o => o.MaxAttempts = max);
        var code = await app.RequestCodeAsync(Email);

        var results = await Task.WhenAll(Enumerable.Range(0, 24)
            .Select(_ => Task.Run(() => OrConflict(() => app.VerifyAsync(Email, "wrong")))));

        // A conflict is a documented outcome: that attempt was not evaluated.
        var evaluated = results.Count(r => r?.FailureReason
            is EmailOtpFailureReason.CodeMismatch or EmailOtpFailureReason.MaxAttemptsExceeded);
        var stored = int.Parse((await _database.ScalarAsync($"SELECT MAX(\"AttemptCount\") FROM {Table()}"))!);
        Assert.InRange(evaluated, 1, max);
        Assert.Equal(evaluated, stored);
        Assert.DoesNotContain(results, r => r is { Succeeded: true });
        // Use up whatever the conflicts left, then the correct code must be refused.
        for (var i = stored; i < max; i++)
            await app.VerifyAsync(Email, "wrong");
        Assert.False((await app.VerifyAsync(Email, code)).Succeeded);
    }

    [Fact]
    public async Task Parallel_requests_leave_exactly_one_active_code()
    {
        const int requests = 8;
        await using var app = _database.CreateApp();

        var results = await Task.WhenAll(Enumerable.Range(0, requests)
            .Select(_ => Task.Run(async () =>
            {
                try { return await app.RequestCodeAsync(Email); }
#if !PACKAGE_BASELINE
                catch (EmailOtpActivationException) { return "refused"; }
#endif
                catch (EmailOtpConcurrencyException) { return null; }
            })));

        // Conflicts and refusals are allowed and counted apart from successes; any other exception fails the test.
        // A refusal is a request whose activation finished after that of a request issued later.
        var refused = results.Count(r => r == "refused");
        var conflicts = results.Count(r => r is null);
        var succeeded = requests - refused - conflicts;
        _output.WriteLine($"succeeded={succeeded} refused={refused} conflicts={conflicts}");
        Assert.InRange(succeeded, 1, requests);
        var rows = Table();
        Assert.Equal("1", await _database.ScalarAsync($"SELECT COUNT(*) FROM {rows} WHERE \"Status\" = 0"));
        // Each successful request activated its row and only one is still active; each refused row was ended as
        // superseded.
        Assert.Equal($"{succeeded - 1 + refused}", await _database.ScalarAsync($"SELECT COUNT(*) FROM {rows} WHERE \"Status\" = 2"));
#if !PACKAGE_BASELINE
        // The active code is the one issued last among those that were activated or refused (not so in 0.2.2).
        Assert.Equal("0", await _database.ScalarAsync(
            $"SELECT COUNT(*) FROM {rows} WHERE \"Status\" = 2 AND \"CreatedAt\" > (SELECT \"CreatedAt\" FROM {rows} WHERE \"Status\" = 0)"));
#endif
    }

    [Fact]
    public async Task Database_refuses_a_second_active_code_for_the_same_slot()
    {
        await using var app = _database.CreateApp();
        await app.RequestCodeAsync(Email);
        await app.RequestCodeAsync(Email); // leaves one superseded and one active row

        var rows = Table();
        Assert.Equal("2", await _database.ScalarAsync($"SELECT COUNT(*) FROM {rows}"));
        Assert.Equal("1", await _database.ScalarAsync($"SELECT COUNT(*) FROM {rows} WHERE \"Status\" = 0"));
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(
            () => _database.ScalarAsync($"UPDATE {rows} SET \"Status\" = 0"));
    }

    private string Table()
    {
        using var context = _database.CreateContext();
        return $"\"{context.Model.GetEntityTypes().Single().GetTableName()}\"";
    }

#if !PACKAGE_BASELINE
    [Fact]
    public async Task The_store_refuses_an_empty_id_before_anything_is_saved()
    {
        await using var app = _database.CreateApp();
        var now = DateTimeOffset.UtcNow;

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => app.CreatePendingAsync(
            new EmailOtpPendingChallenge(Guid.Empty, Email, EmailOtpPurposes.Login, [1, 2, 3], now.AddMinutes(10), now)));

        Assert.Equal("challenge", ex.ParamName);
        Assert.Equal("0", await _database.ScalarAsync($"SELECT COUNT(*) FROM {Table()}"));
        Assert.Equal(0, app.Outbox.Count);
    }
#endif

    [Fact]
    public async Task The_store_saves_the_id_it_is_given()
    {
        await using var app = _database.CreateApp();
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await app.CreatePendingAsync(
            new EmailOtpPendingChallenge(id, Email, EmailOtpPurposes.Login, [1, 2, 3], now.AddMinutes(10), now));

        // No value generator replaced it: the row has exactly this id.
        Assert.Equal(id, Guid.Parse((await _database.ScalarAsync($"SELECT \"Id\" FROM {Table()}"))!));
    }

    /// <summary>Null when the library reports a concurrency conflict.</summary>
    private static async Task<T?> OrConflict<T>(Func<Task<T>> action) where T : class
    {
        try { return await action(); }
        catch (EmailOtpConcurrencyException) { return null; }
    }
}

[Trait("Database", "SQLite")]
public sealed class SqliteInvariantTests(ITestOutputHelper output) : InvariantTests(output)
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqliteDatabase.CreateAsync();
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerInvariantTests(ITestOutputHelper output) : InvariantTests(output)
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqlServerDatabase.CreateAsync();
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerSnapshotInvariantTests(ITestOutputHelper output) : InvariantTests(output)
{
    protected override async Task<TestDatabase> CreateDatabaseAsync()
        => await SqlServerDatabase.CreateAsync(new SqlServerSettings(ReadCommittedSnapshot: true));
}

[Trait("Database", "PostgreSQL")]
public sealed class PostgreSqlInvariantTests(ITestOutputHelper output) : InvariantTests(output)
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await PostgreSqlDatabase.CreateAsync();
}
