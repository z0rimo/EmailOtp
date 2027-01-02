using System.Transactions;
using EmailOtp.IntegrationTests.Databases;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EmailOtp.IntegrationTests;

/// <summary>Issuing, confirming, reporting and verifying refuse to run inside a transaction the caller opened.</summary>
public abstract class CallerTransactionIntegrationTests : IAsyncLifetime
{
    private const string Email = "user@example.com";
    private const string Refusal = "EmailOtp must not be called inside a transaction you opened";

    protected TestDatabase Database { get; private set; } = null!;

    protected abstract Task<TestDatabase> CreateDatabaseAsync();

    public async Task InitializeAsync() => Database = await CreateDatabaseAsync();

    public async Task DisposeAsync()
    {
        if (Database is not null)
            await Database.DisposeAsync();
    }

    [Fact]
    public async Task Request_inside_a_context_transaction_sends_and_stores_nothing()
    {
        await using var app = Database.CreateApp();
        await using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync();
            await RefusedAsync(() => scope.ServiceProvider.GetRequiredService<IEmailOtpService>().RequestAsync(Email));
            await tx.RollbackAsync();
        }

        Assert.Equal("0", await CountAsync());
        Assert.Throws<InvalidOperationException>(() => app.Outbox.LastCode(Email));
    }

    [Fact]
    public async Task Verify_inside_a_context_transaction_changes_nothing()
    {
        await using var app = Database.CreateApp();
        var code = await app.RequestCodeAsync(Email);
        var before = await RowAsync();

        await using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync();
            var otp = scope.ServiceProvider.GetRequiredService<IEmailOtpService>();
            await RefusedAsync(() => otp.VerifyAsync(Email, code == "000000" ? "111111" : "000000"));
            await RefusedAsync(() => otp.VerifyAsync(Email, code));
            await tx.RollbackAsync();
        }

        Assert.Equal(before, await RowAsync());
        Assert.True((await app.VerifyAsync(Email, code)).Succeeded);
    }

    [Fact]
    public async Task A_v2_verification_inside_a_context_transaction_changes_nothing()
    {
        await using var app = Database.CreateApp(o =>
        {
            o.HashFormat = EmailOtpHashFormat.V2;
            o.PreviousSecrets.Add(new EmailOtpPreviousSecret(2, "previous-integration-secret-0123456"));
        });
        var code = await app.RequestCodeAsync(Email);
        var before = await RowAsync();

        await using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync();
            var otp = scope.ServiceProvider.GetRequiredService<IEmailOtpService>();
            await RefusedAsync(() => otp.VerifyAsync(Email, code == "000000" ? "111111" : "000000"));
            await RefusedAsync(() => otp.VerifyAsync(Email, code));
            await tx.RollbackAsync();
        }

        Assert.Equal(before, await RowAsync());
        Assert.True((await app.VerifyAsync(Email, code)).Succeeded);
    }

    [Fact]
    public async Task Issue_inside_a_context_transaction_stores_nothing()
    {
        await using var app = Database.CreateApp();
        await using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync();
            await RefusedAsync(() => scope.ServiceProvider.GetRequiredService<IEmailOtpIssuer>().IssueAsync(Email));
            await tx.RollbackAsync();
        }

        Assert.Equal("0", await CountAsync());
    }

    [Fact]
    public async Task Confirm_inside_a_context_transaction_changes_nothing_and_works_outside_it()
    {
        await using var app = Database.CreateApp(o => o.CodeLength = 12);
        var previous = await app.RequestCodeAsync(Email);
        var issued = await app.IssueAsync(Email);
        var before = await StatusesAsync();

        await using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync();
            await RefusedAsync(
                () => scope.ServiceProvider.GetRequiredService<IEmailOtpIssuer>().ConfirmDeliveredAsync(issued.Ticket));
            await tx.RollbackAsync();
        }

        Assert.Equal(before, await StatusesAsync());
        Assert.True((await app.VerifyAsync(Email, previous)).Succeeded);
        Assert.Equal(EmailOtpDeliveryStatus.Activated, (await app.ConfirmAsync(issued.Ticket)).Status);
        Assert.True((await app.VerifyAsync(Email, issued.RevealCode())).Succeeded);
    }

    [Fact]
    public async Task Report_inside_a_context_transaction_changes_nothing_and_works_outside_it()
    {
        await using var app = Database.CreateApp();
        var issued = await app.IssueAsync(Email);

        await using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync();
            await RefusedAsync(
                () => scope.ServiceProvider.GetRequiredService<IEmailOtpIssuer>().ReportDeliveryFailedAsync(issued.Ticket));
            await tx.RollbackAsync();
        }

        Assert.Equal("6", await StatusesAsync()); // PendingDelivery
        await app.ReportAsync(issued.Ticket);
        Assert.Equal("5", await StatusesAsync()); // DeliveryFailed
    }

    [Fact]
    public async Task An_adopted_transaction_is_refused_too()
    {
        await using var app = Database.CreateApp();
        await using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await db.Database.OpenConnectionAsync();
            await using var raw = await db.Database.GetDbConnection().BeginTransactionAsync();
            await db.Database.UseTransactionAsync(raw);
            await RefusedAsync(() => scope.ServiceProvider.GetRequiredService<IEmailOtpService>().RequestAsync(Email));
            await RefusedAsync(() => scope.ServiceProvider.GetRequiredService<IEmailOtpIssuer>().IssueAsync(Email));
            await raw.RollbackAsync();
        }

        Assert.Equal("0", await CountAsync());
    }

    [Fact]
    public async Task Every_call_inside_a_TransactionScope_is_refused()
    {
        await using var app = Database.CreateApp();
        var code = await app.RequestCodeAsync(Email);
        var issued = await app.IssueAsync("other@example.com");
        var before = await StatusesAsync();

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var scope = app.CreateScope();
            var otp = scope.ServiceProvider.GetRequiredService<IEmailOtpService>();
            var issuer = scope.ServiceProvider.GetRequiredService<IEmailOtpIssuer>();
            await RefusedAsync(() => otp.RequestAsync(Email));
            await RefusedAsync(() => otp.VerifyAsync(Email, code));
            await RefusedAsync(() => issuer.IssueAsync(Email));
            await RefusedAsync(() => issuer.ConfirmDeliveredAsync(issued.Ticket));
            await RefusedAsync(() => issuer.ReportDeliveryFailedAsync(issued.Ticket));
        }

        Assert.Equal(before, await StatusesAsync());
        Assert.True((await app.VerifyAsync(Email, code)).Succeeded);
        Assert.Equal(EmailOtpDeliveryStatus.Activated, (await app.ConfirmAsync(issued.Ticket)).Status);
    }

    [Fact]
    public async Task Calls_in_a_suppressed_scope_work()
    {
        await using var app = Database.CreateApp();
        using (new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled))
        {
            var code = await app.RequestCodeAsync(Email);
            Assert.True((await app.VerifyAsync(Email, code)).Succeeded);
            var issued = await app.IssueAsync(Email);
            Assert.Equal(EmailOtpDeliveryStatus.Activated, (await app.ConfirmAsync(issued.Ticket)).Status);
        }
    }

    /// <summary>
    /// With a retrying execution strategy, a caller can only open its own transaction inside the strategy; every call
    /// made there is refused. Without a transaction, the same configuration works.
    /// </summary>
    protected async Task RetryingStrategyCase(Action<DbContextOptionsBuilder> enableRetry)
    {
        await using var app = Database.CreateApp(configure: enableRetry);
        var issued = await app.IssueAsync("other@example.com");

        await using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var otp = scope.ServiceProvider.GetRequiredService<IEmailOtpService>();
            var issuer = scope.ServiceProvider.GetRequiredService<IEmailOtpIssuer>();
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                await RefusedAsync(() => otp.RequestAsync(Email));
                await RefusedAsync(() => otp.VerifyAsync(Email, "000000"));
                await RefusedAsync(() => issuer.IssueAsync(Email));
                await RefusedAsync(() => issuer.ConfirmDeliveredAsync(issued.Ticket));
                await RefusedAsync(() => issuer.ReportDeliveryFailedAsync(issued.Ticket));
                await tx.RollbackAsync();
            });
        }

        Assert.Equal("6", await StatusesAsync());
        var code = await app.RequestCodeAsync(Email);
        Assert.True((await app.VerifyAsync(Email, code)).Succeeded);
        Assert.Equal(EmailOtpDeliveryStatus.Activated, (await app.ConfirmAsync(issued.Ticket)).Status);
    }

    /// <summary>
    /// Verifying inside the transaction <paramref name="begin"/> opens is refused, for a wrong and a right code, and
    /// changes nothing; the code still works afterwards. <paramref name="begin"/> returns what ends the transaction.
    /// </summary>
    protected async Task VerifyIsRefusedInsideAsync(Func<TestDbContext, Task<Func<Task>>> begin)
    {
        await using var app = Database.CreateApp();
        var code = await app.RequestCodeAsync(Email);
        var before = await RowAsync();

        await using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var otp = scope.ServiceProvider.GetRequiredService<IEmailOtpService>();
            var end = await begin(db);
            try
            {
                await RefusedAsync(() => otp.VerifyAsync(Email, code == "000000" ? "111111" : "000000"));
                await RefusedAsync(() => otp.VerifyAsync(Email, code));
            }
            finally
            {
                await end();
            }
        }

        Assert.Equal(before, await RowAsync());
        Assert.True((await app.VerifyAsync(Email, code)).Succeeded);
    }

    /// <summary>Requesting inside the transaction <paramref name="begin"/> opens is refused and sends and stores nothing.</summary>
    protected async Task RequestIsRefusedInsideAsync(Func<TestDbContext, Task<Func<Task>>> begin)
    {
        await using var app = Database.CreateApp();
        await using (var scope = app.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var end = await begin(db);
            try
            {
                await RefusedAsync(() => scope.ServiceProvider.GetRequiredService<IEmailOtpService>().RequestAsync(Email));
            }
            finally
            {
                await end();
            }
        }

        Assert.Equal("0", await CountAsync());
        Assert.Throws<InvalidOperationException>(() => app.Outbox.LastCode(Email));
    }

    /// <summary>Opens the connection and runs <paramref name="sql"/>; ending runs <paramref name="endSql"/>.</summary>
    protected static async Task<Func<Task>> InSqlAsync(TestDbContext db, string sql, string endSql)
    {
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync(sql);
        return () => db.Database.ExecuteSqlRawAsync(endSql);
    }

    /// <summary>Opens the connection and begins a transaction on it, without telling EF Core.</summary>
    protected static async Task<Func<Task>> OnTheConnectionAsync(TestDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        var tx = await db.Database.GetDbConnection().BeginTransactionAsync();
        return async () =>
        {
            await tx.RollbackAsync();
            await tx.DisposeAsync();
        };
    }

    /// <summary>Opens the connection and enlists it, through EF Core, in a transaction created for it.</summary>
    protected static async Task<Func<Task>> EnlistedThroughEfCoreAsync(TestDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        var tx = new CommittableTransaction();
        db.Database.EnlistTransaction(tx);
        return () =>
        {
            tx.Rollback();
            tx.Dispose();
            return Task.CompletedTask;
        };
    }

    private static async Task RefusedAsync(Func<Task> call)
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(call);
        Assert.StartsWith(Refusal, e.Message);
    }

    private Task<string?> CountAsync() => Database.ScalarAsync($"SELECT COUNT(*) FROM {Table()}");

    private async Task<string> StatusesAsync()
    {
        await using var context = Database.CreateContext();
        await context.Database.OpenConnectionAsync();
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"SELECT \"Status\" FROM {Table()} ORDER BY \"CreatedAt\", \"Status\"";
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            values.Add(Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        return string.Join(",", values);
    }

    private async Task<string> RowAsync()
    {
        await using var context = Database.CreateContext();
        await context.Database.OpenConnectionAsync();
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"SELECT \"Status\", \"AttemptCount\", \"RowVersion\" FROM {Table()}";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var row = $"{reader.GetValue(0)}|{reader.GetValue(1)}|{Convert.ToHexString((byte[])reader.GetValue(2))}";
        Assert.False(await reader.ReadAsync());
        return row;
    }

    private string Table()
    {
        using var context = Database.CreateContext();
        return $"\"{context.Model.GetEntityTypes().Single().GetTableName()}\"";
    }
}

