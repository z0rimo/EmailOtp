using System.Collections.Concurrent;
using EmailOtp;
using EmailOtp.EntityFramework;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace EmailOtp.IntegrationTests;

/// <summary>
/// Slot identity, attempt cap and one-time use on a real SQL Server, through the public API only.
/// Requires <c>EMAILOTP_TEST_SQLSERVER</c>: a connection string (without a database) for a disposable server whose
/// login may create databases. Without it these tests fail rather than skip, so a run that never reached
/// SQL Server cannot look green.
/// From 0.3.0 the email and purpose columns use a binary collation. Tests that end in
/// <c>_with_the_database_collation</c> use the database collation instead, with
/// <c>EmailOtpSqlServerComparison.DatabaseCollation</c>, because the store must also keep slots apart there.
/// </summary>
[Trait("Database", "SqlServer")]
public class SqlServerSlotSecurityTests
{
    private const string Victim = "victim@strasse.com";

    public static TheoryData<string, string> DatabaseEqualAddresses()
    {
        const string sharpS = "victim@straße.com", fullWidth = "ｖictim@strasse.com", softHyphen = "vic\u00ADtim@strasse.com";
        const string emoji = "victim@str\U0001F600asse.com", osage = "victim@str\U000104D8asse.com", latinExt = "victim@str\uA7B5asse.com";
        var data = new TheoryData<string, string>();
        foreach (var collation in new[] { "SQL_Latin1_General_CP1_CI_AS", "Korean_Wansung_CI_AS" })
            foreach (var sentTo in new[] { sharpS, fullWidth, emoji, osage, latinExt })
                data.Add(collation, sentTo);
        foreach (var collation in new[] { "Korean_100_CI_AS", "Latin1_General_100_CI_AS_SC_UTF8" })
            foreach (var sentTo in new[] { sharpS, fullWidth, softHyphen, latinExt })
                data.Add(collation, sentTo);
        return data;
    }

