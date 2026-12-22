using EmailOtp.IntegrationTests.Databases;
using EmailOtp.Tests;
using Microsoft.EntityFrameworkCore;

namespace EmailOtp.IntegrationTests;

/// <summary>The combinations most likely to go wrong, on a server and with real concurrency.</summary>
[Trait("Database", "SqlServer")]
public class SqlServerConflictHandlingTests
{
    [Theory]
    [InlineData(ConflictHandling.None, VersionHook.ReplaceAfterSave)]
    [InlineData(ConflictHandling.ReloadAndSaveAgain, VersionHook.None)]
    [InlineData(ConflictHandling.ReloadAndSaveAgain, VersionHook.ReplaceBeforeSave)]
    [InlineData(ConflictHandling.OverwriteAndSaveAgain, VersionHook.None)]
    [InlineData(ConflictHandling.SwallowAndReportZero, VersionHook.Increment)]
    [InlineData(ConflictHandling.ReloadIfChanged, VersionHook.None)]
    public async Task Codes_work_once_and_the_cap_holds(ConflictHandling handling, VersionHook versions)
    {
        await using var database = await CreateDatabaseAsync();
        await using var scenarios = new ConflictScenarios(database.Configure, handling, versions);

        await scenarios.CodesWorkWithoutConflicts();
        await scenarios.CodeWorksOnceWhenTwoRequestsLoadedIt();
        await scenarios.CapHoldsWhenTwoRequestsLoadedTheSameCount();
        await scenarios.CodeRevokedDuringActivationIsNotIssued();
        await scenarios.CodeRevokedDuringReplacementIsNotIssued();
    }

    [Theory]
    [InlineData(ConflictHandling.ReloadAndSaveAgain, VersionHook.None, false)]
    [InlineData(ConflictHandling.ReloadAndSaveAgain, VersionHook.None, true)]
    [InlineData(ConflictHandling.SwallowAndReportZero, VersionHook.Increment, false)]
    [InlineData(ConflictHandling.SwallowAndReportZero, VersionHook.Increment, true)]
    public async Task Parallel_requests_cannot_reuse_a_code_or_exceed_the_cap(
        ConflictHandling handling, VersionHook versions, bool snapshot)
    {
        await using var database = await CreateDatabaseAsync(snapshot);
        await using var scenarios = new ConflictScenarios(database.Configure, handling, versions);

        for (var round = 0; round < 5; round++)
            Assert.Equal((1, 5), await scenarios.RaceAsync(requests: 12));
    }

    [Fact]
    public async Task Rows_of_the_application_are_told_apart()
    {
        await using (var database = await CreateDatabaseAsync())
        await using (var scenarios = new ConflictScenarios(database.Configure, ConflictHandling.ReloadAndSaveAgain, VersionHook.None))
            await scenarios.ApplicationRowSavedAfterOurConflictIsNotOurSuccess();
        await using (var database = await CreateDatabaseAsync())
        await using (var scenarios = new ConflictScenarios(database.Configure, ConflictHandling.ReloadAndSaveAgain, VersionHook.None))
            await scenarios.ConflictOnAnApplicationRowIsNotOurs();
    }

    [Theory]
    [InlineData(ConflictHandling.ReloadAllAndSaveAgain, VersionHook.None, ApplicationRowFailure.Conflict)]
    [InlineData(ConflictHandling.ReloadAllAndSaveAgain, VersionHook.None, ApplicationRowFailure.DuplicateKey)]
    [InlineData(ConflictHandling.SwallowAndReportZero, VersionHook.Increment, ApplicationRowFailure.Conflict)]
    [InlineData(ConflictHandling.SwallowAndReportZero, VersionHook.Increment, ApplicationRowFailure.DuplicateKey)]
    [InlineData(ConflictHandling.SwallowAndReportZero, VersionHook.IncrementInPlace, ApplicationRowFailure.Conflict)]
    public async Task Failing_application_row_does_not_hide_that_ours_changed(
        ConflictHandling handling, VersionHook versions, ApplicationRowFailure failure)
    {
        await using var database = await CreateDatabaseAsync();
        await using var scenarios = new ConflictScenarios(database.Configure, handling, versions);

        await scenarios.CodeWorksOnceWhenAnApplicationRowFailsFirst(failure);
        await scenarios.CapHoldsWhenAnApplicationRowFailsFirst(failure);
    }

    [Theory]
    [InlineData(SecondSave.FailsInOverride, VersionHook.ReplaceBeforeSave)]
    [InlineData(SecondSave.FailsInOverride, VersionHook.Increment)]
    [InlineData(SecondSave.FailsInOverride, VersionHook.Database)]
    [InlineData(SecondSave.SucceedsInInterceptor, VersionHook.ReplaceBeforeSave)]
    [InlineData(SecondSave.SucceedsInInterceptor, VersionHook.Database)]
    public async Task Second_save_of_the_application_does_not_hide_that_ours_was_written(SecondSave second, VersionHook versions)
    {
        await using var database = await CreateDatabaseAsync();
        if (versions == VersionHook.Database)
        {
            await database.ScalarAsync("ALTER TABLE EmailOtpChallenges DROP COLUMN RowVersion");
            await database.ScalarAsync("ALTER TABLE EmailOtpChallenges ADD RowVersion rowversion");
        }
        await using var scenarios = new ConflictScenarios(database.Configure, ConflictHandling.ReloadAndSaveAgain, versions, second);

        await scenarios.PrepareAuditRowsAsync();
        await scenarios.CodesWorkWithoutConflicts();
        if (second != SecondSave.FailsInOverride)
            await scenarios.ConflictOnAnApplicationRowIsNotOurs();
    }

    private static async Task<SqlServerDatabase> CreateDatabaseAsync(bool snapshot = false)
    {
        var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(ReadCommittedSnapshot: snapshot));
        await database.ScalarAsync("CREATE TABLE ApplicationRow (Id int PRIMARY KEY, Version int NOT NULL)");
        return database;
    }
}
