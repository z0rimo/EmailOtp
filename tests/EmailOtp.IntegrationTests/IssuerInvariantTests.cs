using EmailOtp.IntegrationTests.Databases;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace EmailOtp.IntegrationTests;

/// <summary>Issuing without sending keeps the guarantees of <see cref="IEmailOtpService.RequestAsync"/> on every database.</summary>
public abstract class IssuerInvariantTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string Email = "user@example.com";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly ITestOutputHelper _output = output;
    private TestDatabase _database = null!;

    protected abstract Task<TestDatabase> CreateDatabaseAsync();

    public async Task InitializeAsync() => _database = await CreateDatabaseAsync();

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    [Fact]
    public async Task A_confirmed_code_replaces_the_previous_one()
    {
        await using var app = _database.CreateApp();
        var previous = await app.RequestCodeAsync(Email);
        var issued = await app.IssueAsync(Email);

        Assert.Equal(EmailOtpDeliveryStatus.Activated, (await app.ConfirmAsync(issued.Ticket)).Status);

        Assert.Equal(EmailOtpFailureReason.CodeMismatch, (await app.VerifyAsync(Email, previous)).FailureReason);
        Assert.True((await app.VerifyAsync(Email, issued.RevealCode())).Succeeded);
    }

    [Fact]
    public async Task An_unconfirmed_code_keeps_the_previous_one_and_only_its_hash_is_stored()
    {
        await using var app = _database.CreateApp(o => o.CodeLength = 12);
        var previous = await app.RequestCodeAsync(Email);
        var issued = await app.IssueAsync(Email);

        Assert.Equal("1", await _database.ScalarAsync($"SELECT COUNT(*) FROM {Table()} WHERE \"Status\" = 6"));
        Assert.Equal("0", await _database.ScalarAsync(
            $"SELECT COUNT(*) FROM {Table()} WHERE \"Email\" LIKE '%{issued.RevealCode()}%' OR \"Purpose\" LIKE '%{issued.RevealCode()}%'"));
        Assert.Equal(EmailOtpFailureReason.CodeMismatch, (await app.VerifyAsync(Email, issued.RevealCode())).FailureReason);
        Assert.True((await app.VerifyAsync(Email, previous)).Succeeded);
    }

    [Fact]
    public async Task A_confirmation_after_the_deadline_does_not_activate_and_keeps_the_previous_code()
    {
        var clock = new ManualClock(T0);
        await using var app = _database.CreateApp(clock: clock);
        var issued = await app.IssueAsync(Email);
        clock.Advance(TimeSpan.FromMinutes(6));
        var previous = await app.RequestCodeAsync(Email);
        clock.Advance(TimeSpan.FromMinutes(4));

        Assert.Equal(EmailOtpDeliveryStatus.NotActivated, (await app.ConfirmAsync(issued.Ticket)).Status);

        // The deadline is checked first, so the row expired; the active code is untouched.
        Assert.Equal("1", await _database.ScalarAsync($"SELECT COUNT(*) FROM {Table()} WHERE \"Status\" = 3"));
        Assert.True((await app.VerifyAsync(Email, previous)).Succeeded);
    }

    [Fact]
    public async Task A_late_confirmation_does_not_replace_a_code_issued_later()
    {
        var clock = new ManualClock(T0);
        await using var app = _database.CreateApp(o => o.CodeLength = 12, clock: clock);
        var earlier = await app.IssueAsync(Email);
        clock.Advance(TimeSpan.FromSeconds(1));
        var later = await app.IssueAsync(Email);

        Assert.Equal(EmailOtpDeliveryStatus.Activated, (await app.ConfirmAsync(later.Ticket)).Status);
        Assert.Equal(EmailOtpDeliveryStatus.NotActivated, (await app.ConfirmAsync(earlier.Ticket)).Status);

        Assert.True((await app.VerifyAsync(Email, later.RevealCode())).Succeeded);
    }

    [Fact]
    public async Task A_report_ends_the_code_and_keeps_the_previous_one()
    {
        await using var app = _database.CreateApp(o => o.CodeLength = 12);
        var previous = await app.RequestCodeAsync(Email);
        var issued = await app.IssueAsync(Email);

        await app.ReportAsync(issued.Ticket);

        Assert.Equal("1", await _database.ScalarAsync($"SELECT COUNT(*) FROM {Table()} WHERE \"Status\" = 5"));
        Assert.Equal(EmailOtpDeliveryStatus.NotActivated, (await app.ConfirmAsync(issued.Ticket)).Status);
        Assert.True((await app.VerifyAsync(Email, previous)).Succeeded);
    }

    [Fact]
    public async Task A_report_after_a_confirmation_keeps_the_code_active()
    {
        await using var app = _database.CreateApp();
        var issued = await app.IssueAsync(Email);
        await app.ConfirmAsync(issued.Ticket);

        await app.ReportAsync(issued.Ticket);

        Assert.Equal("1", await _database.ScalarAsync($"SELECT COUNT(*) FROM {Table()} WHERE \"Status\" = 0"));
        Assert.True((await app.VerifyAsync(Email, issued.RevealCode())).Succeeded);
    }

    [Fact]
    public async Task A_repeated_confirmation_returns_the_same_expiry_after_the_code_was_used()
    {
        await using var app = _database.CreateApp();
        var issued = await app.IssueAsync(Email);
        var first = await app.ConfirmAsync(issued.Ticket);
        Assert.True((await app.VerifyAsync(Email, issued.RevealCode())).Succeeded);

        var second = await app.ConfirmAsync(issued.Ticket);

        Assert.Equal(EmailOtpDeliveryStatus.Activated, second.Status);
        Assert.Equal(first.ExpiresAt, second.ExpiresAt);
        Assert.Equal("0", await _database.ScalarAsync($"SELECT COUNT(*) FROM {Table()} WHERE \"Status\" = 0"));
    }

    [Fact]
    public async Task A_confirmation_after_the_row_was_purged_does_not_activate()
    {
        var clock = new ManualClock(T0);
        await using var app = _database.CreateApp(clock: clock);
        var issued = await app.IssueAsync(Email);
        clock.Advance(TimeSpan.FromMinutes(10));

        Assert.Equal(1, await app.PurgeExpiredAsync(clock.GetUtcNow()));
        Assert.Equal(EmailOtpDeliveryStatus.NotActivated, (await app.ConfirmAsync(issued.Ticket)).Status);
        Assert.Equal("0", await _database.ScalarAsync($"SELECT COUNT(*) FROM {Table()}"));
    }

    [Fact]
    public async Task Parallel_confirmations_of_different_codes_leave_the_latest_one_active()
    {
        var clock = new ManualClock(T0);
        await using var app = _database.CreateApp(o => o.CodeLength = 12, clock: clock);
        var issued = new List<EmailOtpIssuedCode>();
        for (var i = 0; i < 8; i++)
        {
            issued.Add(await app.IssueAsync(Email));
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        var outcomes = await Task.WhenAll(issued.Select(c => Task.Run(async () =>
        {
            try { return (await app.ConfirmAsync(c.Ticket)).Status.ToString(); }
            catch (EmailOtpConcurrencyException) { return "conflict"; }
        })));
        _output.WriteLine(string.Join(", ", outcomes));

        Assert.Equal("1", await _database.ScalarAsync($"SELECT COUNT(*) FROM {Table()} WHERE \"Status\" = 0"));
        // Whatever order the confirmations ran in, the code issued last stays active, unless its own confirmation hit
        // a persistent conflict.
        if (outcomes[^1] == "Activated")
            Assert.True((await app.VerifyAsync(Email, issued[^1].RevealCode())).Succeeded);
    }

    [Fact]
    public async Task A_racing_confirmation_and_report_of_one_ticket_leave_one_outcome()
    {
        for (var round = 0; round < 10; round++)
        {
            await using var app = _database.CreateApp();
            var issued = await app.IssueAsync($"user{round}@example.com");
            using var start = new Barrier(2);

            var confirm = Task.Run(async () =>
            {
                start.SignalAndWait();
                try { await app.ConfirmAsync(issued.Ticket); }
                catch (InvalidOperationException) { }
            });
            var report = Task.Run(async () =>
            {
                start.SignalAndWait();
                try { await app.ReportAsync(issued.Ticket); }
                catch (InvalidOperationException) { }
            });
            await Task.WhenAll(confirm, report);

            var status = await _database.ScalarAsync(
                $"SELECT \"Status\" FROM {Table()} WHERE \"Email\" = 'user{round}@example.com'");
            _output.WriteLine($"round {round}: status {status}");
            Assert.Contains(status, new[] { "0", "5" }); // Active, or DeliveryFailed
        }
    }

    [Fact]
    public async Task Issuing_and_requesting_together_keep_one_active_code()
    {
        await using var app = _database.CreateApp(o => o.CodeLength = 12);

        var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
        {
            try
            {
                if (i % 2 == 0)
                    await app.RequestCodeAsync(Email);
                else
                    await app.ConfirmAsync((await app.IssueAsync(Email)).Ticket);
            }
            catch (EmailOtpConcurrencyException)
            {
                // A refused or conflicting activation is allowed; the invariant below is not.
            }
        }));
        await Task.WhenAll(tasks);

        Assert.Equal("1", await _database.ScalarAsync($"SELECT COUNT(*) FROM {Table()} WHERE \"Status\" = 0"));
    }

    [Fact]
    public async Task An_unconfirmed_code_is_purged_after_its_deadline()
    {
        var clock = new ManualClock(T0);
        await using var app = _database.CreateApp(clock: clock);
        await app.IssueAsync(Email);

        Assert.Equal(0, await app.PurgeExpiredAsync(clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, await app.PurgeExpiredAsync(clock.GetUtcNow()));
    }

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
}

[Trait("Database", "SQLite")]
public sealed class SqliteIssuerInvariantTests(ITestOutputHelper output) : IssuerInvariantTests(output)
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqliteDatabase.CreateAsync();
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerIssuerInvariantTests(ITestOutputHelper output) : IssuerInvariantTests(output)
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqlServerDatabase.CreateAsync();
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerSnapshotIssuerInvariantTests(ITestOutputHelper output) : IssuerInvariantTests(output)
{
    protected override async Task<TestDatabase> CreateDatabaseAsync()
        => await SqlServerDatabase.CreateAsync(new SqlServerSettings(ReadCommittedSnapshot: true));
}

[Trait("Database", "PostgreSQL")]
public sealed class PostgreSqlIssuerInvariantTests(ITestOutputHelper output) : IssuerInvariantTests(output)
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await PostgreSqlDatabase.CreateAsync();
}