    [Theory, MemberData(nameof(DatabaseEqualAddresses))]
    public async Task Code_sent_to_a_database_equal_address_does_not_verify_another_address_with_the_database_collation(
        string collation, string sentTo)
    {
        await using var db = await TestDatabase.CreateAsync(collation, databaseCollationColumns: true);
        await db.RequestAsync(sentTo);
        Assert.Equal(1, await db.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges WHERE Email = @p", Victim)); // precondition

        for (var i = 0; i < 6; i++) // more than the cap of 5
            Assert.Equal(EmailOtpFailureReason.NotFound, (await db.VerifyAsync(Victim, "wrong")).FailureReason);
        Assert.Equal(EmailOtpFailureReason.NotFound, (await db.VerifyAsync(Victim, db.LastCode)).FailureReason);
        Assert.Equal(0, await db.ScalarAsync("SELECT SUM(AttemptCount) FROM EmailOtpChallenges"));

        Assert.True((await db.VerifyAsync(sentTo, db.LastCode)).Succeeded);
        Assert.False((await db.VerifyAsync(sentTo, db.LastCode)).Succeeded);
    }

    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS")]
    [InlineData("Korean_Wansung_CI_AS")]
    public async Task Issuing_to_a_database_equal_address_keeps_one_active_and_separate_codes_with_the_database_collation(
        string collation)
    {
        await using var db = await TestDatabase.CreateAsync(collation, databaseCollationColumns: true);
        await db.RequestAsync(Victim);
        var first = db.LastCode;
        await db.RequestAsync("victim@straße.com");
        var second = db.LastCode;

        Assert.Equal(1, await db.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges WHERE Status = 0"));
        Assert.False((await db.VerifyAsync(Victim, first)).Succeeded);
        Assert.False((await db.VerifyAsync(Victim, second)).Succeeded);
        Assert.True((await db.VerifyAsync("victim@straße.com", second)).Succeeded);
    }

#if !PACKAGE_BASELINE
    [Theory, MemberData(nameof(DatabaseEqualAddresses))]
    public async Task A_database_equal_address_has_its_own_slot(string collation, string sentTo)
    {
        await using var db = await TestDatabase.CreateAsync(collation);
        await db.RequestAsync(Victim);
        var victimCode = db.LastCode;
        await db.RequestAsync(sentTo);
        var otherCode = db.LastCode;

        Assert.Equal(2, await db.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges WHERE Status = 0"));
        Assert.Equal(1, await db.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges WHERE Email = @p", Victim));
        // The other address's code is a wrong code for the victim: one attempt on the victim's code, which stays
        // active, and nothing on the other one.
        Assert.Equal(EmailOtpFailureReason.CodeMismatch, (await db.VerifyAsync(Victim, otherCode)).FailureReason);
        Assert.Equal(1, await db.ScalarAsync("SELECT AttemptCount FROM EmailOtpChallenges WHERE Status = 0 AND Email = @p", Victim));
        Assert.Equal(0, await db.ScalarAsync("SELECT AttemptCount FROM EmailOtpChallenges WHERE Status = 0 AND Email = @p", sentTo));
        Assert.True((await db.VerifyAsync(Victim, victimCode)).Succeeded);
        Assert.True((await db.VerifyAsync(sentTo, otherCode)).Succeeded);
    }
#endif

    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "ｕser@x.com")]
    [InlineData("Korean_Wansung_CI_AS", "usér@x.com")]
    public async Task Varchar_columns_do_not_let_a_converted_address_receive_a_code(string collation, string sentTo)
    {
        await using var db = await TestDatabase.CreateAsync(collation);
        await db.ExecuteAsync(
            "DROP INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges; " +
            "ALTER TABLE EmailOtpChallenges ALTER COLUMN Email varchar(320) NOT NULL; " +
            "CREATE UNIQUE INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges (Email, Purpose) WHERE Status = 0");

#if PACKAGE_BASELINE
        await Assert.ThrowsAsync<ArgumentException>(() => db.RequestAsync(sentTo));

        Assert.Equal(0, db.MailCount);
        await db.RequestAsync("user@x.com");
        Assert.True((await db.VerifyAsync("user@x.com", db.LastCode)).Succeeded);
#else
        // From 0.3.0 the schema check stops every request on such a column, before the read-back would.
        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => db.RequestAsync(sentTo));
        Assert.Equal(EmailOtpSchemaProblem.UnsupportedConfiguration, ex.Problem);
        await Assert.ThrowsAsync<EmailOtpSchemaException>(() => db.RequestAsync("user@x.com"));
        Assert.Equal(0, db.MailCount);
        Assert.Equal(0, await db.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges"));
#endif
    }

    public enum VersionSource { Interceptor, Database }

    [Theory]
    [InlineData(VersionSource.Interceptor, false)]
    [InlineData(VersionSource.Interceptor, true)]
    [InlineData(VersionSource.Database, false)] // a model convention maps RowVersion with IsRowVersion()
    [InlineData(VersionSource.Database, true)]
    public async Task Row_versions_set_by_the_application_keep_working(VersionSource source, bool rcsi)
    {
        await using var db = await TestDatabase.CreateAsync(rcsi: rcsi, versionSource: source);

        await db.RequestAsync("once@x.com");
        await db.RequestAsync("once@x.com");
        Assert.True((await db.VerifyAsync("once@x.com", db.LastCode)).Succeeded);
        Assert.False((await db.VerifyAsync("once@x.com", db.LastCode)).Succeeded);

        await db.RequestAsync("cap@x.com");
        for (var expected = 4; expected >= 0; expected--)
            Assert.Equal(expected, (await db.VerifyAsync("cap@x.com", "wrong")).RemainingAttempts);
        Assert.False((await db.VerifyAsync("cap@x.com", db.LastCode)).Succeeded);

        await db.RequestAsync("race@x.com");
        var code = db.LastCode;
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => db.VerifyAsync("race@x.com", code))));
        Assert.Single(results, r => r.Succeeded);

