using System.Data.Common;
using System.Linq.Expressions;
using EmailOtp.EntityFramework;
using EmailOtp.IntegrationTests.Databases;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace EmailOtp.IntegrationTests;

/// <summary>
/// <c>PurgeExpiredAsync</c> run to the end on a real database: which rows it deletes, the application's query
/// filters, purges that overlap, cancellation, and errors.
/// </summary>
public abstract class PurgeTests(ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private TestDatabase _database = null!;

    protected abstract Task<TestDatabase> CreateDatabaseAsync();

    public async Task InitializeAsync() => _database = await CreateDatabaseAsync();

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact]
    public async Task Rows_expiring_at_or_before_the_given_time_are_deleted_and_later_ones_kept()
    {
        var clock = new ManualClock(T0);
        await using var app = _database.CreateApp(clock: clock);
        await app.RequestCodeAsync("first@example.com");
        clock.Advance(TimeSpan.FromMinutes(1));
        await app.RequestCodeAsync("second@example.com");
        var first = await ExpiryAsync("first@example.com");
        var second = await ExpiryAsync("second@example.com");
        Assert.True(first < second);

        Assert.Equal(0, await app.PurgeExpiredAsync(first.AddTicks(-1)));
        Assert.Equal(1, await app.PurgeExpiredAsync(first));
        Assert.Equal(0, await app.PurgeExpiredAsync(second.AddTicks(-1)));
        Assert.Equal(1, await app.PurgeExpiredAsync(second));
        Assert.Equal("0", await CountAsync());
    }

    [Fact]
    public async Task Rows_the_application_filters_out_are_not_deleted()
    {
        var sender = new Sender();
        var services = new ServiceCollection();
        services.AddDbContext<FinishedRowsHiddenContext>(o => _database.Configure(o));
        services.AddSingleton<IEmailOtpSender>(sender);
        services.AddEmailOtp(o => o.Secret = "integration-test-secret-0123456789").UseEntityFramework<FinishedRowsHiddenContext>();
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        async Task<T> UseAsync<T>(Func<IServiceProvider, Task<T>> action)
        {
            await using var scope = provider.CreateAsyncScope();
            return await action(scope.ServiceProvider);
        }

        await UseAsync(s => s.GetRequiredService<IEmailOtpService>().RequestAsync("user@example.com"));
        Assert.True((await UseAsync(s => s.GetRequiredService<IEmailOtpService>().VerifyAsync("user@example.com", sender.LastCode))).Succeeded);
        await UseAsync(s => s.GetRequiredService<IEmailOtpService>().RequestAsync("user@example.com"));

        // The verified row is hidden by the filter, so only the active one is deleted.
        var removed = await UseAsync(s => s.GetRequiredService<IEmailOtpStore>().PurgeExpiredAsync(DateTimeOffset.UtcNow.AddDays(1)));

        Assert.Equal(1, removed);
        Assert.Equal("1", await CountAsync());
        Assert.Equal("1", await _database.ScalarAsync($"SELECT COUNT(*) FROM {Table()} WHERE \"Status\" = 1"));
    }

    [Fact]
    public async Task Overlapping_purges_delete_each_row_once_and_keep_live_codes()
    {
        var clock = new ManualClock(T0);
        await using var app = _database.CreateApp(clock: clock);
        const int expired = 12;
        for (var i = 0; i < expired; i++)
            await app.RequestCodeAsync($"old{i}@example.com");
        clock.Advance(TimeSpan.FromHours(1));
        var live = await app.RequestCodeAsync("live@example.com");
        var cutoff = T0.AddMinutes(30);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            try { return await app.PurgeExpiredAsync(cutoff); }
            catch (DbException ex)
            {
                // A database may end one of two overlapping deletes (for example as a deadlock victim). That is the
                // database's own error, passed on unchanged; the purge can simply run again.
                output.WriteLine($"purge failed: {ex.GetType().Name}");
                return (int?)null;
            }
        })));
        var deleted = results.Sum(r => r ?? 0) + await app.PurgeExpiredAsync(cutoff);

        Assert.Equal(expired, deleted);
        Assert.Contains(results, r => r is not null);
        Assert.Equal("1", await CountAsync());
        Assert.True((await app.VerifyAsync("live@example.com", live)).Succeeded);
    }

    [Fact]
    public async Task A_cancelled_purge_throws_and_deletes_nothing()
    {
        await using var app = _database.CreateApp();
        await app.RequestCodeAsync("user@example.com");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => app.PurgeExpiredAsync(DateTimeOffset.UtcNow.AddDays(1), new CancellationToken(canceled: true)));

        Assert.Equal("1", await CountAsync());
    }

    [Fact]
    public async Task An_error_from_the_delete_reaches_the_caller_unchanged()
    {
        var failing = new FailDelete();
        await using var app = _database.CreateApp(configure: o => o.AddInterceptors(failing));
        await app.RequestCodeAsync("user@example.com");
        failing.Armed = true;

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => app.PurgeExpiredAsync(DateTimeOffset.UtcNow.AddDays(1)));

        Assert.Same(failing.Thrown, ex);
        Assert.Equal("1", await CountAsync());
    }

    private async Task<DateTimeOffset> ExpiryAsync(string email)
        => new(long.Parse((await _database.ScalarAsync(
            $"SELECT \"ExpiresAt\" FROM {Table()} WHERE \"Email\" = '{email}'"))!), TimeSpan.Zero);

    private Task<string?> CountAsync() => _database.ScalarAsync($"SELECT COUNT(*) FROM {Table()}");

    private string Table()
    {
        using var context = _database.CreateContext();
        return $"\"{context.Model.GetEntityTypes().Single().GetTableName()}\"";
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Sender : IEmailOtpSender
    {
        public string LastCode { get; private set; } = "";

        public Task SendAsync(string email, string code, string purpose, CancellationToken cancellationToken = default)
        {
            LastCode = code;
            return Task.CompletedTask;
        }
    }

    /// <summary>Once armed, fails every DELETE before it reaches the database.</summary>
    private sealed class FailDelete : DbCommandInterceptor
    {
        public bool Armed { get; set; }

        public InvalidDataException Thrown { get; } = new("delete refused by the test");

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => Armed && command.CommandText.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
                ? throw Thrown
                : new(result);
    }

    /// <summary>An application context whose global query filter hides verified codes.</summary>
    public sealed class FinishedRowsHiddenContext(DbContextOptions<FinishedRowsHiddenContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddEmailOtp();
            var type = modelBuilder.Model.GetEntityTypes().Single();
            var parameter = Expression.Parameter(type.ClrType);
            var status = Expression.Property(parameter, "Status");
            var verified = Expression.Constant(Enum.ToObject(status.Type, 1));
            modelBuilder.Entity(type.ClrType).HasQueryFilter(Expression.Lambda(Expression.NotEqual(status, verified), parameter));
        }
    }
}

[Trait("Database", "SQLite")]
public sealed class SqlitePurgeTests(ITestOutputHelper output) : PurgeTests(output)
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqliteDatabase.CreateAsync();
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerPurgeTests(ITestOutputHelper output) : PurgeTests(output)
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqlServerDatabase.CreateAsync();
}

[Trait("Database", "PostgreSQL")]
public sealed class PostgreSqlPurgeTests(ITestOutputHelper output) : PurgeTests(output)
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await PostgreSqlDatabase.CreateAsync();
}
