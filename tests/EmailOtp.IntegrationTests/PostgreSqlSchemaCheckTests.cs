using System.Collections.Concurrent;
using System.Data.Common;
using EmailOtp.EntityFramework;
using EmailOtp.IntegrationTests.Databases;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit.Abstractions;

namespace EmailOtp.IntegrationTests;

/// <summary>
/// The schema check before a code is issued on PostgreSQL, against real databases, through the public API:
/// <list type="bullet">
///   <item>tables that compare Email and Purpose as plain strings issue codes, in the forms an application may have;</item>
///   <item>citext, nondeterministic collations, other operator classes and an index that does not enforce uniqueness
///   stop the request before anything is saved or mailed;</item>
///   <item>codes issued earlier still verify only for their own address while requests are stopped;</item>
///   <item>which database permissions the check needs, and that it reads the table EF Core uses.</item>
/// </list>
/// Uses API added after 0.2.2, so a build against a 0.2.2 or earlier package leaves this file out.
/// </summary>
[Trait("Database", "PostgreSQL")]
public class PostgreSqlSchemaCheckTests(ITestOutputHelper output)
{
    private const string Table = "\"EmailOtpChallenges\"";
    private const string Index = "\"IX_EmailOtpChallenges_Email_Purpose\"";
    private const string Columns = "\"Email\", \"Purpose\"";
    private const string Filter = "WHERE \"Status\" = 0";
    private const string CaseInsensitive =
        "CREATE COLLATION case_insensitive (provider = icu, locale = 'und-u-ks-level2', deterministic = false); ";
    private const string Citext = "CREATE EXTENSION IF NOT EXISTS citext; ";

    // ---------------------------------------------------------------- tables that issue codes

    public static TheoryData<string> Accepted() => new()
    {
        "0.2 schema",
        "text columns",
        "longer varchar",
        "varchar without a length",
        "varchar domain",
        "domain over a domain",
        "C collation on Email",
        "text_pattern_ops index",
        "varchar_pattern_ops index",
        "index with an INCLUDE column",
    };

    [Theory, MemberData(nameof(Accepted))]
    public async Task A_table_that_compares_plain_strings_issues_codes(string change)
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        await ChangeAsync(database, change);

        await using var app = new App<PlainContext>(database.ConnectionString);
        var code = await app.RequestAsync("user@example.com");

