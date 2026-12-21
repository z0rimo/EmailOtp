using EmailOtp.IntegrationTests.Databases;

namespace EmailOtp.IntegrationTests;

/// <summary>Checks that the SQL Server settings really reach the database and the session.</summary>
[Trait("Database", "SqlServer")]
public class SqlServerSettingsTests
{
    [Theory]
    [InlineData(false, "0")]
    [InlineData(true, "1")]
    public async Task Snapshot_setting_is_applied(bool enabled, string expected)
    {
        await using var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(ReadCommittedSnapshot: enabled));
        Assert.Equal(expected, await database.ScalarAsync(
            "SELECT CAST(is_read_committed_snapshot_on AS int) FROM sys.databases WHERE database_id = DB_ID()"));
    }

    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS")]
    [InlineData("Korean_Wansung_CI_AS")]
    public async Task Collation_is_applied(string collation)
    {
        await using var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(Collation: collation));
        Assert.Equal(collation, await database.ScalarAsync(
            "SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128))"));
    }

    [Theory]
    [InlineData("us_english")]
    [InlineData("한국어")]
    public async Task Session_language_is_applied(string language)
    {
        await using var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(Language: language));
        Assert.Equal(language, await database.ScalarAsync("SELECT @@LANGUAGE"));
        // The pool resets the session before reuse; the setting has to survive that.
        Assert.Equal(language, await database.ScalarAsync("SELECT @@LANGUAGE"));
    }
}
