using System.Collections.Concurrent;
using EmailOtp.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
#if PUBLISHED_PACKAGE
using ActivationRefused = EmailOtp.EmailOtpConcurrencyException; // 0.2.2 and earlier throw the base type
#else
using ActivationRefused = EmailOtp.EmailOtpActivationException;
#endif

namespace EmailOtp.Tests;

/// <summary>What the application's SaveChanges override does with a concurrency conflict.</summary>
public enum ConflictHandling
{
    None,
    ReloadAndSaveAgain,    // "database wins"
    ReloadAllAndSaveAgain, // the same for every tracked row, whatever the failure
    OverwriteAndSaveAgain, // "client wins"
    SwallowAndReportZero,
    ReloadIfChanged,              // looks for a newer row itself before saving, so EF sees no conflict
    ReloadIfChangedInInterceptor, // the same, but only after the save has started
}

/// <summary>What the application saves on its own account after every save, e.g. an audit row.</summary>
public enum SecondSave
{
    None,
    FailsInOverride,       // the override swallows the failure
    FailsAndRollsBack,     // as above, but both saves share a transaction; the override still reports the first one
    SucceedsInInterceptor, // nested: runs before EF reports the outer save
    FailsInInterceptor,    // the interceptor swallows the failure
    FailsOutOfInterceptor, // the interceptor lets it out and the override swallows it: EF reports our save as failed
}

/// <summary>How a row of the application, saved together with ours, fails.</summary>
public enum ApplicationRowFailure { Conflict, DuplicateKey }

/// <summary>What the application's interceptor does with RowVersion.</summary>
public enum VersionHook
{
    None,
    ReplaceBeforeSave,
    ReplaceAfterSave,
    Increment,
    IncrementInPlace, // the same, but overwrites the array that the store created
    KeepOld,  // sets it back to the old value, so that a second request finds the version it loaded
    Database, // no interceptor: the model maps it with IsRowVersion()
}

/// <summary>
/// The library, through its public API, on an application context that resolves conflicts and versions rows itself.
/// The scenarios fix the order of two competing requests, so they do not depend on timing.
/// </summary>
public sealed class ConflictScenarios : IAsyncDisposable
{
    private const string Email = "user@example.com";
    private readonly ServiceProvider _services;
    private readonly Sender _sender = new();

    public ConflictScenarios(
        Action<DbContextOptionsBuilder> database, ConflictHandling handling, VersionHook versions, SecondSave second = SecondSave.None)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(o =>
        {
            database(o);
            o.AddInterceptors(new VersionInterceptor(versions), new ApplicationInterceptor(handling, second));
            o.ReplaceService<IModelCacheKeyFactory, ModelCacheKeyFactory>();
        });
        services.AddSingleton<IEmailOtpSender>(_sender);
        services.AddSingleton(new Handling(handling, second, versions == VersionHook.Database));
        services.AddEmailOtp(o => o.Secret = "test-pepper-at-least-16-bytes-long!!").UseEntityFramework<ApplicationDbContext>();
        _services = services.BuildServiceProvider(validateScopes: true);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    public async Task CodesWorkWithoutConflicts()
    {
        var first = await RequestAsync();
        var second = await RequestAsync();
        Assert.Equal(2, _sender.Codes.Count);
        if (first != second)
            Assert.Equal(4, (await VerifyAsync(first)).RemainingAttempts);
        Assert.True((await VerifyAsync(second)).Succeeded);
        Assert.False((await VerifyAsync(second)).Succeeded);

        var code = await RequestAsync();
        for (var remaining = 4; remaining >= 0; remaining--)
            Assert.Equal(remaining, (await VerifyAsync("wrong")).RemainingAttempts);
        Assert.False((await VerifyAsync(code)).Succeeded);
    }

    public async Task CodeWorksOnceWhenTwoRequestsLoadedIt()
    {
        var code = await RequestAsync();
        EmailOtpVerifyResult? winner = null;

        var loser = await VerifyAsync(code, beforeFirstUpdate: async () => winner = await VerifyAsync(code));

        Assert.True(winner!.Succeeded);
        Assert.Equal(EmailOtpFailureReason.NotFound, loser.FailureReason);
        Assert.False((await VerifyAsync(code)).Succeeded);
    }

