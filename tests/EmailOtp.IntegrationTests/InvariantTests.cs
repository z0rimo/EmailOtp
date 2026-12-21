using EmailOtp.IntegrationTests.Databases;
using Microsoft.EntityFrameworkCore;

namespace EmailOtp.IntegrationTests;

/// <summary>The guarantees every supported database must keep, through the public API.</summary>
public abstract class InvariantTests : IAsyncLifetime
{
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
    public async Task Database_refuses_a_second_active_code_for_the_same_slot()
    {
        await using var app = _database.CreateApp();
        await app.RequestCodeAsync(Email);
        await app.RequestCodeAsync(Email); // leaves one superseded and one active row

        await using var context = _database.CreateContext();
        var table = context.Model.GetEntityTypes().Single();
        var rows = $"\"{table.GetTableName()}\"";
        Assert.Equal("2", await _database.ScalarAsync($"SELECT COUNT(*) FROM {rows}"));
        Assert.Equal("1", await _database.ScalarAsync($"SELECT COUNT(*) FROM {rows} WHERE \"Status\" = 0"));
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(
            () => _database.ScalarAsync($"UPDATE {rows} SET \"Status\" = 0"));
    }
}

[Trait("Database", "SQLite")]
public sealed class SqliteInvariantTests : InvariantTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqliteDatabase.CreateAsync();
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerInvariantTests : InvariantTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqlServerDatabase.CreateAsync();
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerSnapshotInvariantTests : InvariantTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync()
        => await SqlServerDatabase.CreateAsync(new SqlServerSettings(ReadCommittedSnapshot: true));
}

[Trait("Database", "PostgreSQL")]
public sealed class PostgreSqlInvariantTests : InvariantTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await PostgreSqlDatabase.CreateAsync();
}
