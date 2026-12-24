using EmailOtp.IntegrationTests.Databases;

namespace EmailOtp.IntegrationTests;

/// <summary>
/// A normalized email that starts or ends with white space is rejected before the database is used, on every
/// provider. A row saved with such an address before 0.3.0 is left as it is and can no longer be verified.
/// Behavior added after 0.2.2, so a build against a 0.2.2 or earlier package leaves this file out.
/// </summary>
public abstract class WhiteSpaceRuleTests : IAsyncLifetime
{
    private TestDatabase _database = null!;

    protected abstract Task<TestDatabase> CreateDatabaseAsync();

    public async Task InitializeAsync() => _database = await CreateDatabaseAsync();

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Theory]
    [InlineData("user@example.com ")]
    [InlineData(" user@example.com")]
    [InlineData("user@example.com\t")]
    [InlineData("user@example.com\u00A0")]
    [InlineData("\u3000user@example.com")]
    public async Task A_result_with_surrounding_white_space_never_reaches_the_database(string normalized)
    {
        await using var app = _database.CreateApp(normalizer: new Fixed(normalized));

        await Assert.ThrowsAsync<ArgumentException>(() => app.RequestCodeAsync("input"));
        await Assert.ThrowsAsync<ArgumentException>(() => app.VerifyAsync("input", "123456"));

        Assert.Equal(0, app.Outbox.Count);
        Assert.Equal("0", await _database.ScalarAsync($"SELECT COUNT(*) FROM {Q("EmailOtpChallenges")}"));
    }

    [Fact]
    public async Task A_row_saved_with_trailing_white_space_is_kept_and_does_not_verify()
    {
        await using var app = _database.CreateApp();
        var code = await app.RequestCodeAsync("user@example.com");
        // As a custom normalizer that did not trim could have saved it before 0.3.0.
        await _database.ScalarAsync(
            $"UPDATE {Q("EmailOtpChallenges")} SET {Q("Email")} = 'user@example.com ' WHERE {Q("Email")} = 'user@example.com'");
        var before = await RowAsync();

        await using var keeping = _database.CreateApp(normalizer: new Fixed("user@example.com "));
        await Assert.ThrowsAsync<ArgumentException>(() => keeping.VerifyAsync("input", code));
        // SQL Server compares 'user@example.com ' equal to 'user@example.com', also with a binary collation; the
        // store's exact comparison still keeps the code from verifying for the address without the space.
        Assert.False((await app.VerifyAsync("user@example.com", code)).Succeeded);

        Assert.Equal(before, await RowAsync());
    }

    private Task<string?> RowAsync()
        => _database.ScalarAsync(
            ($"SELECT {Q("Email")} || '|' || CAST({Q("Status")} AS varchar(10)) || '|' || CAST({Q("AttemptCount")} AS varchar(10)) " +
             $"FROM {Q("EmailOtpChallenges")}").Replace("||", ConcatOperator));

    protected virtual string ConcatOperator => "||";

    /// <summary>A quoted identifier; PostgreSQL folds unquoted names to lower case.</summary>
    protected virtual string Q(string name) => name;

    private sealed class Fixed(string normalized) : IEmailOtpEmailNormalizer
    {
        public string Normalize(string email) => normalized;
    }
}

[Trait("Database", "SQLite")]
public sealed class SqliteWhiteSpaceRuleTests : WhiteSpaceRuleTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqliteDatabase.CreateAsync();
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerWhiteSpaceRuleTests : WhiteSpaceRuleTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqlServerDatabase.CreateAsync();

    protected override string ConcatOperator => "+";

    /// <summary>Why the rule matters on SQL Server: trailing spaces are ignored in comparisons, binary or not.</summary>
    [Fact]
    public async Task Sql_server_ignores_trailing_spaces_also_with_the_binary_collation()
    {
        await using var database = await SqlServerDatabase.CreateAsync();

        Assert.Equal("1", await database.ScalarAsync(
            "SELECT CASE WHEN N'user@example.com ' COLLATE Latin1_General_100_BIN2 = N'user@example.com' THEN 1 ELSE 0 END"));
    }
}

[Trait("Database", "PostgreSQL")]
public sealed class PostgreSqlWhiteSpaceRuleTests : WhiteSpaceRuleTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await PostgreSqlDatabase.CreateAsync();

    protected override string Q(string name) => $"\"{name}\"";
}