    public async Task CapHoldsWhenTwoRequestsLoadedTheSameCount()
    {
        var code = await RequestAsync();
        var evaluated = 0;
        void Count(EmailOtpVerifyResult result)
        {
            if (result.FailureReason is EmailOtpFailureReason.CodeMismatch or EmailOtpFailureReason.MaxAttemptsExceeded)
                evaluated++;
        }

        for (var i = 0; i < 6; i++)
            Count(await VerifyAsync("wrong", beforeFirstUpdate: async () => Count(await VerifyAsync("wrong"))));

        Assert.Equal(5, evaluated);
        Assert.False((await VerifyAsync(code)).Succeeded);
    }

    /// <summary>A wrong code that was loaded before the correct one was used, and saved after it.</summary>
    public async Task<bool> LateWrongCodeRevivesAUsedCode()
    {
        var code = await RequestAsync();

        await VerifyAsync("wrong", beforeFirstUpdate: async () => Assert.True((await VerifyAsync(code)).Succeeded));

        return (await VerifyAsync(code)).Succeeded;
    }

    /// <summary>Needs a server: SQLite lets nobody else write while an activation is running.</summary>
    public async Task CodeRevokedDuringActivationIsNotIssued()
    {
        var sent = _sender.Codes.Count;

        await Assert.ThrowsAsync<ActivationRefused>(() => RequestAsync(beforeFirstUpdate: () =>
            UseAsync(context => context.Database.ExecuteSqlRawAsync(
                "UPDATE EmailOtpChallenges SET Status = 7, RowVersion = CAST('revoked' AS varbinary(16)) WHERE Status = 6"))));

        Assert.Equal(sent + 1, _sender.Codes.Count);
        Assert.False((await VerifyAsync(_sender.Codes.Last())).Succeeded);
    }

    /// <summary>As above, but revoked just before the previous code is retired, which then has to keep working.</summary>
    public async Task CodeRevokedDuringReplacementIsNotIssued()
    {
        var previous = await RequestAsync();

        await Assert.ThrowsAsync<ActivationRefused>(() => RequestAsync(beforeFirstUpdate: () =>
            UseAsync(context => context.Database.ExecuteSqlRawAsync(
                "UPDATE EmailOtpChallenges SET Status = 7, RowVersion = CAST('revoked' AS varbinary(16)) WHERE Status = 6"))));

        Assert.True((await VerifyAsync(previous)).Succeeded);
    }

    /// <summary>The second save writes the application's row only, so it reports more than zero rows.</summary>
    public async Task ApplicationRowSavedAfterOurConflictIsNotOurSuccess()
    {
        var code = await RequestAsync();

        var loser = await VerifyAsync(code,
            beforeFirstUpdate: async () => Assert.True((await VerifyAsync(code)).Succeeded),
            arrange: context => { context.Add(new ApplicationRow { Id = 1 }); return Task.CompletedTask; });

        Assert.Equal(EmailOtpFailureReason.NotFound, loser.FailureReason);
        await UseAsync(async context => Assert.Equal(1, await context.Set<ApplicationRow>().CountAsync()));
    }

    public async Task ConflictOnAnApplicationRowIsNotOurs()
    {
        await UseAsync(context => { context.Add(new ApplicationRow { Id = 1 }); return context.SaveChangesAsync(); });
        var code = await RequestAsync();

        var result = await VerifyAsync(code, arrange: async context =>
        {
            var row = await context.Set<ApplicationRow>().SingleAsync(r => r.Id == 1);
            await UseAsync(other => other.Set<ApplicationRow>().ExecuteUpdateAsync(s => s.SetProperty(r => r.Version, 5)));
            row.Version = 1;
        });

        Assert.True(result.Succeeded);
        Assert.False((await VerifyAsync(code)).Succeeded);

        await RequestAsync();
        for (var remaining = 4; remaining >= 0; remaining--)
        {
            var wrong = await VerifyAsync("wrong", arrange: async context =>
            {
                var row = await context.Set<ApplicationRow>().SingleAsync(r => r.Id == 1);
                await UseAsync(other => other.Set<ApplicationRow>().ExecuteUpdateAsync(s => s.SetProperty(r => r.Version, r => r.Version + 10)));
                row.Version = 1;
            });
            Assert.Equal(remaining, wrong.RemainingAttempts); // counted, and counted once
        }
    }