        await db.RequestAsync("guess@x.com");
        results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => db.VerifyAsync("guess@x.com", "wrong"))));
        Assert.Equal(5, results.Count(r => r.FailureReason != EmailOtpFailureReason.NotFound));
    }

    public static TheoryData<QueryTrackingBehavior, bool, bool> Settings()
    {
        var data = new TheoryData<QueryTrackingBehavior, bool, bool>();
        foreach (var tracking in Enum.GetValues<QueryTrackingBehavior>())
            foreach (var autoDetect in new[] { true, false })
                foreach (var rcsi in new[] { false, true })
                    data.Add(tracking, autoDetect, rcsi);
        return data;
    }

    [Theory, MemberData(nameof(Settings))]
    public async Task Cap_and_one_time_use_hold_for_every_tracking_setting(
        QueryTrackingBehavior tracking, bool autoDetect, bool rcsi)
    {
        await using var db = await TestDatabase.CreateAsync(rcsi: rcsi, tracking: tracking, autoDetect: autoDetect);

        await db.RequestAsync("once@x.com");
        Assert.True((await db.VerifyAsync("once@x.com", db.LastCode)).Succeeded);
        Assert.False((await db.VerifyAsync("once@x.com", db.LastCode)).Succeeded);

        await db.RequestAsync("cap@x.com");
        for (var expected = 4; expected >= 0; expected--)
            Assert.Equal(expected, (await db.VerifyAsync("cap@x.com", "wrong")).RemainingAttempts);
        Assert.False((await db.VerifyAsync("cap@x.com", db.LastCode)).Succeeded);

        await db.RequestAsync("race@x.com");
        var code = db.LastCode;
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => db.VerifyAsync("race@x.com", code))));
        Assert.Single(results, r => r.Succeeded);

        await db.RequestAsync("guess@x.com");
        results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => db.VerifyAsync("guess@x.com", "wrong"))));
        Assert.Equal(5, results.Count(r => r.FailureReason != EmailOtpFailureReason.NotFound));
    }

    private sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddEmailOtp();
    }

#if !PACKAGE_BASELINE
    private sealed class DatabaseCollationDbContext(DbContextOptions<DatabaseCollationDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.AddEmailOtp(o => o.SqlServerComparison = EmailOtpSqlServerComparison.DatabaseCollation);
    }
