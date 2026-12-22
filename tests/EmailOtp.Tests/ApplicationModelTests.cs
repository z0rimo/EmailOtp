using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EmailOtp.Tests;

public class ApplicationModelTests
{
    [Theory]
    [InlineData(ApplicationModel.ConcurrencyToken)]
    [InlineData(ApplicationModel.TenantGuard)]
    [InlineData(ApplicationModel.TenantInKey)]
    [InlineData(ApplicationModel.NoAttachedRows)]
    [InlineData(ApplicationModel.FinishedRowsHidden)]
    public async Task What_the_application_adds_to_the_model_does_not_break_codes(ApplicationModel model)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await ApplicationModelScenario.RunAsync(model, o => o.UseSqlite(connection), createSchema: true);
    }
}