        Assert.True((await app.VerifyAsync("user@example.com", code)).Succeeded);
    }

    // ---------------------------------------------------------------- each unsafe table stops the request

    public static TheoryData<string, EmailOtpSchemaProblem, string> Differences() => new()
    {
        { "citext", EmailOtpSchemaProblem.UnsupportedConfiguration, "is not varchar or text" },
        { "citext domain", EmailOtpSchemaProblem.UnsupportedConfiguration, "is not varchar or text" },
        { "character", EmailOtpSchemaProblem.UnsupportedConfiguration, "is not varchar or text" },
        { "nondeterministic column", EmailOtpSchemaProblem.UnsupportedConfiguration, "nondeterministic collation" },
        { "nondeterministic domain", EmailOtpSchemaProblem.UnsupportedConfiguration, "nondeterministic collation" },
        { "nondeterministic index key", EmailOtpSchemaProblem.UnsupportedConfiguration, "nondeterministic collation" },
        { "shorter varchar", EmailOtpSchemaProblem.UnsupportedConfiguration, "is shorter than 320 characters" },
        { "own operator class", EmailOtpSchemaProblem.UnsupportedConfiguration, "operator class" },
        { "no index", EmailOtpSchemaProblem.UnsupportedConfiguration, "is missing or is not a valid unique B-tree index" },
        { "index without filter", EmailOtpSchemaProblem.UnsupportedConfiguration, "is missing or is not a valid unique B-tree index" },
        { "other filter", EmailOtpSchemaProblem.UnsupportedConfiguration, "is missing or is not a valid unique B-tree index" },
        { "index not unique", EmailOtpSchemaProblem.UnsupportedConfiguration, "is missing or is not a valid unique B-tree index" },
        { "expression index", EmailOtpSchemaProblem.UnsupportedConfiguration, "is missing or is not a valid unique B-tree index" },
        { "three keys", EmailOtpSchemaProblem.UnsupportedConfiguration, "is missing or is not a valid unique B-tree index" },
        { "filter on a lowercase status column", EmailOtpSchemaProblem.UnsupportedConfiguration, "is missing or is not a valid unique B-tree index" },
        { "view", EmailOtpSchemaProblem.UnsupportedConfiguration, "it is not a table" },
        { "no table", EmailOtpSchemaProblem.PermissionDenied, "could not be found or read" },
    };

    [Theory, MemberData(nameof(Differences))]
    public async Task An_unsafe_table_stops_the_request_before_anything_is_saved_or_mailed(
        string change, EmailOtpSchemaProblem problem, string message)
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        await ChangeAsync(database, change);

        var ex = await RequestBlockedAsync<PlainContext>(database.ConnectionString, "user@example.com");

        Assert.Equal(problem, ex.Problem);
        Assert.False(ex.IsTransient);
        Assert.Contains(message, ex.Message);
        AssertNoData(ex, database.ConnectionString, "user@example.com");
        Assert.Null(ex.InnerException);
        if (change != "no table")
            Assert.Equal("0", await database.ScalarAsync($"SELECT COUNT(*) FROM {Table}"));
    }

    /// <summary>
    /// A unique index built with CREATE INDEX CONCURRENTLY that failed (here on duplicate rows) stays in the catalog,
    /// marked not valid, and does not enforce uniqueness.
    /// </summary>
    [Fact]
    public async Task An_index_left_invalid_by_a_failed_concurrent_build_stops_the_request()
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        await ExecuteAsync(database, $"DROP INDEX {Index}; " +
            $"INSERT INTO {Table} (\"Id\", \"Email\", \"Purpose\", \"CodeHash\", \"ExpiresAt\", \"CreatedAt\", \"UpdatedAt\", " +
            "\"AttemptCount\", \"Status\", \"RowVersion\") VALUES " +
            "(gen_random_uuid(), 'dup@example.com', 'login', '\\x00', 0, 0, 0, 0, 0, '\\x00'), " +
            "(gen_random_uuid(), 'dup@example.com', 'login', '\\x00', 0, 0, 0, 0, 0, '\\x00')");
        var failed = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(database,
            $"CREATE UNIQUE INDEX CONCURRENTLY {Index} ON {Table} ({Columns}) {Filter}"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, failed.SqlState);
        await ExecuteAsync(database, $"DELETE FROM {Table}");
        Assert.Equal("False", await database.ScalarAsync(
            "SELECT indisvalid FROM pg_index WHERE indexrelid = to_regclass('\"IX_EmailOtpChallenges_Email_Purpose\"')"));

        var ex = await RequestBlockedAsync<PlainContext>(database.ConnectionString, "user@example.com");

        Assert.Equal(EmailOtpSchemaProblem.UnsupportedConfiguration, ex.Problem);
        Assert.Contains("is missing or is not a valid unique B-tree index", ex.Message);
        Assert.Equal("0", await database.ScalarAsync($"SELECT COUNT(*) FROM {Table}"));
    }

    [Fact]
    public async Task A_check_that_times_out_is_transient()
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        await using var app = new App<PlainContext>(database.ConnectionString, null, null, new SlowSchemaCheck());

        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));

        Assert.Equal(EmailOtpSchemaProblem.TransientError, ex.Problem);
        Assert.True(ex.IsTransient);
        // The default strategy, which does not retry, passes a transient error on wrapped.
        Assert.IsAssignableFrom<DbException>(ex.InnerException as DbException ?? ex.InnerException?.InnerException);
        Assert.Equal(0, app.MailCount);
        Assert.Equal("0", await database.ScalarAsync($"SELECT COUNT(*) FROM {Table}"));
    }

    [Fact]
    public async Task A_transient_error_without_a_retrying_strategy_is_transient()
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        var check = new FailingSchemaCheck(failures: int.MaxValue);
        await using var app = new App<PlainContext>(database.ConnectionString, null, null, check);

        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));

        Assert.Equal(EmailOtpSchemaProblem.TransientError, ex.Problem);
        Assert.IsType<TimeoutException>(ex.InnerException?.InnerException);
        Assert.DoesNotContain("simulated", ex.Message);
        Assert.Equal(1, check.Attempts);
        Assert.Equal(0, app.MailCount);
        Assert.Equal("0", await database.ScalarAsync($"SELECT COUNT(*) FROM {Table}"));
    }

    /// <summary>
    /// PostgreSQL stores <c>"Status" IN (0)</c> as <c>("Status" = 0)</c>. With that filter mapped and the index made
    /// from it, codes are issued; any other condition stops the request.
    /// </summary>
    [Theory]
    [InlineData("\"Status\" IN (0)", true)]
    [InlineData("\"Status\" IN (0, 1)", false)]
    [InlineData("\"Status\" = 1", false)]
    [InlineData("\"Status\" = 0 AND \"AttemptCount\" < 5", false)]
    [InlineData("\"AttemptCount\" = 0", false)]
    public async Task With_an_IN_filter_mapped_only_the_active_status_is_accepted(string indexFilter, bool accepted)
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        await ExecuteAsync(database, RecreateIndex(Columns, filter: "WHERE " + indexFilter));
        output.WriteLine($"stored: {await database.ScalarAsync($"SELECT pg_get_expr(indpred, indrelid) FROM pg_index WHERE indexrelid = to_regclass('{Index}')")}");

        if (accepted)
        {
            await using var app = new App<InFilterContext>(database.ConnectionString);
            var code = await app.RequestAsync("user@example.com");
            Assert.True((await app.VerifyAsync("user@example.com", code)).Succeeded);
            return;
        }
        var ex = await RequestBlockedAsync<InFilterContext>(database.ConnectionString, "user@example.com");
        Assert.Equal(EmailOtpSchemaProblem.UnsupportedConfiguration, ex.Problem);
        Assert.Contains("with the mapped filter", ex.Message);
        Assert.Equal("0", await database.ScalarAsync($"SELECT COUNT(*) FROM {Table}"));
    }

    // ---------------------------------------------------------------- codes issued earlier still verify exactly

    /// <summary>
    /// The address the database treats as equal has the active row of the victim's slot, as an earlier version
    /// without this check would have left it. While requests are stopped, that row's code is not accepted for the
    /// victim and nothing is counted on it; codes still work only for their own address, once.
    /// </summary>
    [Theory]
    [InlineData("citext")]
    [InlineData("nondeterministic column")]
    public async Task Codes_issued_before_verify_exactly_while_requests_are_stopped(string change)
    {
        const string victim = "victim@example.com";
        const string other = "VICTIM@example.com"; // equal to the victim's address in both tables
        await using var database = await PostgreSqlDatabase.CreateAsync();
        string ownerCode, otherCode;
        await using (var before = new App<PlainContext>(database.ConnectionString, null, new KeepCase()))
        {
            ownerCode = await before.RequestAsync("owner@example.com");
            otherCode = await before.RequestAsync(other);
        }
        await ChangeAsync(database, change);
        Assert.Equal("1", await database.ScalarAsync($"SELECT COUNT(*) FROM {Table} WHERE \"Email\" = '{victim}'"));
        var otherRow = await RowAsync(database, other);

        await using var app = new App<PlainContext>(database.ConnectionString, null, new KeepCase());
        var blocked = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("new@example.com"));
        Assert.Equal(EmailOtpSchemaProblem.UnsupportedConfiguration, blocked.Problem);

        Assert.Equal(EmailOtpFailureReason.NotFound, (await app.VerifyAsync(victim, otherCode)).FailureReason);
        Assert.Equal(EmailOtpFailureReason.NotFound, (await app.VerifyAsync(victim, "000000")).FailureReason);
        Assert.Equal(otherRow, await RowAsync(database, other));

        Assert.Equal(4, (await app.VerifyAsync("owner@example.com", "wrong")).RemainingAttempts);
        Assert.True((await app.VerifyAsync("owner@example.com", ownerCode)).Succeeded);
        Assert.False((await app.VerifyAsync("owner@example.com", ownerCode)).Succeeded);

        Assert.True((await app.VerifyAsync(other, otherCode)).Succeeded);
        Assert.False((await app.VerifyAsync(other, otherCode)).Succeeded);
    }

    // ---------------------------------------------------------------- permissions and the table EF Core uses

    public static TheoryData<string, EmailOtpSchemaProblem?> Grants() => new()
    {
        { Role.UsageAndTable, null },
        { Role.TableWithoutUsage, EmailOtpSchemaProblem.PermissionDenied },
        { Role.CatalogRevoked, EmailOtpSchemaProblem.PermissionDenied },
    };

    /// <summary>
    /// USAGE on the schema is what makes the catalog values visible; privileges on the table are what EF Core needs
    /// anyway. A permission error stops the request without the server's exception.
    /// </summary>
    [Theory, MemberData(nameof(Grants))]
    public async Task The_check_needs_only_usage_on_the_schema(string grant, EmailOtpSchemaProblem? problem)
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        await using var role = await Role.CreateAsync(database, grant, output);
        await using var app = new App<PlainContext>(role.ConnectionString);

        if (problem is null)
        {
            var code = await app.RequestAsync("user@example.com");
            Assert.True((await app.VerifyAsync("user@example.com", code)).Succeeded);
            return;
        }
        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));
        Assert.Equal(problem, ex.Problem);
        Assert.Null(ex.InnerException);
        AssertNoData(ex, role.ConnectionString, "user@example.com");
        Assert.DoesNotContain("pg_index", ex.Message);
        Assert.Equal(0, app.MailCount);
        Assert.Equal("0", await database.ScalarAsync($"SELECT COUNT(*) FROM {Table}"));
    }

    /// <summary>
    /// Without a schema in the mapping EF Core uses the first table of that name in the search path. A role whose
    /// search path starts with another schema uses, and so the check reads, the table there.
    /// </summary>
    [Fact]
    public async Task A_role_with_another_search_path_checks_the_table_ef_core_uses()
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        await CreateAppTableAsync<AppTableContext>(database);
        await ExecuteAsync(database, Citext + $"ALTER TABLE app.{Table} ALTER COLUMN \"Email\" TYPE citext");

        await using (var role = await Role.CreateAsync(database, Role.SearchPathApp, output))
        await using (var app = new App<PlainContext>(role.ConnectionString))
        {
            var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));
            Assert.Equal(EmailOtpSchemaProblem.UnsupportedConfiguration, ex.Problem);
        }

        await using (var role = await Role.CreateAsync(database, Role.UsageAndTable, output))
        await using (var app = new App<PlainContext>(role.ConnectionString))
            await app.RequestAsync("user@example.com");
        Assert.Equal("1", await database.ScalarAsync($"SELECT COUNT(*) FROM public.{Table}"));
        Assert.Equal("0", await database.ScalarAsync($"SELECT COUNT(*) FROM app.{Table}"));
    }

    /// <summary>With a schema in the mapping, set on the table or as the model's default, the check reads that table only.</summary>
    [Theory]
    [InlineData("table schema", true)]
    [InlineData("table schema", false)]
    [InlineData("default schema", true)]
    [InlineData("default schema", false)]
    public async Task With_a_schema_in_the_mapping_the_check_reads_the_table_ef_core_uses(string mapping, bool appSafe)
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        if (mapping == "table schema")
            await CreateAppTableAsync<AppTableContext>(database);
        else
            await CreateAppTableAsync<AppDefaultSchemaContext>(database);
        var unsafeTable = appSafe ? $"public.{Table}" : $"app.{Table}";
        await ExecuteAsync(database, Citext + $"ALTER TABLE {unsafeTable} ALTER COLUMN \"Email\" TYPE citext");

        Task<string> Request() => mapping == "table schema"
            ? RequestOnceAsync<AppTableContext>(database.ConnectionString)
            : RequestOnceAsync<AppDefaultSchemaContext>(database.ConnectionString);

        if (appSafe)
        {
            await Request();
            Assert.Equal("1", await database.ScalarAsync($"SELECT COUNT(*) FROM app.{Table}"));
        }
        else
        {
            var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(Request);
            Assert.Equal(EmailOtpSchemaProblem.UnsupportedConfiguration, ex.Problem);
            Assert.Contains("app.EmailOtpChallenges", ex.Message);
            Assert.Equal("0", await database.ScalarAsync($"SELECT COUNT(*) FROM app.{Table}"));
        }
        Assert.Equal("0", await database.ScalarAsync($"SELECT COUNT(*) FROM public.{Table}"));
    }

    // ---------------------------------------------------------------- the execution strategy

    [Fact]
    public async Task A_retrying_execution_strategy_retries_the_check()
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        var check = new FailingSchemaCheck(failures: 1);
        await using var app = new App<PlainContext>(database.ConnectionString, Retry, null, check);

        await app.RequestAsync("user@example.com");

        Assert.Equal(2, check.Attempts);
        Assert.Equal(1, app.MailCount);
        Assert.Equal("1", await database.ScalarAsync($"SELECT COUNT(*) FROM {Table}"));
    }

    [Fact]
    public async Task A_check_that_keeps_failing_after_the_retries_is_transient()
    {
        await using var database = await PostgreSqlDatabase.CreateAsync();
        var check = new FailingSchemaCheck(failures: int.MaxValue);
        await using var app = new App<PlainContext>(database.ConnectionString, Retry, null, check);

        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));

        Assert.Equal(EmailOtpSchemaProblem.TransientError, ex.Problem);
        Assert.IsType<RetryLimitExceededException>(ex.InnerException);
        AssertNoData(ex, database.ConnectionString, "user@example.com");
        Assert.DoesNotContain("simulated", ex.Message);
        Assert.Equal(3, check.Attempts);
        Assert.Equal(0, app.MailCount);
        Assert.Equal("0", await database.ScalarAsync($"SELECT COUNT(*) FROM {Table}"));
    }

    private static void Retry(Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.NpgsqlDbContextOptionsBuilder npgsql)
        => npgsql.EnableRetryOnFailure(maxRetryCount: 2, maxRetryDelay: TimeSpan.FromMilliseconds(50), errorCodesToAdd: null);

    // ---------------------------------------------------------------- helpers

    /// <summary>The message names neither the address nor the server, the database or the user, nor the catalog.</summary>
    private static void AssertNoData(EmailOtpSchemaException ex, string connectionString, string email)
    {
        var connection = new NpgsqlConnectionStringBuilder(connectionString);
        Assert.DoesNotContain(email, ex.Message);
        Assert.DoesNotContain(connection.Host!, ex.Message);
        Assert.DoesNotContain(connection.Database!, ex.Message);
        if (connection.Username is { Length: > 3 } user && user != "postgres") // the help link contains "postgresql"
            Assert.DoesNotContain(user, ex.Message);
        Assert.DoesNotContain("denied", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pg_catalog", ex.Message);
    }

    private static async Task<EmailOtpSchemaException> RequestBlockedAsync<TContext>(string connectionString, string email)
        where TContext : DbContext
    {
        await using var app = new App<TContext>(connectionString);
        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync(email));
        Assert.Equal(0, app.MailCount);
        return ex;
    }

    private static async Task<string> RequestOnceAsync<TContext>(string connectionString) where TContext : DbContext
    {
        await using var app = new App<TContext>(connectionString);
        return await app.RequestAsync("user@example.com");
    }

    private static string RecreateIndex(string keys, string unique = "UNIQUE ", string filter = Filter)
        => $"DROP INDEX {Index}; CREATE {unique}INDEX {Index} ON {Table} ({keys}) {filter}";

    private static string AlterEmail(string type) => $"ALTER TABLE {Table} ALTER COLUMN \"Email\" TYPE {type}";

    private static Task ChangeAsync(PostgreSqlDatabase database, string change) => change switch
    {
        "0.2 schema" => Task.CompletedTask,
        "text columns" => ExecuteAsync(database, AlterEmail("text") + ", ALTER COLUMN \"Purpose\" TYPE text"),
        "longer varchar" => ExecuteAsync(database, AlterEmail("varchar(400)")),
        "varchar without a length" => ExecuteAsync(database, AlterEmail("varchar")),
        "varchar domain" => ExecuteAsync(database, "CREATE DOMAIN email_address AS varchar(320); " + AlterEmail("email_address")),
        "domain over a domain" => ExecuteAsync(database,
            "CREATE DOMAIN email_base AS varchar(320); CREATE DOMAIN email_address AS email_base; " + AlterEmail("email_address")),
        "C collation on Email" => ExecuteAsync(database, AlterEmail("varchar(320) COLLATE \"C\"")),
        "text_pattern_ops index" => ExecuteAsync(database, RecreateIndex("\"Email\" text_pattern_ops, \"Purpose\" text_pattern_ops")),
        "varchar_pattern_ops index" => ExecuteAsync(database, RecreateIndex("\"Email\" varchar_pattern_ops, \"Purpose\"")),
        "index with an INCLUDE column" => ExecuteAsync(database, RecreateIndex(Columns + ") INCLUDE (\"Id\"")),
        "citext" => ExecuteAsync(database, Citext + AlterEmail("citext")),
        "citext domain" => ExecuteAsync(database, Citext + "CREATE DOMAIN email_address AS citext; " + AlterEmail("email_address")),
        "character" => ExecuteAsync(database, $"ALTER TABLE {Table} ALTER COLUMN \"Purpose\" TYPE character(64)"),
        "nondeterministic column" => ExecuteAsync(database, CaseInsensitive + AlterEmail("varchar(320) COLLATE case_insensitive")),
        "nondeterministic domain" => ExecuteAsync(database,
            CaseInsensitive + "CREATE DOMAIN email_address AS varchar(320) COLLATE case_insensitive; " + AlterEmail("email_address")),
        "nondeterministic index key" => ExecuteAsync(database,
            CaseInsensitive + RecreateIndex("\"Email\" COLLATE case_insensitive, \"Purpose\"")),
        "shorter varchar" => ExecuteAsync(database, AlterEmail("varchar(100)")),
        // The same comparison as the default, but not a built-in operator class: anything not known is refused.
        "own operator class" => ExecuteAsync(database,
            "CREATE OPERATOR CLASS public.plain_text_ops FOR TYPE text USING btree AS " +
            "OPERATOR 1 <, OPERATOR 2 <=, OPERATOR 3 =, OPERATOR 4 >=, OPERATOR 5 >, FUNCTION 1 bttextcmp(text, text); " +
            RecreateIndex("\"Email\" public.plain_text_ops, \"Purpose\"")),
        "no index" => ExecuteAsync(database, $"DROP INDEX {Index}"),
        "index without filter" => ExecuteAsync(database, RecreateIndex(Columns, filter: "")),
        "other filter" => ExecuteAsync(database, RecreateIndex(Columns, filter: "WHERE \"Status\" = 1")),
        "index not unique" => ExecuteAsync(database, RecreateIndex(Columns, unique: "")),
        "expression index" => ExecuteAsync(database, RecreateIndex("lower(\"Email\"), \"Purpose\"")),
        "three keys" => ExecuteAsync(database, RecreateIndex(Columns + ", \"Id\"")),
        // Another column, named like Status but in lower case: the index does not keep the active rows unique.
        "filter on a lowercase status column" => ExecuteAsync(database,
            $"ALTER TABLE {Table} ADD COLUMN status integer NOT NULL DEFAULT 0; " + RecreateIndex(Columns, filter: "WHERE status = 0")),
        "view" => ExecuteAsync(database,
            $"ALTER TABLE {Table} RENAME TO \"EmailOtpChallengesData\"; CREATE VIEW {Table} AS SELECT * FROM \"EmailOtpChallengesData\""),
        "no table" => ExecuteAsync(database, $"DROP TABLE {Table}"),
        _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
    };

    /// <summary>Creates the table of <typeparamref name="TContext"/>'s mapping in schema app, as its migration would.</summary>
    private static async Task CreateAppTableAsync<TContext>(PostgreSqlDatabase database) where TContext : DbContext
    {
        var options = new DbContextOptionsBuilder<TContext>().UseNpgsql(database.ConnectionString).Options;
        await using var context = (TContext)Activator.CreateInstance(typeof(TContext), options)!;
        await ExecuteAsync(database, context.Database.GenerateCreateScript());
    }

    private static async Task<string> RowAsync(PostgreSqlDatabase database, string email)
        => (await database.ScalarAsync(
            $"SELECT \"Status\" || '|' || \"AttemptCount\" || '|' || encode(\"RowVersion\", 'hex') FROM {Table} " +
            $"WHERE \"Email\"::text COLLATE \"C\" = '{email}' AND \"Status\" = 0"))!;

    private static async Task ExecuteAsync(PostgreSqlDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using (var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 60 })
            await command.ExecuteNonQueryAsync();
        // Npgsql loads the server's types once per connection string; a type created afterwards, such as citext,
        // can be read only after they are loaded again.
        if (sql.Contains("citext", StringComparison.Ordinal))
            await connection.ReloadTypesAsync();
    }

    private sealed class PlainContext(DbContextOptions<PlainContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddEmailOtp();
    }

    private sealed class InFilterContext(DbContextOptions<InFilterContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.AddEmailOtp(o => o.ActiveIndexFilter = "\"Status\" IN (0)");
    }

    private sealed class AppTableContext(DbContextOptions<AppTableContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddEmailOtp();
            modelBuilder.Model.GetEntityTypes().Single().SetSchema("app");
        }
    }

    private sealed class AppDefaultSchemaContext(DbContextOptions<AppDefaultSchemaContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasDefaultSchema("app");
            modelBuilder.AddEmailOtp();
        }
    }

    /// <summary>A normalizer that keeps the case of the address, as an application's own normalizer may.</summary>
    private sealed class KeepCase : IEmailOtpEmailNormalizer
    {
        public string Normalize(string email) => email.Trim();
    }

    /// <summary>The library registered the way an application registers it, each call in its own scope.</summary>
    private sealed class App<TContext> : IAsyncDisposable where TContext : DbContext
    {
        private readonly ServiceProvider _services;
        private readonly ConcurrentQueue<(string Email, string Code)> _sent = new();

        public App(string connectionString)
            : this(connectionString, null, null)
        {
        }

        public App(
            string connectionString,
            Action<Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.NpgsqlDbContextOptionsBuilder>? npgsql,
            IEmailOtpEmailNormalizer? normalizer,
            params IInterceptor[] interceptors)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IEmailOtpSender>(new Sender(_sent));
            if (normalizer is not null)
                services.AddSingleton(normalizer);
            services.AddDbContext<TContext>(o => o.UseNpgsql(connectionString, npgsql).AddInterceptors(interceptors));
            services.AddEmailOtp(o => o.Secret = "integration-test-secret-0123456789").UseEntityFramework<TContext>();
            _services = services.BuildServiceProvider(validateScopes: true);
        }

        public int MailCount => _sent.Count;

        public async Task<string> RequestAsync(string email)
        {
            await using var scope = _services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IEmailOtpService>().RequestAsync(email);
            return _sent.Last(m => m.Email == email).Code;
        }

        public async Task<EmailOtpVerifyResult> VerifyAsync(string email, string code)
        {
            await using var scope = _services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IEmailOtpService>().VerifyAsync(email, code);
        }

        public ValueTask DisposeAsync() => _services.DisposeAsync();

        private sealed class Sender(ConcurrentQueue<(string, string)> sent) : IEmailOtpSender
        {
            public Task SendAsync(string email, string code, string purpose, CancellationToken cancellationToken = default)
            {
                sent.Enqueue((email, code));
                return Task.CompletedTask;
            }
        }
    }

    private static bool IsSchemaCheck(DbCommand command) => command.CommandText.Contains("to_regclass(CASE WHEN", StringComparison.Ordinal);

    /// <summary>Fails the schema check with a timeout the given number of times; counts every attempt.</summary>
    private sealed class FailingSchemaCheck(int failures) : DbCommandInterceptor
    {
        private int _attempts;

        public int Attempts => _attempts;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (IsSchemaCheck(command) && Interlocked.Increment(ref _attempts) <= failures)
                throw new TimeoutException("simulated timeout of the schema check");
            return new(result);
        }
    }

    /// <summary>Makes the schema check wait past a one-second command timeout.</summary>
    private sealed class SlowSchemaCheck : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (IsSchemaCheck(command))
            {
                command.CommandText = "SELECT pg_sleep(5);\n" + command.CommandText;
                command.CommandTimeout = 1;
            }
            return new(result);
        }
    }

    /// <summary>
    /// A login role with only the given permissions in the test database; removed on dispose. Grants and revokes are
    /// made in the test database only (each test has its own), and the role's name is unique, so tests running in
    /// parallel do not affect each other.
    /// </summary>
    private sealed class Role : IAsyncDisposable
    {
        public const string UsageAndTable = "USAGE on the schema and privileges on the table";
        public const string TableWithoutUsage = "privileges on the table without USAGE on the schema";
        public const string CatalogRevoked = "USAGE and table privileges, with SELECT on pg_index revoked from PUBLIC";
        public const string SearchPathApp = "USAGE and table privileges in app and public, search path app first";

        private readonly string _name;
        private readonly PostgreSqlDatabase _database;
        private readonly string _restore;
        private readonly ITestOutputHelper _output;

        private Role(string name, string connectionString, PostgreSqlDatabase database, string restore, ITestOutputHelper output)
            => (_name, ConnectionString, _database, _restore, _output) = (name, connectionString, database, restore, output);

        public string ConnectionString { get; }

        public static async Task<Role> CreateAsync(PostgreSqlDatabase database, string grant, ITestOutputHelper output)
        {
            var name = $"emailotp_it_{Guid.NewGuid():N}";
            var password = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            var admin = Environment.GetEnvironmentVariable(PostgreSqlDatabase.ServerVariable)!;
            await using (var server = new NpgsqlConnection(admin))
            {
                await server.OpenAsync();
                await using var command = new NpgsqlCommand($"CREATE ROLE {name} LOGIN PASSWORD '{password}'", server);
                await command.ExecuteNonQueryAsync();
            }
            var table = $"public.{Table}";
            var privileges = $"GRANT SELECT, INSERT, UPDATE, DELETE ON {table} TO {name}; ";
            // USAGE on public is granted to PUBLIC by default; it is taken away so that a role has it only when granted.
            var (sql, restore) = grant switch
            {
                UsageAndTable => ($"REVOKE USAGE ON SCHEMA public FROM PUBLIC; GRANT USAGE ON SCHEMA public TO {name}; " + privileges, ""),
                TableWithoutUsage => ("REVOKE USAGE ON SCHEMA public FROM PUBLIC; " + privileges, ""),
                CatalogRevoked => ($"GRANT USAGE ON SCHEMA public TO {name}; " + privileges +
                    "REVOKE SELECT ON pg_catalog.pg_index FROM PUBLIC;", "GRANT SELECT ON pg_catalog.pg_index TO PUBLIC;"),
                SearchPathApp => ($"GRANT USAGE ON SCHEMA public, app TO {name}; " + privileges +
                    $"GRANT SELECT, INSERT, UPDATE, DELETE ON app.{Table} TO {name}; " +
                    $"ALTER ROLE {name} IN DATABASE \"{new NpgsqlConnectionStringBuilder(database.ConnectionString).Database}\" " +
                    "SET search_path = app, public;", ""),
                _ => throw new ArgumentOutOfRangeException(nameof(grant)),
            };
            await ExecuteAsync(database, sql);
            var connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString)
            {
                Username = name, Password = password,
            }.ConnectionString;
            return new Role(name, connectionString, database, restore, output);
        }

        /// <summary>
        /// Restores what was revoked, ends the role's sessions, removes its privileges and drops it. A failure is
        /// written to the test output instead of thrown, so it cannot hide the test's own result.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (_restore.Length > 0)
            {
                try
                {
                    await ExecuteAsync(_database, _restore);
                }
                catch (Exception ex)
                {
                    _output.WriteLine($"Restoring the catalog permission failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
            try
            {
                NpgsqlConnection.ClearAllPools();
                await ExecuteAsync(_database,
                    $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE usename = '{_name}'; DROP OWNED BY {_name};");
                var admin = Environment.GetEnvironmentVariable(PostgreSqlDatabase.ServerVariable)!;
                await using var server = new NpgsqlConnection(admin);
                await server.OpenAsync();
                await using var command = new NpgsqlCommand($"DROP ROLE IF EXISTS {_name}", server);
                await command.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                _output.WriteLine($"Cleanup of the test role failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
