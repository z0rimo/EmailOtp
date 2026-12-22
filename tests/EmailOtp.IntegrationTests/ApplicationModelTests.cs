using EmailOtp.IntegrationTests.Databases;
using EmailOtp.Tests;

namespace EmailOtp.IntegrationTests;

/// <summary>Concurrency tokens that the application adds to every table and the server generates.</summary>
public class ApplicationModelTests
{
    [Fact, Trait("Database", "SqlServer")]
    public async Task Rowversion_column_does_not_break_codes()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        await database.ScalarAsync("ALTER TABLE EmailOtpChallenges ADD Stamp rowversion");
        await ApplicationModelScenario.RunAsync(ApplicationModel.ConcurrencyToken, database.Configure);
    }

    [Fact, Trait("Database", "PostgreSQL")]
    public async Task Xmin_does_not_break_codes()
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        await ApplicationModelScenario.RunAsync(ApplicationModel.ConcurrencyToken, database.Configure);
    }
}