#endif

    /// <summary>A separate type, because EF caches one model per context type.</summary>
    private sealed class DatabaseVersionDbContext(DbContextOptions<DatabaseVersionDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddEmailOtp();
            foreach (var entity in modelBuilder.Model.GetEntityTypes().ToList())
                modelBuilder.Entity(entity.Name).Property("RowVersion").IsRowVersion();
        }
    }

    private sealed class NewVersionInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            foreach (var entry in eventData.Context!.ChangeTracker.Entries())
                if (entry.State is EntityState.Added or EntityState.Modified)
                    entry.Property("RowVersion").CurrentValue = Guid.NewGuid().ToByteArray();
            return new(result);
        }
    }

    private sealed class CapturingSender : IEmailOtpSender
    {
        public ConcurrentQueue<string> Codes { get; } = new();

        public Task SendAsync(string email, string code, string purpose, CancellationToken cancellationToken = default)
        {
            Codes.Enqueue(code);
            return Task.CompletedTask;
        }
    }

    /// <summary>One throwaway database per test, dropped on dispose.</summary>
    private sealed class TestDatabase : IAsyncDisposable
    {
        private readonly string _server, _name;
        private readonly bool _autoDetect;
        private readonly CapturingSender _sender = new();
        private readonly ServiceProvider _services;

        private TestDatabase(
            string server, string name, QueryTrackingBehavior tracking, bool autoDetect, VersionSource? versionSource,
            bool databaseCollationColumns)
        {
            (_server, _name, _autoDetect) = (server, name, autoDetect);
            var services = new ServiceCollection();
            services.AddSingleton<IEmailOtpSender>(_sender);
            if (versionSource == VersionSource.Database)
                AddStore<DatabaseVersionDbContext>();
#if !PACKAGE_BASELINE
            else if (databaseCollationColumns)
                AddStore<DatabaseCollationDbContext>();
#endif
            else
                AddStore<TestDbContext>();
            _services = services.BuildServiceProvider();

            void AddStore<TContext>() where TContext : DbContext
            {
                services.AddDbContext<TContext>(o =>
                {
                    o.UseSqlServer(ConnectionString).UseQueryTrackingBehavior(tracking);
                    if (versionSource == VersionSource.Interceptor)
                        o.AddInterceptors(new NewVersionInterceptor());
                });
                services.AddScoped<DbContext>(p => p.GetRequiredService<TContext>());
                services.AddEmailOtp(o => o.Secret = "test-pepper-at-least-16-bytes-long!!").UseEntityFramework<TContext>();
            }
        }

        public string LastCode => _sender.Codes.Last();

        public int MailCount => _sender.Codes.Count;

        public Task ExecuteAsync(string sql) => ExecuteAsync(ConnectionString, sql, _name);

        private string ConnectionString => new SqlConnectionStringBuilder(_server) { InitialCatalog = _name }.ConnectionString;

        public static async Task<TestDatabase> CreateAsync(
            string collation = "SQL_Latin1_General_CP1_CI_AS", bool rcsi = false,
            QueryTrackingBehavior tracking = QueryTrackingBehavior.TrackAll, bool autoDetect = true,
            VersionSource? versionSource = null, bool databaseCollationColumns = false)
        {
            var server = Environment.GetEnvironmentVariable("EMAILOTP_TEST_SQLSERVER")
                ?? throw new InvalidOperationException("EMAILOTP_TEST_SQLSERVER is not set; see the class remarks.");
            var name = $"emailotp_{Guid.NewGuid():N}";
            await ExecuteAsync(server, $"CREATE DATABASE [{name}] COLLATE {collation}");
            await ExecuteAsync(server, $"ALTER DATABASE [{name}] SET READ_COMMITTED_SNAPSHOT {(rcsi ? "ON" : "OFF")}");
            var db = new TestDatabase(server, name, tracking, autoDetect, versionSource, databaseCollationColumns);
            await using var scope = db._services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<DbContext>().Database.EnsureCreatedAsync();
            if (databaseCollationColumns)
                await db.ExecuteAsync(
                    "DROP INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges; " +
                    "ALTER TABLE EmailOtpChallenges ALTER COLUMN Email nvarchar(320) COLLATE DATABASE_DEFAULT NOT NULL; " +
                    "ALTER TABLE EmailOtpChallenges ALTER COLUMN Purpose nvarchar(64) COLLATE DATABASE_DEFAULT NOT NULL; " +
                    "CREATE UNIQUE INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges (Email, Purpose) WHERE Status = 0");
            return db;
        }

        public Task RequestAsync(string email) => UseAsync(s => s.RequestAsync(email));

        public Task<EmailOtpVerifyResult> VerifyAsync(string email, string code) => UseAsync(s => s.VerifyAsync(email, code));

        public async Task<int> ScalarAsync(string sql, string? parameter = null)
        {
            await using var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand(sql, connection);
            if (parameter is not null) command.Parameters.AddWithValue("@p", parameter);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await using (var connection = new SqlConnection(ConnectionString))
                SqlConnection.ClearPool(connection);
            await Databases.SqlServerDatabase.DropAsync(_server, _name);
        }

        private async Task<T> UseAsync<T>(Func<IEmailOtpService, Task<T>> action)
        {
            await using var scope = _services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<DbContext>().ChangeTracker.AutoDetectChangesEnabled = _autoDetect;
            return await action(scope.ServiceProvider.GetRequiredService<IEmailOtpService>());
        }

        private static async Task ExecuteAsync(string server, string sql, string database = "master")
        {
            await using var connection = new SqlConnection(new SqlConnectionStringBuilder(server) { InitialCatalog = database }.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