    /// <summary>
    /// A row of the application fails first, so EF never gets to ours and does not report that another request
    /// changed it in the meantime.
    /// </summary>
    public async Task CodeWorksOnceWhenAnApplicationRowFailsFirst(ApplicationRowFailure failure)
    {
        var code = await RequestAsync();
        EmailOtpVerifyResult? winner = null;

        var loser = await VerifyWithFailingRowAsync(code, failure, id: 1, async () => winner = await VerifyAsync(code));

        Assert.True(winner!.Succeeded);
        Assert.False(loser);
        Assert.False((await VerifyAsync(code)).Succeeded);
    }

    /// <inheritdoc cref="CodeWorksOnceWhenAnApplicationRowFailsFirst"/>
    public async Task CapHoldsWhenAnApplicationRowFailsFirst(ApplicationRowFailure failure)
    {
        var code = await RequestAsync();
        var evaluated = 0;

        for (var i = 1; i <= 6; i++)
        {
            var answered = await VerifyWithFailingRowAsync("wrong", failure, id: 10 + i, async () =>
            {
                if ((await VerifyAsync("wrong")).FailureReason != EmailOtpFailureReason.NotFound)
                    evaluated++;
            });
            if (answered)
                evaluated++;
        }

        Assert.Equal(5, evaluated);
        Assert.False((await VerifyAsync(code)).Succeeded);
    }

