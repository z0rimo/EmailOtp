using EmailOtp.IntegrationTests.Databases;
using Microsoft.EntityFrameworkCore;

namespace EmailOtp.IntegrationTests;

/// <summary>Hash formats and secret rotation keep the guarantees of verification on every database.</summary>
public abstract class HashFormatInvariantTests : IAsyncLifetime
{
    private const string Email = "user@example.com";
    private const string SecretA = "integration-test-secret-0123456789";
    private const string SecretB = "integration-test-rotated-secret-987";

    private TestDatabase _database = null!;

    protected abstract Task<TestDatabase> CreateDatabaseAsync();

    public async Task InitializeAsync() => _database = await CreateDatabaseAsync();

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private static Action<EmailOtpOptions> V2(string secret = SecretA, int keyId = 1)
        => o => { o.Secret = secret; o.SecretKeyId = keyId; o.HashFormat = EmailOtpHashFormat.V2; };

    private static Action<EmailOtpOptions> Rotated(EmailOtpHashFormat format = EmailOtpHashFormat.V2)
        => o =>
        {
            o.Secret = SecretB;
            o.SecretKeyId = 2;
            o.HashFormat = format;
            o.PreviousSecrets.Add(new EmailOtpPreviousSecret(1, SecretA));
        };

    [Fact]
    public async Task A_v2_code_is_stored_in_50_bytes_and_verifies_once()
    {
        await using var app = _database.CreateApp(V2());
        var code = await app.RequestCodeAsync(Email);

        Assert.Equal("50", await _database.ScalarAsync(LengthSql()));
        Assert.True((await app.VerifyAsync(Email, code)).Succeeded);
        Assert.Equal(EmailOtpFailureReason.NotFound, (await app.VerifyAsync(Email, code)).FailureReason);
    }

    [Fact]
    public async Task After_a_rotation_v1_and_v2_codes_of_the_previous_secret_verify()
    {
        string v1, v2;
        await using (var before = _database.CreateApp(o => o.Secret = SecretA))
            v1 = await before.RequestCodeAsync("v1@example.com");
        await using (var before = _database.CreateApp(V2()))
            v2 = await before.RequestCodeAsync("v2@example.com");

        await using var after = _database.CreateApp(Rotated());
        Assert.True((await after.VerifyAsync("v1@example.com", v1)).Succeeded);
        Assert.True((await after.VerifyAsync("v2@example.com", v2)).Succeeded);
    }

    [Fact]
    public async Task A_removed_secret_turns_its_codes_into_counted_wrong_guesses_until_the_lock()
    {
        string code;
        await using (var before = _database.CreateApp(V2()))
            code = await before.RequestCodeAsync(Email);

        await using var after = _database.CreateApp(V2(SecretB, keyId: 2));
        for (var i = 1; i <= 4; i++)
            Assert.Equal(5 - i, (await after.VerifyAsync(Email, code)).RemainingAttempts);
        Assert.Equal(EmailOtpFailureReason.MaxAttemptsExceeded, (await after.VerifyAsync(Email, code)).FailureReason);
        Assert.Equal("4", await _database.ScalarAsync($"SELECT \"Status\" FROM {Table()}")); // Locked
    }

    [Fact]
    public async Task Switching_back_to_v1_keeps_v2_codes_working()
    {
        string code;
        await using (var before = _database.CreateApp(V2()))
            code = await before.RequestCodeAsync(Email);

        await using var after = _database.CreateApp(o => o.Secret = SecretA);
        Assert.True((await after.VerifyAsync(Email, code)).Succeeded);
    }

    [Fact]
    public async Task The_issuer_stores_v2_and_its_code_verifies()
    {
        await using var app = _database.CreateApp(V2());
        var issued = await app.IssueAsync(Email);
        await app.ConfirmAsync(issued.Ticket);

        Assert.Equal("50", await _database.ScalarAsync(LengthSql()));
        Assert.True((await app.VerifyAsync(Email, issued.RevealCode())).Succeeded);
    }

    public static TheoryData<string> Rows => new() { "v1", "v2", "v1 under a previous secret", "v2 under a previous secret" };

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Parallel_verifications_of_the_right_code_succeed_once_and_count_nothing(string row)
    {
        var (code, app) = await IssueAsync(row);
        await using (app)
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                try { return (await app.VerifyAsync(Email, code)).Succeeded ? "success" : "fail"; }
                catch (EmailOtpConcurrencyException) { return "conflict"; }
            })));

            Assert.Equal(1, results.Count(r => r == "success"));
            Assert.Equal("1", await _database.ScalarAsync($"SELECT \"Status\" FROM {Table()}")); // Verified
            Assert.Equal("0", await _database.ScalarAsync($"SELECT \"AttemptCount\" FROM {Table()}"));
        }
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Parallel_wrong_guesses_are_each_counted_once(string row)
    {
        var (code, app) = await IssueAsync(row);
        await using (app)
        {
            var wrong = code == "000000" ? "111111" : "000000";
            var counted = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
            {
                try { return (await app.VerifyAsync(Email, wrong)).FailureReason == EmailOtpFailureReason.CodeMismatch; }
                catch (EmailOtpConcurrencyException) { return false; }
            })));

            Assert.Equal(
                counted.Count(c => c).ToString(System.Globalization.CultureInfo.InvariantCulture),
                await _database.ScalarAsync($"SELECT \"AttemptCount\" FROM {Table()}"));
            Assert.True((await app.VerifyAsync(Email, code)).Succeeded);
        }
    }

    /// <summary>Issues a code of the given kind and returns it with an application that verifies it.</summary>
    private async Task<(string Code, EmailOtpApp App)> IssueAsync(string row)
    {
        Action<EmailOtpOptions> issue = row.StartsWith("v1", StringComparison.Ordinal) ? o => o.Secret = SecretA : V2();
        string code;
        await using (var issuer = _database.CreateApp(issue))
            code = await issuer.RequestCodeAsync(Email);
        var verify = row.EndsWith("previous secret", StringComparison.Ordinal) ? Rotated() : issue;
        return (code, _database.CreateApp(verify));
    }

    private string LengthSql()
    {
        using var context = _database.CreateContext();
        var length = context.Database.ProviderName switch
        {
            "Microsoft.EntityFrameworkCore.SqlServer" => "DATALENGTH",
            "Npgsql.EntityFrameworkCore.PostgreSQL" => "OCTET_LENGTH",
            _ => "LENGTH",
        };
        return $"SELECT {length}(\"CodeHash\") FROM {Table()}";
    }

    private string Table()
    {
        using var context = _database.CreateContext();
        return $"\"{context.Model.GetEntityTypes().Single().GetTableName()}\"";
    }
}

[Trait("Database", "SQLite")]
public sealed class SqliteHashFormatInvariantTests : HashFormatInvariantTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqliteDatabase.CreateAsync();
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerHashFormatInvariantTests : HashFormatInvariantTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqlServerDatabase.CreateAsync();
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerSnapshotHashFormatInvariantTests : HashFormatInvariantTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync()
        => await SqlServerDatabase.CreateAsync(new SqlServerSettings(ReadCommittedSnapshot: true));
}

[Trait("Database", "PostgreSQL")]
public sealed class PostgreSqlHashFormatInvariantTests : HashFormatInvariantTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await PostgreSqlDatabase.CreateAsync();
}
