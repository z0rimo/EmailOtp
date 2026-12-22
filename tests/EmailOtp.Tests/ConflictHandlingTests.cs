using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EmailOtp.Tests;

/// <summary>
/// One-time use and the attempt cap on contexts that resolve concurrency conflicts or version rows themselves:
/// every kind of override with every kind of version hook. Overrides that overwrite conflicting rows only hold in
/// the orders tested here; see the known limit below.
/// </summary>
public sealed class ConflictHandlingTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public ConflictHandlingTests()
    {
        _connection.Open();
        using var context = new ConflictScenarios.ApplicationDbContext(
            new DbContextOptionsBuilder<ConflictScenarios.ApplicationDbContext>().UseSqlite(_connection).Options,
            new(ConflictHandling.None));
        context.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    private static readonly ConflictHandling[] Handlings = Enum.GetValues<ConflictHandling>()
        .Where(h => h != ConflictHandling.ReloadIfChangedInInterceptor).ToArray(); // a known limit, see below
    private static readonly VersionHook[] Versions = Enum.GetValues<VersionHook>()
        .Where(v => v is not (VersionHook.Database // SQLite has no such column
            or VersionHook.KeepOld)).ToArray();    // nothing can be saved, see below

    public static TheoryData<ConflictHandling, VersionHook> All()
    {
        var data = new TheoryData<ConflictHandling, VersionHook>();
        foreach (var handling in Handlings)
            foreach (var versions in Versions)
                data.Add(handling, versions);
        return data;
    }

    private ConflictScenarios Create(ConflictHandling handling, VersionHook versions, SecondSave second = SecondSave.None)
        => new(o => o.UseSqlite(_connection), handling, versions, second);

    [Theory, MemberData(nameof(All))]
    public async Task Codes_work_without_conflicts(ConflictHandling handling, VersionHook versions)
    {
        await using var scenarios = Create(handling, versions);
        await scenarios.CodesWorkWithoutConflicts();
    }

    [Theory, MemberData(nameof(All))]
    public async Task Code_works_once_when_two_requests_loaded_it(ConflictHandling handling, VersionHook versions)
    {
        await using var scenarios = Create(handling, versions);
        await scenarios.CodeWorksOnceWhenTwoRequestsLoadedIt();
    }

    [Theory, MemberData(nameof(All))]
    public async Task Cap_holds_when_two_requests_loaded_the_same_count(ConflictHandling handling, VersionHook versions)
    {
        await using var scenarios = Create(handling, versions);
        await scenarios.CapHoldsWhenTwoRequestsLoadedTheSameCount();
    }

    public static TheoryData<ConflictHandling, VersionHook> AllThatDoNotOverwrite()
    {
        var data = new TheoryData<ConflictHandling, VersionHook>();
        foreach (var handling in Handlings.Where(h => h != ConflictHandling.OverwriteAndSaveAgain))
            foreach (var versions in Versions)
                data.Add(handling, versions);
        return data;
    }

    [Theory, MemberData(nameof(AllThatDoNotOverwrite))]
    public async Task Late_wrong_code_does_not_revive_a_used_code(ConflictHandling handling, VersionHook versions)
    {
        await using var scenarios = Create(handling, versions);
        Assert.False(await scenarios.LateWrongCodeRevivesAUsedCode());
    }

    /// <summary>
    /// NOT a guarantee: records a known limit. An override that overwrites conflicting rows writes them before the
    /// store learns of the conflict, so one-time use is lost. When this fails, the limit is gone: move the
    /// combination to <see cref="Late_wrong_code_does_not_revive_a_used_code"/> and update the store's remarks.
    /// </summary>
    [Theory]
    [Trait("KnownLimit", "OverwritingOverride")]
    [InlineData(VersionHook.None)]
    [InlineData(VersionHook.ReplaceBeforeSave)]
    [InlineData(VersionHook.ReplaceAfterSave)]
    [InlineData(VersionHook.Increment)]
    public async Task KNOWN_LIMIT_overwriting_a_conflict_revives_a_used_code(VersionHook versions)
    {
        await using var scenarios = Create(ConflictHandling.OverwriteAndSaveAgain, versions);
        Assert.True(await scenarios.LateWrongCodeRevivesAUsedCode());
    }

    /// <summary>
    /// NOT a guarantee: records a known limit. An interceptor that reloads our row once the save has started does it
    /// after the last moment at which the store can tell. When this fails, the limit is gone: move the combination
    /// to the tests above and update the store's remarks.
    /// </summary>
    [Fact]
    [Trait("KnownLimit", "ReloadingInterceptor")]
    public async Task KNOWN_LIMIT_reloading_in_a_saving_interceptor_lets_a_code_work_twice()
    {
        await using var scenarios = Create(ConflictHandling.ReloadIfChangedInInterceptor, VersionHook.None);
        Assert.True(await scenarios.CodeWorksTwiceAsync());
    }

    public static TheoryData<SecondSave, VersionHook> SecondSaves()
    {
        var data = new TheoryData<SecondSave, VersionHook>();
        foreach (var second in new[] { SecondSave.FailsInOverride, SecondSave.SucceedsInInterceptor, SecondSave.FailsInInterceptor })
            foreach (var versions in Versions)
                if ((second, versions) != (SecondSave.SucceedsInInterceptor, VersionHook.ReplaceAfterSave)) // see below
                    data.Add(second, versions);
        return data;
    }

    // Left out: the hook's new version is written by the nested save and replaced once more afterwards, so nobody
    // knows the stored one. The store then reports a conflict, which is the strict side.
    [Theory, MemberData(nameof(SecondSaves))]
    public async Task Second_save_of_the_application_does_not_hide_that_ours_was_written(SecondSave second, VersionHook versions)
    {
        await using var scenarios = Create(ConflictHandling.ReloadAndSaveAgain, versions, second);
        await scenarios.PrepareAuditRowsAsync();
        await scenarios.CodesWorkWithoutConflicts();
        if (second != SecondSave.FailsInOverride) // that override does not resolve conflicts
            await scenarios.ConflictOnAnApplicationRowIsNotOurs();
    }

    [Theory]
    [InlineData(VersionHook.None)]
    [InlineData(VersionHook.ReplaceBeforeSave)]
    [InlineData(VersionHook.ReplaceAfterSave)]
    [InlineData(VersionHook.Increment)]
    public async Task Save_that_the_application_rolled_back_is_not_reported(VersionHook versions)
    {
        await using var scenarios = Create(ConflictHandling.None, versions, SecondSave.FailsAndRollsBack);
        await scenarios.PrepareAuditRowsAsync();
        await scenarios.RolledBackVerificationIsNotReportedAsSuccess();
    }

    /// <summary>
    /// NOT a guarantee: records a known limit. The application rolls our save back, and before the store looks another
    /// request writes the same version, which an incrementing hook makes possible.
    /// </summary>
    [Fact]
    [Trait("KnownLimit", "RolledBackSave")]
    public async Task KNOWN_LIMIT_rolled_back_save_with_a_predictable_version_lets_a_code_work_twice()
    {
        await using var other = Create(ConflictHandling.None, VersionHook.Increment);
        await using var scenarios = Create(ConflictHandling.None, VersionHook.Increment, SecondSave.FailsAndRollsBack);
        await scenarios.PrepareAuditRowsAsync();
        var code = await other.RequestAsync();
        EmailOtpVerifyResult? winner = null;

        var rolledBack = await scenarios.VerifyAsync(code, afterRollback: async () => winner ??= await other.VerifyAsync(code));

        Assert.True(winner!.Succeeded);
        Assert.True(rolledBack.Succeeded);
    }

    [Theory]
    [InlineData(VersionHook.None, true)]
    [InlineData(VersionHook.ReplaceBeforeSave, false)] // written, but nothing says with which version
    [InlineData(VersionHook.Increment, false)]
    public async Task Save_that_EF_reports_as_failed_after_writing_it_errs_on_the_strict_side(VersionHook versions, bool recognized)
    {
        await using var other = Create(ConflictHandling.None, VersionHook.None);
        await using var scenarios = Create(ConflictHandling.None, versions, SecondSave.FailsOutOfInterceptor);
        await scenarios.PrepareAuditRowsAsync();

        var code = await other.RequestAsync();
        Assert.Equal(recognized, (await scenarios.VerifyAsync(code)).Succeeded);
        Assert.False((await other.VerifyAsync(code)).Succeeded); // used either way

        code = await other.RequestAsync();
        var evaluated = 0;
        for (var i = 0; i < 6; i++)
            if ((await scenarios.VerifyAsync("wrong")).FailureReason != EmailOtpFailureReason.NotFound)
                evaluated++;
        Assert.InRange(evaluated, 0, 5);
        Assert.False((await other.VerifyAsync(code)).Succeeded);
    }

    [Fact]
    public async Task Version_that_never_changes_is_not_accepted()
    {
        await using var other = Create(ConflictHandling.None, VersionHook.None);
        await using var scenarios = Create(ConflictHandling.None, VersionHook.KeepOld);
        var code = await other.RequestAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => scenarios.VerifyAsync(code));
        await Assert.ThrowsAsync<InvalidOperationException>(() => scenarios.RequestAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Store_does_not_stay_subscribed_to_the_context(bool conflict)
    {
        await using var scenarios = Create(ConflictHandling.None, VersionHook.None);
        await scenarios.InspectAfterVerifyAsync(conflict, context =>
        {
            foreach (var name in new[] { nameof(DbContext.SavingChanges), nameof(DbContext.SavedChanges), nameof(DbContext.SaveChangesFailed) })
            {
                // An event has no public way to list its handlers.
                var handlers = typeof(DbContext).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(handlers);
                Assert.Null(handlers.GetValue(context));
            }
        });
    }

    [Fact]
    public async Task Application_row_saved_after_our_conflict_is_not_our_success()
    {
        await using var scenarios = Create(ConflictHandling.ReloadAndSaveAgain, VersionHook.None);
        await scenarios.ApplicationRowSavedAfterOurConflictIsNotOurSuccess();
    }

    [Theory]
    [InlineData(VersionHook.None)]
    [InlineData(VersionHook.ReplaceBeforeSave)]
    [InlineData(VersionHook.ReplaceAfterSave)]
    [InlineData(VersionHook.Increment)]
    public async Task Conflict_on_an_application_row_is_not_ours(VersionHook versions)
    {
        await using var scenarios = Create(ConflictHandling.ReloadAndSaveAgain, versions);
        await scenarios.ConflictOnAnApplicationRowIsNotOurs();
    }

    public static TheoryData<ConflictHandling, VersionHook, ApplicationRowFailure> FailuresThatAreHandled()
    {
        var data = new TheoryData<ConflictHandling, VersionHook, ApplicationRowFailure>();
        foreach (var handling in new[] { ConflictHandling.ReloadAllAndSaveAgain, ConflictHandling.SwallowAndReportZero })
            foreach (var versions in Versions)
                foreach (var failure in Enum.GetValues<ApplicationRowFailure>())
                    data.Add(handling, versions, failure);
        return data;
    }

    [Theory, MemberData(nameof(FailuresThatAreHandled))]
    public async Task Code_works_once_when_an_application_row_fails_first(
        ConflictHandling handling, VersionHook versions, ApplicationRowFailure failure)
    {
        await using var scenarios = Create(handling, versions);
        await scenarios.CodeWorksOnceWhenAnApplicationRowFailsFirst(failure);
    }

    [Theory, MemberData(nameof(FailuresThatAreHandled))]
    public async Task Cap_holds_when_an_application_row_fails_first(
        ConflictHandling handling, VersionHook versions, ApplicationRowFailure failure)
    {
        await using var scenarios = Create(handling, versions);
        await scenarios.CapHoldsWhenAnApplicationRowFailsFirst(failure);
    }
}