    /// <summary>
    /// Whether the code was evaluated. An override that swallows the failure keeps the failing row in the context,
    /// so that nothing can be saved; the store then throws.
    /// </summary>
    private async Task<bool> VerifyWithFailingRowAsync(string code, ApplicationRowFailure failure, int id, Func<Task> competitor)
    {
        if (failure == ApplicationRowFailure.Conflict)
            await UseAsync(context => { context.Add(new ApplicationRow { Id = id }); return context.SaveChangesAsync(); });
        try
        {
            var result = await VerifyAsync(code,
                beforeFirstUpdate: async () =>
                {
                    await UseAsync(other => failure == ApplicationRowFailure.Conflict
                        ? other.Set<ApplicationRow>().Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Version, 5))
                        : other.Database.ExecuteSqlAsync($"INSERT INTO ApplicationRow (Id, Version) VALUES ({id}, 5)"));
                    await competitor();
                },
                arrange: async context =>
                {
                    if (failure == ApplicationRowFailure.Conflict)
                        (await context.Set<ApplicationRow>().SingleAsync(r => r.Id == id)).Version = 1;
                    else
                        context.Add(new ApplicationRow { Id = id });
                });
            return result.FailureReason != EmailOtpFailureReason.NotFound;
        }
        catch (Exception ex) when (ex is InvalidOperationException or EmailOtpConcurrencyException)
        {
            return false;
        }
    }

    /// <summary>Takes the id that a failing audit row uses.</summary>
    public Task PrepareAuditRowsAsync()
        => UseAsync(context => context.Database.ExecuteSqlRawAsync("INSERT INTO ApplicationRow (Id, Version) VALUES (-1, 0)"));

    public async Task RolledBackVerificationIsNotReportedAsSuccess()
    {
        var code = await RequestAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => VerifyAsync(code));
    }

    /// <summary>Whether a code worked for both of two requests that had loaded it.</summary>
    public async Task<bool> CodeWorksTwiceAsync()
    {
        var code = await RequestAsync();
        EmailOtpVerifyResult? winner = null;
        var other = await VerifyAsync(code, beforeFirstUpdate: async () => winner = await VerifyAsync(code));
        return winner!.Succeeded && other.Succeeded;
    }

    /// <summary>Many requests at once. Returns the successes and the wrong codes that were evaluated.</summary>
    public async Task<(int Successes, int WrongCodes)> RaceAsync(int requests)
    {
        var code = await RequestAsync();
        var correct = await Task.WhenAll(Enumerable.Range(0, requests).Select(_ => Task.Run(() => VerifyAsync(code))));
        await RequestAsync();
        var wrong = await Task.WhenAll(Enumerable.Range(0, requests).Select(_ => Task.Run(() => VerifyAsync("wrong"))));
        return (correct.Count(r => r.Succeeded), wrong.Count(r => r.FailureReason != EmailOtpFailureReason.NotFound));
    }

    /// <summary>Verifies a code and looks at the context before it is disposed.</summary>
    public async Task InspectAfterVerifyAsync(bool conflict, Action<DbContext> inspect)
    {
        var code = await RequestAsync();
        await using var scope = _services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (conflict)
            context.BeforeFirstUpdate = () => VerifyAsync("wrong");
        Assert.True((await scope.ServiceProvider.GetRequiredService<IEmailOtpService>().VerifyAsync(Email, code)).Succeeded);
        inspect(context);
    }

    public async Task<string> RequestAsync(Func<Task>? beforeFirstUpdate = null)
    {
        await using var scope = _services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().BeforeFirstUpdate = beforeFirstUpdate;
        await scope.ServiceProvider.GetRequiredService<IEmailOtpService>().RequestAsync(Email);
        return _sender.Codes.Last();
    }

    public async Task<EmailOtpVerifyResult> VerifyAsync(
        string code, Func<Task>? beforeFirstUpdate = null, Func<DbContext, Task>? arrange = null, Func<Task>? afterRollback = null)
    {
        await using var scope = _services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        if (arrange is not null)
            await arrange(context);
        context.BeforeFirstUpdate = beforeFirstUpdate;
        context.AfterRollback = afterRollback;
        return await scope.ServiceProvider.GetRequiredService<IEmailOtpService>().VerifyAsync(Email, code);
    }

    private async Task UseAsync(Func<DbContext, Task> action)
    {
        await using var scope = _services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    public sealed record Handling(
        ConflictHandling Value, SecondSave Second = SecondSave.None, bool DatabaseVersions = false);

    /// <summary>EF caches one model per context type; here it also depends on who creates the versions.</summary>
    private sealed class ModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime)
            => (context.GetType(), ((ApplicationDbContext)context).DatabaseVersions, designTime);
    }

    public sealed class ApplicationRow
    {
        public int Id { get; set; }
        public int Version { get; set; }
    }

    public sealed class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options, Handling handling) : DbContext(options)
    {
        private const int TakenId = -1;
        private bool _savingAuditRow;

        public bool DatabaseVersions => handling.DatabaseVersions;

        /// <summary>Runs once, after a row was loaded and changed and before the change is written.</summary>
        public Func<Task>? BeforeFirstUpdate { get; set; }

        public Func<Task>? AfterRollback { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddEmailOtp();
            if (DatabaseVersions)
                modelBuilder.Entity(modelBuilder.Model.GetEntityTypes().Single().ClrType).Property("RowVersion").IsRowVersion();
            modelBuilder.Entity<ApplicationRow>(row =>
            {
                row.Property(r => r.Id).ValueGeneratedNever();
                row.Property(r => r.Version).IsConcurrencyToken();
            });
        }

        public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            if (BeforeFirstUpdate is { } action && ChangeTracker.Entries().Any(e => e.State == EntityState.Modified))
            {
                BeforeFirstUpdate = null;
                await action();
            }
            if (handling.Value == ConflictHandling.ReloadIfChanged)
                await ReloadChangedRowsAsync(this, cancellationToken);

            if (handling.Second == SecondSave.FailsInOverride)
            {
                var written = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
                await SaveAuditRowAsync(this, fails: true, () => base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken));
                return written;
            }
            if (handling.Second == SecondSave.FailsAndRollsBack && Database.CurrentTransaction is null
                && ChangeTracker.Entries().Any(e => e.State == EntityState.Modified))
            {
                await using var transaction = await Database.BeginTransactionAsync(cancellationToken);
                var written = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
                if (await SaveAuditRowAsync(this, fails: true, () => base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken)))
                    await transaction.CommitAsync(cancellationToken);
                else
                    await transaction.RollbackAsync(cancellationToken);
                if (AfterRollback is not null)
                    await AfterRollback();
                return written;
            }

            while (true)
            {
                try
                {
                    return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
                }
                catch (DbUpdateException) when (handling.Value == ConflictHandling.SwallowAndReportZero
                                                || handling.Second == SecondSave.FailsOutOfInterceptor && !_savingAuditRow)
                {
                    return 0;
                }
                catch (DbUpdateConcurrencyException ex) when (handling.Value == ConflictHandling.ReloadAndSaveAgain)
                {
                    foreach (var entry in ex.Entries)
                        await entry.ReloadAsync(cancellationToken);
                }
                catch (DbUpdateException) when (handling.Value == ConflictHandling.ReloadAllAndSaveAgain)
                {
                    foreach (var entry in ChangeTracker.Entries().ToList())
                        await entry.ReloadAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException ex) when (handling.Value == ConflictHandling.OverwriteAndSaveAgain)
                {
                    foreach (var entry in ex.Entries)
                        entry.OriginalValues.SetValues((await entry.GetDatabaseValuesAsync(cancellationToken))!);
                }
            }
        }

        public static async Task ReloadChangedRowsAsync(DbContext context, CancellationToken cancellationToken)
        {
            foreach (var entry in context.ChangeTracker.Entries().ToList())
            {
                if (entry.State != EntityState.Modified || entry.Metadata.FindProperty("RowVersion") is null)
                    continue;
                var stored = await entry.GetDatabaseValuesAsync(cancellationToken);
                if (!((byte[])stored!["RowVersion"]!).AsSpan().SequenceEqual((byte[])entry.OriginalValues["RowVersion"]!))
                    await entry.ReloadAsync(cancellationToken);
            }
        }

        /// <summary>False if the row could not be saved. It is best effort: the failure is swallowed.</summary>
        public static async Task<bool> SaveAuditRowAsync(ApplicationDbContext context, bool fails, Func<Task> save)
        {
            var row = new ApplicationRow { Id = fails ? TakenId : Random.Shared.Next(1000, int.MaxValue) };
            context.Add(row);
            context._savingAuditRow = true;
            try
            {
                await save();
                return true;
            }
            catch (DbUpdateException)
            {
                context.Entry(row).State = EntityState.Detached;
                return false;
            }
            finally
            {
                context._savingAuditRow = false;
            }
        }
    }

    private sealed class ApplicationInterceptor(ConflictHandling handling, SecondSave second) : SaveChangesInterceptor
    {
        private bool _nested;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (handling == ConflictHandling.ReloadIfChangedInInterceptor)
                await ApplicationDbContext.ReloadChangedRowsAsync(eventData.Context!, cancellationToken);
            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (_nested || second is not (SecondSave.SucceedsInInterceptor
                    or SecondSave.FailsInInterceptor or SecondSave.FailsOutOfInterceptor))
                return result;
            _nested = true;
            try
            {
                var saved = await ApplicationDbContext.SaveAuditRowAsync(
                    (ApplicationDbContext)eventData.Context!, second != SecondSave.SucceedsInInterceptor,
                    () => eventData.Context!.SaveChangesAsync(cancellationToken));
                if (!saved && second == SecondSave.FailsOutOfInterceptor)
                    throw new DbUpdateException("The audit row was not saved.");
            }
            finally
            {
                _nested = false;
            }
            return result;
        }
    }

    private sealed class VersionInterceptor(VersionHook hook) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var entry in eventData.Context!.ChangeTracker.Entries())
            {
                if (entry.State is not (EntityState.Added or EntityState.Modified) || entry.Metadata.FindProperty("RowVersion") is null)
                    continue;
                var version = entry.Property("RowVersion");
                if (hook == VersionHook.ReplaceBeforeSave)
                    version.CurrentValue = Guid.NewGuid().ToByteArray();
                if (hook == VersionHook.KeepOld && entry.State == EntityState.Modified)
                    version.CurrentValue = version.OriginalValue;
                if (hook == VersionHook.IncrementInPlace)
                {
                    var next = entry.State == EntityState.Added ? 1L : BitConverter.ToInt64((byte[])version.OriginalValue!) + 1;
                    var array = (byte[])version.CurrentValue!;
                    Array.Clear(array);
                    BitConverter.TryWriteBytes(array, next);
                }
                if (hook == VersionHook.Increment)
                    version.CurrentValue = BitConverter.GetBytes(
                        entry.State == EntityState.Added ? 1L : BitConverter.ToInt64((byte[])version.OriginalValue!) + 1);
            }
            return new(result);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (hook == VersionHook.ReplaceAfterSave)
                foreach (var entry in eventData.Context!.ChangeTracker.Entries())
                    if (entry.Metadata.FindProperty("RowVersion") is not null)
                        entry.Property("RowVersion").CurrentValue = Guid.NewGuid().ToByteArray();
            return new(result);
        }
    }

    private sealed class Sender : IEmailOtpSender
    {
        public ConcurrentQueue<string> Codes { get; } = new();

        public Task SendAsync(string email, string code, string purpose, CancellationToken cancellationToken = default)
        {
            Codes.Enqueue(code);
            return Task.CompletedTask;
        }
    }
}