[Trait("Database", "SQLite")]
public sealed class SqliteCallerTransactionIntegrationTests : CallerTransactionIntegrationTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqliteDatabase.CreateAsync();

    [Fact]
    public Task Verify_inside_a_transaction_begun_on_the_connection_is_refused()
        => VerifyIsRefusedInsideAsync(OnTheConnectionAsync);

    [Fact]
    public Task Request_inside_a_transaction_begun_on_the_connection_is_refused()
        => RequestIsRefusedInsideAsync(OnTheConnectionAsync);

    [Fact]
    public Task Verify_inside_a_transaction_begun_in_sql_is_refused()
        => VerifyIsRefusedInsideAsync(db => InSqlAsync(db, "BEGIN", "ROLLBACK"));

    [Fact]
    public Task Request_inside_a_transaction_begun_in_sql_is_refused()
        => RequestIsRefusedInsideAsync(db => InSqlAsync(db, "BEGIN", "ROLLBACK"));
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerCallerTransactionIntegrationTests : CallerTransactionIntegrationTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqlServerDatabase.CreateAsync();

    [Fact]
    public Task A_retrying_strategy_does_not_let_a_caller_transaction_through()
        => RetryingStrategyCase(b => b.UseSqlServer(((SqlServerDatabase)Database).ConnectionString,
            o => o.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), [8134])));

    [Fact]
    public Task Verify_inside_a_transaction_begun_in_sql_is_refused()
        => VerifyIsRefusedInsideAsync(db => InSqlAsync(db, "BEGIN TRANSACTION", "IF @@TRANCOUNT > 0 ROLLBACK"));

    [Fact]
    public Task Request_inside_a_transaction_begun_in_sql_is_refused()
        => RequestIsRefusedInsideAsync(db => InSqlAsync(db, "BEGIN TRANSACTION", "IF @@TRANCOUNT > 0 ROLLBACK"));

    [Fact]
    public Task Verify_with_implicit_transactions_on_is_refused()
        => VerifyIsRefusedInsideAsync(
            db => InSqlAsync(db, "SET IMPLICIT_TRANSACTIONS ON", "IF @@TRANCOUNT > 0 ROLLBACK; SET IMPLICIT_TRANSACTIONS OFF"));

    [Fact]
    public Task Request_with_implicit_transactions_on_is_refused()
        => RequestIsRefusedInsideAsync(
            db => InSqlAsync(db, "SET IMPLICIT_TRANSACTIONS ON", "IF @@TRANCOUNT > 0 ROLLBACK; SET IMPLICIT_TRANSACTIONS OFF"));

    [Fact]
    public Task Verify_inside_a_transaction_enlisted_through_ef_core_is_refused()
        => VerifyIsRefusedInsideAsync(EnlistedThroughEfCoreAsync);
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerSnapshotCallerTransactionIntegrationTests : CallerTransactionIntegrationTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync()
        => await SqlServerDatabase.CreateAsync(new SqlServerSettings(ReadCommittedSnapshot: true));

    [Fact]
    public Task A_retrying_strategy_does_not_let_a_caller_transaction_through()
        => RetryingStrategyCase(b => b.UseSqlServer(((SqlServerDatabase)Database).ConnectionString,
            o => o.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), [8134])));

    [Fact]
    public Task Verify_inside_a_transaction_begun_in_sql_is_refused()
        => VerifyIsRefusedInsideAsync(db => InSqlAsync(db, "BEGIN TRANSACTION", "IF @@TRANCOUNT > 0 ROLLBACK"));

    [Fact]
    public Task Request_inside_a_transaction_begun_in_sql_is_refused()
        => RequestIsRefusedInsideAsync(db => InSqlAsync(db, "BEGIN TRANSACTION", "IF @@TRANCOUNT > 0 ROLLBACK"));

    [Fact]
    public Task Verify_with_implicit_transactions_on_is_refused()
        => VerifyIsRefusedInsideAsync(
            db => InSqlAsync(db, "SET IMPLICIT_TRANSACTIONS ON", "IF @@TRANCOUNT > 0 ROLLBACK; SET IMPLICIT_TRANSACTIONS OFF"));

    [Fact]
    public Task Request_with_implicit_transactions_on_is_refused()
        => RequestIsRefusedInsideAsync(
            db => InSqlAsync(db, "SET IMPLICIT_TRANSACTIONS ON", "IF @@TRANCOUNT > 0 ROLLBACK; SET IMPLICIT_TRANSACTIONS OFF"));

    [Fact]
    public Task Verify_inside_a_transaction_enlisted_through_ef_core_is_refused()
        => VerifyIsRefusedInsideAsync(EnlistedThroughEfCoreAsync);
}

[Trait("Database", "PostgreSQL")]
public sealed class PostgreSqlCallerTransactionIntegrationTests : CallerTransactionIntegrationTests
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await PostgreSqlDatabase.CreateAsync();

    [Fact]
    public Task A_retrying_strategy_does_not_let_a_caller_transaction_through()
        => RetryingStrategyCase(b => b.UseNpgsql(((PostgreSqlDatabase)Database).ConnectionString,
            o => o.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), ["22012"])));

    [Fact]
    public Task Verify_inside_a_transaction_enlisted_through_ef_core_is_refused()
        => VerifyIsRefusedInsideAsync(EnlistedThroughEfCoreAsync);
}
