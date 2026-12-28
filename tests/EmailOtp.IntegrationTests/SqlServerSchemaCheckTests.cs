using System.Collections.Concurrent;
using System.Data.Common;
using EmailOtp.EntityFramework;
using EmailOtp.IntegrationTests.Compatibility;
using EmailOtp.IntegrationTests.Databases;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace EmailOtp.IntegrationTests;

/// <summary>
/// The schema check before a code is issued on SQL Server, against real databases, through the public API:
/// <list type="bullet">
///   <item>each difference from the expected schema stops the request before anything is saved or mailed;</item>
///   <item>codes issued earlier still verify exactly as before while requests are stopped, in both modes;</item>
///   <item>in the database-collation mode, codes still verify only for the address they were sent to and work once;</item>
///   <item>switching between the modes needs the migration EF Core generates, and the check says so until it is applied;</item>
///   <item>which database permissions the check needs.</item>
/// </list>
/// Uses API added after 0.2.2, so a build against a 0.2.2 or earlier package leaves this file out.
/// </summary>
[Trait("Database", "SqlServer")]
public class SqlServerSchemaCheckTests(ITestOutputHelper output)
{
    private const string Binary = "Latin1_General_100_BIN2";
    private const string Victim = "victim@strasse.com";
    private const string DatabaseEqual = "victim@straße.com"; // equal to Victim in the collations used here

    // ---------------------------------------------------------------- issuing works on the expected schema

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Each_mode_issues_on_its_schema(bool rcsi)
    {
        await using var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(ReadCommittedSnapshot: rcsi));
        await using (var app = new App<BinaryContext>(database.ConnectionString))
            await AssertIssuesAsync(app, "binary@example.com");

        await SetColumnsAsync(database, "DATABASE_DEFAULT");
        await using (var app = new App<DatabaseCollationContext>(database.ConnectionString))
            await AssertIssuesAsync(app, "default@example.com");
    }

    // ---------------------------------------------------------------- each difference stops the request

    public static TheoryData<string, string, EmailOtpSchemaProblem, string> Differences() => new()
    {
        { "binary", "0.2 schema", EmailOtpSchemaProblem.MigrationMissing, "Apply your application's migrations" },
        { "database", "binary columns", EmailOtpSchemaProblem.UnsupportedConfiguration, "SqlServerComparison to Binary" },
        { "database", "Korean_Wansung_CI_AS columns", EmailOtpSchemaProblem.UnsupportedConfiguration, "other than the database collation" },
        { "binary", "Korean_Wansung_CI_AS columns", EmailOtpSchemaProblem.UnsupportedConfiguration, "other than Latin1_General_100_BIN2" },
        { "binary", "Latin1_General_BIN2 columns", EmailOtpSchemaProblem.UnsupportedConfiguration, "other than Latin1_General_100_BIN2" },
        { "binary", "different collations", EmailOtpSchemaProblem.UnsupportedConfiguration, "different collations" },
        { "database", "different collations", EmailOtpSchemaProblem.UnsupportedConfiguration, "different collations" },
        { "binary", "varchar", EmailOtpSchemaProblem.UnsupportedConfiguration, "is not nvarchar(320)" },
        { "binary", "no index", EmailOtpSchemaProblem.UnsupportedConfiguration, "is missing or is not the unique index" },
        { "binary", "index without filter", EmailOtpSchemaProblem.UnsupportedConfiguration, "is missing or is not the unique index" },
        { "binary", "other filter", EmailOtpSchemaProblem.UnsupportedConfiguration, "is missing or is not the unique index" },
        { "binary", "view", EmailOtpSchemaProblem.UnsupportedConfiguration, "it is not a table" },
        { "binary", "disabled index", EmailOtpSchemaProblem.UnsupportedConfiguration, "or it is disabled" },
        { "database", "disabled index", EmailOtpSchemaProblem.UnsupportedConfiguration, "or it is disabled" },
        { "binary", "no table", EmailOtpSchemaProblem.PermissionDenied, "or the table does not exist" },
        { "database", "no table", EmailOtpSchemaProblem.PermissionDenied, "or the table does not exist" },
    };

    [Theory, MemberData(nameof(Differences))]
    public async Task A_difference_stops_the_request_before_anything_is_saved_or_mailed(
        string mode, string change, EmailOtpSchemaProblem problem, string message)
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        if (mode == "database" && change != "binary columns")
            await SetColumnsAsync(database, "DATABASE_DEFAULT");
        await ChangeAsync(database, change);

        var ex = await RequestBlockedAsync(database, mode, "user@example.com");

        Assert.Equal(problem, ex.Problem);
        Assert.False(ex.IsTransient);
        Assert.Contains(message, ex.Message);
        AssertNoData(ex, database.ConnectionString, "user@example.com");
        Assert.Null(ex.InnerException);
        if (change != "no table")
            Assert.Equal("0", await database.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges"));
    }

    /// <summary>
    /// SQL Server stores a filter in its own form; the stored form of <c>[Status] IN (0)</c> is written to the output.
    /// With that filter mapped and the index made from it, codes are issued; any other condition stops the request.
    /// </summary>
    [Theory]
    [InlineData("[Status] IN (0)", true)]
    [InlineData("[Status] IN (0, 1)", false)]
    [InlineData("[Status] = 1", false)]
    [InlineData("[Status] = 0 AND [AttemptCount] < 5", false)]
    [InlineData("[AttemptCount] = 0", false)]
    public async Task With_an_IN_filter_mapped_only_the_active_status_is_accepted(string indexFilter, bool accepted)
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        await ExecuteAsync(database,
            "DROP INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges; " +
            $"CREATE UNIQUE INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges (Email, Purpose) WHERE {indexFilter}");
        output.WriteLine($"filter_definition: {await database.ScalarAsync(
            "SELECT filter_definition FROM sys.indexes WHERE name = N'IX_EmailOtpChallenges_Email_Purpose'")}");

        await using var app = new App<InFilterContext>(database.ConnectionString);
        if (accepted)
        {
            await AssertIssuesAsync(app, "user@example.com");
            return;
        }
        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));
        Assert.Equal(EmailOtpSchemaProblem.UnsupportedConfiguration, ex.Problem);
        Assert.Contains("with the mapped filter", ex.Message);
        Assert.Equal(0, app.MailCount);
        Assert.Equal("0", await database.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges"));
    }

    /// <summary>
    /// SQL Server stores a filter as written. In a case-insensitive database <c>[status]</c> is the Status column and
    /// the index passes; in a case-sensitive one it can be another column, and the index stops the request.
    /// </summary>
    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", true)]
    [InlineData("Latin1_General_100_CS_AS", false)]
    public async Task A_filter_on_status_in_lower_case_follows_the_database_collation(string collation, bool accepted)
    {
        await using var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(Collation: collation));
        // A separate batch: SQL Server resolves the names of a batch before running it.
        if (!accepted)
            await ExecuteAsync(database, "ALTER TABLE EmailOtpChallenges ADD [status] int NOT NULL DEFAULT 0");
        await ExecuteAsync(database,
            "DROP INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges; " +
            "CREATE UNIQUE INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges (Email, Purpose) WHERE [status] = 0");
        output.WriteLine($"{collation}: filter_definition {await database.ScalarAsync(
            "SELECT filter_definition FROM sys.indexes WHERE name = N'IX_EmailOtpChallenges_Email_Purpose'")}");

        await using var app = new App<BinaryContext>(database.ConnectionString);
        if (accepted)
        {
            await AssertIssuesAsync(app, "user@example.com");
            return;
        }
        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));
        Assert.Equal(EmailOtpSchemaProblem.UnsupportedConfiguration, ex.Problem);
        Assert.Contains("with the mapped filter", ex.Message);
        Assert.Equal(0, app.MailCount);
        Assert.Equal("0", await database.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges"));
    }

    [Fact]
    public async Task A_check_that_times_out_is_transient()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        await using var app = new App<BinaryContext>(database.ConnectionString, new SlowSchemaCheck());

        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));

        Assert.Equal(EmailOtpSchemaProblem.TransientError, ex.Problem);
        Assert.True(ex.IsTransient);
        Assert.IsAssignableFrom<DbException>(ex.InnerException);
        Assert.Equal(0, app.MailCount);
        Assert.Equal("0", await database.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges"));
    }

    [Fact]
    public async Task After_the_database_collation_changes_the_database_collation_mode_stops_until_the_columns_follow()
    {
        await using var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(Collation: "SQL_Latin1_General_CP1_CI_AS"));
        await SetColumnsAsync(database, "DATABASE_DEFAULT");
        // SQL Server refuses to change the database collation while the index depends on it, so it goes first; the
        // columns keep the collation they had.
        await ExecuteAsync(database, "DROP INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges");
        await ExecuteAsync(database,
            "DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(DB_NAME()) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; " +
            "ALTER DATABASE ' + QUOTENAME(DB_NAME()) + N' COLLATE Korean_Wansung_CI_AS; " +
            "ALTER DATABASE ' + QUOTENAME(DB_NAME()) + N' SET MULTI_USER;'; EXEC (@sql);");
        // Pooled connections opened before the change cannot be reset afterwards; an application has to reconnect too.
        SqlConnection.ClearAllPools();
        Assert.Equal("Korean_Wansung_CI_AS", await database.ScalarAsync("SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128))"));
        await ExecuteAsync(database,
            "CREATE UNIQUE INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges (Email, Purpose) WHERE Status = 0");
        Assert.Equal("SQL_Latin1_General_CP1_CI_AS", await database.ScalarAsync(
            "SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID(N'EmailOtpChallenges') AND name = N'Email'"));

        var ex = await RequestBlockedAsync(database, "database", "user@example.com");
        Assert.Equal(EmailOtpSchemaProblem.UnsupportedConfiguration, ex.Problem);

        // Recovery: a migration that changes the columns to the current database collation.
        await SetColumnsAsync(database, "DATABASE_DEFAULT");
        await using var app = new App<DatabaseCollationContext>(database.ConnectionString);
        await AssertIssuesAsync(app, "user@example.com");
    }

    // ---------------------------------------------------------------- codes issued earlier still verify exactly

    public static TheoryData<string, string, bool> BlockedStates()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var rcsi in new[] { false, true })
        {
            data.Add("binary", "0.2 schema", rcsi);
            data.Add("binary", "no index", rcsi);
            data.Add("binary", "no permission", rcsi);
            data.Add("database", "binary columns", rcsi);
            data.Add("database", "Korean_Wansung_CI_AS columns", rcsi);
            data.Add("database", "no permission", rcsi);
        }
        return data;
    }

    /// <summary>
    /// While requests are stopped, codes issued before still verify as they did: only for their own address, once, and
    /// a wrong code counts only on the code of the address it was entered for. On the 0.2 schema the address the
    /// database treats as equal has the active row of the victim's slot, as a 0.2.x instance would have left it.
    /// </summary>
    [Theory, MemberData(nameof(BlockedStates))]
    public async Task Codes_issued_before_verify_exactly_while_requests_are_stopped(string mode, string state, bool rcsi)
    {
        await using var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(ReadCommittedSnapshot: rcsi));
        if (mode == "database")
            await SetColumnsAsync(database, "DATABASE_DEFAULT");

        string ownerCode, otherCode;
        await using (var before = mode == "binary"
            ? (IApp)new App<BinaryContext>(database.ConnectionString)
            : new App<DatabaseCollationContext>(database.ConnectionString))
        {
            ownerCode = await before.RequestAsync("owner@example.com");
            otherCode = await before.RequestAsync(DatabaseEqual);
        }
        if (state == "0.2 schema")
            await SetColumnsAsync(database, "DATABASE_DEFAULT");
        else if (state != "no permission")
            await ChangeAsync(database, state);
        var otherRow = await RowAsync(database, DatabaseEqual);

        await using var login = state == "no permission" ? await Login.CreateAsync(database, Login.DenyViewDefinition, output) : null;
        var connection = login?.ConnectionString ?? database.ConnectionString;
        await using var app = mode == "binary"
            ? (IApp)new App<BinaryContext>(connection)
            : new App<DatabaseCollationContext>(connection);

        var blocked = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("new@example.com"));
        output.WriteLine($"{mode} / {state}: requests stopped with {blocked.Problem}");

        // The other address's code is not accepted for the victim, and nothing is counted on it.
        Assert.Equal(EmailOtpFailureReason.NotFound, (await app.VerifyAsync(Victim, otherCode)).FailureReason);
        Assert.Equal(EmailOtpFailureReason.NotFound, (await app.VerifyAsync(Victim, "000000")).FailureReason);
        Assert.Equal(otherRow, await RowAsync(database, DatabaseEqual));

        // The owner's code: a wrong code counts once, the right one works once.
        Assert.Equal(4, (await app.VerifyAsync("owner@example.com", "wrong")).RemainingAttempts);
        Assert.True((await app.VerifyAsync("owner@example.com", ownerCode)).Succeeded);
        Assert.False((await app.VerifyAsync("owner@example.com", ownerCode)).Succeeded);

        // And the other address's code still works for that address, once.
        Assert.True((await app.VerifyAsync(DatabaseEqual, otherCode)).Succeeded);
        Assert.False((await app.VerifyAsync(DatabaseEqual, otherCode)).Succeeded);
    }

    // ---------------------------------------------------------------- the database-collation mode

    /// <summary>
    /// In the database-collation mode, a request for an address the database treats as equal ends the active code of
    /// the other address (the limit of this mode). Nothing else gives way: no code verifies for an address it was not
    /// sent to, a code works once even under parallel attempts, and the attempt limit holds.
    /// </summary>
    [Theory, MemberData(nameof(SqlServerSlotSecurityTests.DatabaseEqualAddresses), MemberType = typeof(SqlServerSlotSecurityTests))]
    public async Task Database_collation_mode_only_ends_the_other_code_and_keeps_every_code_exact(string collation, string sentTo)
    {
        await using var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(Collation: collation));
        await SetColumnsAsync(database, "DATABASE_DEFAULT");
        await using var app = new App<DatabaseCollationContext>(database.ConnectionString);

        var victimCode = await app.RequestAsync(Victim);
        var otherCode = await app.RequestAsync(sentTo);

        // The limit of the mode: the victim's code was ended by the request for the other address.
        Assert.Equal("2", await database.ScalarAsync($"SELECT Status FROM EmailOtpChallenges WHERE Email = N'{Victim}' COLLATE {Binary}"));
        Assert.False((await app.VerifyAsync(Victim, victimCode)).Succeeded);

        // No code verifies for another address, and nothing is counted on the other address's code.
        var otherRow = await RowAsync(database, sentTo);
        Assert.Equal(EmailOtpFailureReason.NotFound, (await app.VerifyAsync(Victim, otherCode)).FailureReason);
        Assert.False((await app.VerifyAsync(sentTo, victimCode)).Succeeded);
        Assert.Equal(1, await AttemptsAsync(database, sentTo)); // only the victim's code entered for sentTo
        Assert.NotEqual(otherRow, await RowAsync(database, sentTo));

        // One use under parallel attempts.
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => app.VerifyAsync(sentTo, otherCode))));
        Assert.Single(results, r => r.Succeeded);
        Assert.False((await app.VerifyAsync(sentTo, otherCode)).Succeeded);

        // The attempt limit.
        var capped = await app.RequestAsync(sentTo);
        for (var remaining = 4; remaining >= 0; remaining--)
            Assert.Equal(remaining, (await app.VerifyAsync(sentTo, "wrong")).RemainingAttempts);
        Assert.False((await app.VerifyAsync(sentTo, capped)).Succeeded);
    }

    // ---------------------------------------------------------------- switching modes

    [Fact]
    public async Task Switching_to_the_binary_mode_needs_the_generated_migration()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        await SetColumnsAsync(database, "DATABASE_DEFAULT");
        await using (var app = new App<DatabaseCollationContext>(database.ConnectionString))
            await AssertIssuesAsync(app, "before@example.com");

        // The migration EF Core generates is the one from the 0.2 mapping.
        var script = CollationMigration.Script(MapDatabaseCollation, CollationMigration.Map03).ToList();
        Assert.Equal(CollationMigration.Script(CollationMigration.Map02, CollationMigration.Map03), script);
        output.WriteLine(string.Join("\n", script));

        Assert.Equal(EmailOtpSchemaProblem.MigrationMissing, (await RequestBlockedAsync(database, "binary", "a@example.com")).Problem);
        await CollationMigration.ApplyAsync(database, MapDatabaseCollation, CollationMigration.Map03);
        await using (var app = new App<BinaryContext>(database.ConnectionString))
            await AssertIssuesAsync(app, "after@example.com");
        Assert.Equal(EmailOtpSchemaProblem.UnsupportedConfiguration, (await RequestBlockedAsync(database, "database", "b@example.com")).Problem);
    }

    [Fact]
    public async Task Switching_to_the_database_collation_mode_needs_the_generated_migration()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        await using (var app = new App<BinaryContext>(database.ConnectionString))
            await AssertIssuesAsync(app, "before@example.com");

        var script = CollationMigration.Script(CollationMigration.Map03, MapDatabaseCollation).ToList();
        Assert.Equal(CollationMigration.Script(CollationMigration.Map03, CollationMigration.Map02), script);
        output.WriteLine(string.Join("\n", script));

        Assert.Equal(EmailOtpSchemaProblem.UnsupportedConfiguration, (await RequestBlockedAsync(database, "database", "a@example.com")).Problem);
        await CollationMigration.ApplyAsync(database, CollationMigration.Map03, MapDatabaseCollation);
        await using (var app = new App<DatabaseCollationContext>(database.ConnectionString))
            await AssertIssuesAsync(app, "after@example.com");
        Assert.Equal(EmailOtpSchemaProblem.MigrationMissing, (await RequestBlockedAsync(database, "binary", "b@example.com")).Problem);
    }

    // ---------------------------------------------------------------- permissions

    public static TheoryData<string, string, EmailOtpSchemaProblem?> Permissions()
    {
        var data = new TheoryData<string, string, EmailOtpSchemaProblem?>();
        foreach (var grant in new[] { Login.TablePermissions, Login.SchemaPermissions, Login.Roles })
        {
            data.Add(grant, "migrated", null);
            // What the user can see and is different still stops the request.
            data.Add(grant, "0.2 schema", EmailOtpSchemaProblem.MigrationMissing);
            data.Add(grant, "Korean_Wansung_CI_AS columns", EmailOtpSchemaProblem.UnsupportedConfiguration);
            data.Add(grant, "index without filter", EmailOtpSchemaProblem.UnsupportedConfiguration);
            data.Add(grant, "varchar", EmailOtpSchemaProblem.UnsupportedConfiguration);
            // The filter text is the one thing such a user cannot read; it is not compared then.
            data.Add(grant, "other filter", null);
        }
        data.Add(Login.ViewDefinition, "migrated", null);
        data.Add(Login.ViewDefinition, "other filter", EmailOtpSchemaProblem.UnsupportedConfiguration);
        data.Add(Login.DenyViewDefinition, "migrated", EmailOtpSchemaProblem.PermissionDenied);
        data.Add(Login.DenyViewDefinition, "0.2 schema", EmailOtpSchemaProblem.PermissionDenied);
        return data;
    }

    /// <summary>
    /// The check reads the table's structure with the application's own user and needs no permission beyond those to
    /// use the table. Without VIEW DEFINITION, SQL Server shows the columns, their collations and the index, but returns
    /// NULL for the text of the index filter.
    /// </summary>
    [Theory, MemberData(nameof(Permissions))]
    public async Task The_check_needs_only_the_permissions_to_use_the_table(string grant, string change, EmailOtpSchemaProblem? problem)
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        if (change != "migrated")
            await ChangeAsync(database, change);
        await using var login = await Login.CreateAsync(database, grant, output);
        await using var app = new App<BinaryContext>(login.ConnectionString);

        if (problem is null)
        {
            await AssertIssuesAsync(app, "user@example.com");
            output.WriteLine($"{grant} / {change}: issued");
        }
        else
        {
            var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));
            Assert.Equal(problem, ex.Problem);
            Assert.Equal(0, app.MailCount);
            output.WriteLine($"{grant} / {change}: {ex.Problem}");
        }
    }

    /// <summary>
    /// Without a schema in the model, EF Core and the check look the table up the same way: first in the user's
    /// default schema, then in dbo.
    /// </summary>
    [Fact]
    public async Task A_user_with_another_default_schema_finds_the_table_in_dbo_as_ef_core_does()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        await ExecuteAsync(database, "EXEC (N'CREATE SCHEMA app')");
        await using var login = await Login.CreateAsync(database, Login.DefaultSchemaApp, output);
        await using var app = new App<BinaryContext>(login.ConnectionString);

        await AssertIssuesAsync(app, "user@example.com");
        Assert.Equal("1", await database.ScalarAsync("SELECT COUNT(*) FROM dbo.EmailOtpChallenges"));
    }

    [Fact]
    public async Task A_table_in_the_users_default_schema_is_the_one_checked_and_used()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        // dbo has the migrated table; app has one as 0.2.x created it.
        await ExecuteAsync(database,
            "EXEC (N'CREATE SCHEMA app'); " +
            "SELECT * INTO app.EmailOtpChallenges FROM dbo.EmailOtpChallenges WHERE 1 = 0; " +
            "ALTER TABLE app.EmailOtpChallenges ALTER COLUMN Email nvarchar(320) COLLATE DATABASE_DEFAULT NOT NULL; " +
            "ALTER TABLE app.EmailOtpChallenges ALTER COLUMN Purpose nvarchar(64) COLLATE DATABASE_DEFAULT NOT NULL; " +
            "CREATE UNIQUE INDEX IX_EmailOtpChallenges_Email_Purpose ON app.EmailOtpChallenges (Email, Purpose) WHERE Status = 0");
        await using var login = await Login.CreateAsync(database, Login.DefaultSchemaApp, output);

        await using (var binary = new App<BinaryContext>(login.ConnectionString))
        {
            var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => binary.RequestAsync("user@example.com"));
            Assert.Equal(EmailOtpSchemaProblem.MigrationMissing, ex.Problem);
        }
        // The database-collation mode matches app's table, and the code is saved there, not in dbo.
        await using (var databaseCollation = new App<DatabaseCollationContext>(login.ConnectionString))
            await AssertIssuesAsync(databaseCollation, "user@example.com");
        Assert.Equal("1", await database.ScalarAsync("SELECT COUNT(*) FROM app.EmailOtpChallenges"));
        Assert.Equal("0", await database.ScalarAsync("SELECT COUNT(*) FROM dbo.EmailOtpChallenges"));
    }

    [Fact]
    public async Task A_permission_error_stops_the_request_without_the_servers_exception()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        await using var login = await Login.CreateAsync(database, Login.DenyCatalog, output);
        await using var app = new App<BinaryContext>(login.ConnectionString);

        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));

        Assert.Equal(EmailOtpSchemaProblem.PermissionDenied, ex.Problem);
        Assert.False(ex.IsTransient);
        Assert.Null(ex.InnerException);
        AssertNoData(ex, login.ConnectionString, "user@example.com");
        Assert.DoesNotContain("indexes", ex.Message); // the object named in the server's error
        Assert.Equal(0, app.MailCount);
        Assert.Equal("0", await database.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges"));
    }

    public static TheoryData<string, bool> ExplicitSchemas() => new()
    {
        { "table schema", false },
        { "table schema", true },
        { "default schema", false },
        { "default schema", true },
    };

    /// <summary>
    /// With a schema in the mapping, the check reads the same table EF Core reads and writes. One of dbo and app has the
    /// migrated table and the other the 0.2 one.
    /// </summary>
    [Theory, MemberData(nameof(ExplicitSchemas))]
    public async Task With_a_schema_in_the_mapping_the_check_reads_the_table_ef_core_uses(string mapping, bool appMigrated)
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        await ExecuteAsync(database,
            "EXEC (N'CREATE SCHEMA app'); " +
            "SELECT * INTO app.EmailOtpChallenges FROM dbo.EmailOtpChallenges WHERE 1 = 0; " +
            "CREATE UNIQUE INDEX IX_EmailOtpChallenges_Email_Purpose ON app.EmailOtpChallenges (Email, Purpose) WHERE Status = 0");
        var old = appMigrated ? "dbo" : "app";
        await ExecuteAsync(database,
            $"DROP INDEX IX_EmailOtpChallenges_Email_Purpose ON {old}.EmailOtpChallenges; " +
            $"ALTER TABLE {old}.EmailOtpChallenges ALTER COLUMN Email nvarchar(320) COLLATE DATABASE_DEFAULT NOT NULL; " +
            $"ALTER TABLE {old}.EmailOtpChallenges ALTER COLUMN Purpose nvarchar(64) COLLATE DATABASE_DEFAULT NOT NULL; " +
            $"CREATE UNIQUE INDEX IX_EmailOtpChallenges_Email_Purpose ON {old}.EmailOtpChallenges (Email, Purpose) WHERE Status = 0");
        await using var app = mapping == "table schema"
            ? (IApp)new App<AppTableContext>(database.ConnectionString)
            : new App<AppDefaultSchemaContext>(database.ConnectionString);

        if (appMigrated)
        {
            await AssertIssuesAsync(app, "user@example.com");
            Assert.Equal("1", await database.ScalarAsync("SELECT COUNT(*) FROM app.EmailOtpChallenges"));
        }
        else
        {
            var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));
            Assert.Equal(EmailOtpSchemaProblem.MigrationMissing, ex.Problem);
            Assert.Contains("app.EmailOtpChallenges", ex.Message);
            Assert.Equal(0, app.MailCount);
            Assert.Equal("0", await database.ScalarAsync("SELECT COUNT(*) FROM app.EmailOtpChallenges"));
        }
        Assert.Equal("0", await database.ScalarAsync("SELECT COUNT(*) FROM dbo.EmailOtpChallenges"));
    }

    // ---------------------------------------------------------------- retrying execution strategy

    [Fact]
    public async Task A_retrying_execution_strategy_retries_the_check()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        var failing = new FailingSchemaCheck(failures: 1);
        await using var app = new App<BinaryContext>(database.ConnectionString, Retry, failing);

        await AssertIssuesAsync(app, "user@example.com");

        // Only the check ran again: one code issued, one mail, one row.
        Assert.Equal(2, failing.Attempts);
        Assert.Equal(1, app.MailCount);
        Assert.Equal("1", await database.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges"));
    }

    [Fact]
    public async Task A_check_that_keeps_failing_after_the_retries_is_transient()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        var failing = new FailingSchemaCheck(failures: int.MaxValue);
        await using var app = new App<BinaryContext>(database.ConnectionString, Retry, failing);

        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));

        Assert.Equal(EmailOtpSchemaProblem.TransientError, ex.Problem);
        Assert.IsType<RetryLimitExceededException>(ex.InnerException);
        AssertNoData(ex, database.ConnectionString, "user@example.com");
        Assert.DoesNotContain("simulated", ex.Message);
        Assert.Equal(3, failing.Attempts);
        Assert.Equal(0, app.MailCount);
        Assert.Equal("0", await database.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges"));
    }

    [Fact]
    public async Task A_transient_error_without_a_retrying_strategy_is_transient()
    {
        await using var database = await SqlServerDatabase.CreateAsync();
        var check = new FailingSchemaCheck(failures: int.MaxValue);
        await using var app = new App<BinaryContext>(database.ConnectionString, check);

        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync("user@example.com"));

        Assert.Equal(EmailOtpSchemaProblem.TransientError, ex.Problem);
        Assert.IsType<TimeoutException>(ex.InnerException?.InnerException);
        Assert.DoesNotContain("simulated", ex.Message);
        Assert.Equal(1, check.Attempts);
        Assert.Equal(0, app.MailCount);
        Assert.Equal("0", await database.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges"));
    }

    private static void Retry(SqlServerDbContextOptionsBuilder sql)
        => sql.EnableRetryOnFailure(maxRetryCount: 2, maxRetryDelay: TimeSpan.FromMilliseconds(50), errorNumbersToAdd: null);

    // ---------------------------------------------------------------- helpers

    /// <summary>The message names neither the address nor the server, the database or the login.</summary>
    private static void AssertNoData(EmailOtpSchemaException ex, string connectionString, string email)
    {
        var connection = new SqlConnectionStringBuilder(connectionString);
        Assert.DoesNotContain(email, ex.Message);
        Assert.DoesNotContain(connection.DataSource, ex.Message);
        if (connection.InitialCatalog.Length > 0)
            Assert.DoesNotContain(connection.InitialCatalog, ex.Message);
        if (connection.UserID.Length > 3) // not "sa", which ordinary words contain
            Assert.DoesNotContain(connection.UserID, ex.Message);
        Assert.DoesNotContain("denied", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static void MapDatabaseCollation(ModelBuilder b)
        => b.AddEmailOtp(o => o.SqlServerComparison = EmailOtpSqlServerComparison.DatabaseCollation);

    private static async Task AssertIssuesAsync(IApp app, string email)
    {
        var code = await app.RequestAsync(email);
        Assert.True((await app.VerifyAsync(email, code)).Succeeded);
    }

    private static async Task<EmailOtpSchemaException> RequestBlockedAsync(SqlServerDatabase database, string mode, string email)
    {
        await using var app = mode == "binary"
            ? (IApp)new App<BinaryContext>(database.ConnectionString)
            : new App<DatabaseCollationContext>(database.ConnectionString);
        var ex = await Assert.ThrowsAsync<EmailOtpSchemaException>(() => app.RequestAsync(email));
        Assert.Equal(0, app.MailCount);
        return ex;
    }

    /// <summary>Changes Email and Purpose to <paramref name="collation"/> (or DATABASE_DEFAULT), keeping the index.</summary>
    private static Task SetColumnsAsync(SqlServerDatabase database, string collation, string? purposeCollation = null)
        => ExecuteAsync(database,
            "DROP INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges; " +
            $"ALTER TABLE EmailOtpChallenges ALTER COLUMN Email nvarchar(320) COLLATE {collation} NOT NULL; " +
            $"ALTER TABLE EmailOtpChallenges ALTER COLUMN Purpose nvarchar(64) COLLATE {purposeCollation ?? collation} NOT NULL; " +
            "CREATE UNIQUE INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges (Email, Purpose) WHERE Status = 0");

    private static Task ChangeAsync(SqlServerDatabase database, string change) => change switch
    {
        "0.2 schema" => SetColumnsAsync(database, "DATABASE_DEFAULT"),
        "binary columns" => SetColumnsAsync(database, Binary),
        "Korean_Wansung_CI_AS columns" => SetColumnsAsync(database, "Korean_Wansung_CI_AS"),
        "Latin1_General_BIN2 columns" => SetColumnsAsync(database, "Latin1_General_BIN2"),
        "different collations" => SetColumnsAsync(database, Binary, "DATABASE_DEFAULT"),
        "varchar" => ExecuteAsync(database,
            "DROP INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges; " +
            $"ALTER TABLE EmailOtpChallenges ALTER COLUMN Email varchar(320) COLLATE {Binary} NOT NULL; " +
            "CREATE UNIQUE INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges (Email, Purpose) WHERE Status = 0"),
        "no index" => ExecuteAsync(database, "DROP INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges"),
        "index without filter" => ExecuteAsync(database,
            "DROP INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges; " +
            "CREATE INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges (Email, Purpose)"),
        "other filter" => ExecuteAsync(database,
            "DROP INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges; " +
            "CREATE UNIQUE INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges (Email, Purpose) WHERE Status = 1"),
        "view" => ExecuteAsync(database,
            "EXEC sp_rename N'EmailOtpChallenges', N'EmailOtpChallengesData'; " +
            "EXEC (N'CREATE VIEW EmailOtpChallenges AS SELECT * FROM EmailOtpChallengesData');"),
        "no table" => ExecuteAsync(database, "DROP TABLE EmailOtpChallenges"),
        // A disabled index stays in the catalog, unique and filtered, but no longer enforces uniqueness.
        "disabled index" => ExecuteAsync(database, "ALTER INDEX IX_EmailOtpChallenges_Email_Purpose ON EmailOtpChallenges DISABLE"),
        _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
    };

    private static async Task<string> RowAsync(SqlServerDatabase database, string email)
        => (await database.ScalarAsync(
            "SELECT CONCAT(Status, '|', AttemptCount, '|', CONVERT(varchar(max), RowVersion, 2)) FROM EmailOtpChallenges " +
            $"WHERE Email = N'{email}' COLLATE {Binary} AND Status = 0"))!;

    private static async Task<int> AttemptsAsync(SqlServerDatabase database, string email)
        => int.Parse((await database.ScalarAsync(
            $"SELECT AttemptCount FROM EmailOtpChallenges WHERE Email = N'{email}' COLLATE {Binary} AND Status = 0"))!);

    private static async Task ExecuteAsync(SqlServerDatabase database, string sql)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        await command.ExecuteNonQueryAsync();
    }

    private sealed class BinaryContext(DbContextOptions<BinaryContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddEmailOtp();
    }

    private sealed class InFilterContext(DbContextOptions<InFilterContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.AddEmailOtp(o => o.ActiveIndexFilter = "[Status] IN (0)");
    }

    /// <summary>The table's schema set after AddEmailOtp, as <c>ToTable("EmailOtpChallenges", "app")</c> sets it.</summary>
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

    private sealed class DatabaseCollationContext(DbContextOptions<DatabaseCollationContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => MapDatabaseCollation(modelBuilder);
    }

    private interface IApp : IAsyncDisposable
    {
        int MailCount { get; }

        Task<string> RequestAsync(string email);

        Task<EmailOtpVerifyResult> VerifyAsync(string email, string code);
    }

    /// <summary>The library registered the way an application registers it, each call in its own scope.</summary>
    private sealed class App<TContext> : IApp where TContext : DbContext
    {
        private readonly ServiceProvider _services;
        private readonly ConcurrentQueue<(string Email, string Code)> _sent = new();

        public App(string connectionString, params IInterceptor[] interceptors)
            : this(connectionString, null, interceptors)
        {
        }

        public App(string connectionString, Action<SqlServerDbContextOptionsBuilder>? sqlServer, params IInterceptor[] interceptors)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IEmailOtpSender>(new Sender(_sent));
            services.AddDbContext<TContext>(o => o.UseSqlServer(connectionString, sqlServer).AddInterceptors(interceptors));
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

    /// <summary>Fails the schema check with a timeout the given number of times; counts every attempt.</summary>
    private sealed class FailingSchemaCheck(int failures) : DbCommandInterceptor
    {
        private int _attempts;

        public int Attempts => _attempts;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("DECLARE @id int = OBJECT_ID(", StringComparison.Ordinal)
                && Interlocked.Increment(ref _attempts) <= failures)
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
            if (command.CommandText.Contains("DECLARE @id int = OBJECT_ID(", StringComparison.Ordinal))
            {
                command.CommandText = "WAITFOR DELAY '00:00:05';\n" + command.CommandText;
                command.CommandTimeout = 1;
            }
            return new(result);
        }
    }

    /// <summary>A login and database user with only the given permissions; removed on dispose.</summary>
    private sealed class Login : IAsyncDisposable
    {
        public const string TablePermissions = "SELECT, INSERT, UPDATE, DELETE on the table";
        public const string Roles = "db_datareader and db_datawriter";
        public const string SchemaPermissions = "SELECT, INSERT, UPDATE, DELETE on the schema";
        public const string ViewDefinition = "table permissions and VIEW DEFINITION on the table";
        public const string DenyViewDefinition = "table permissions with VIEW DEFINITION denied";
        public const string DefaultSchemaApp = "table permissions and default schema app";
        public const string DenyCatalog = "table permissions with SELECT on sys.indexes denied";

        private readonly string _name;
        private readonly string _database;
        private readonly ITestOutputHelper _output;

        private Login(string name, string connectionString, string database, ITestOutputHelper output)
            => (_name, ConnectionString, _database, _output) = (name, connectionString, database, output);

        public string ConnectionString { get; }

        public static async Task<Login> CreateAsync(SqlServerDatabase database, string grant, ITestOutputHelper output)
        {
            var name = $"emailotp_it_{Guid.NewGuid():N}";
            var password = "Aa1!" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            var admin = Environment.GetEnvironmentVariable(SqlServerDatabase.ServerVariable)!;
            await using (var connection = new SqlConnection(admin))
            {
                await connection.OpenAsync();
                await using var command = new SqlCommand(
                    $"CREATE LOGIN [{name}] WITH PASSWORD = N'{password}', CHECK_POLICY = OFF", connection);
                await command.ExecuteNonQueryAsync();
            }
            var table = "OBJECT::dbo.EmailOtpChallenges";
            var user = grant == DefaultSchemaApp
                ? $"CREATE USER [{name}] FOR LOGIN [{name}] WITH DEFAULT_SCHEMA = app; "
                : $"CREATE USER [{name}] FOR LOGIN [{name}]; ";
            await ExecuteAsync(database, user + grant switch
            {
                DefaultSchemaApp => $"GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::dbo TO [{name}]; " +
                    $"IF SCHEMA_ID(N'app') IS NOT NULL GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::app TO [{name}];",
                DenyCatalog => $"GRANT SELECT, INSERT, UPDATE, DELETE ON {table} TO [{name}]; DENY SELECT ON sys.indexes TO [{name}];",
                TablePermissions => $"GRANT SELECT, INSERT, UPDATE, DELETE ON {table} TO [{name}];",
                Roles => $"ALTER ROLE db_datareader ADD MEMBER [{name}]; ALTER ROLE db_datawriter ADD MEMBER [{name}];",
                SchemaPermissions => $"GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::dbo TO [{name}];",
                ViewDefinition => $"GRANT SELECT, INSERT, UPDATE, DELETE, VIEW DEFINITION ON {table} TO [{name}];",
                DenyViewDefinition => $"GRANT SELECT, INSERT, UPDATE, DELETE ON {table} TO [{name}]; DENY VIEW DEFINITION ON {table} TO [{name}];",
                _ => throw new ArgumentOutOfRangeException(nameof(grant)),
            });
            var connectionString = new SqlConnectionStringBuilder(database.ConnectionString)
            {
                UserID = name, Password = password, IntegratedSecurity = false,
            }.ConnectionString;
            return new Login(name, connectionString, database.ConnectionString, output);
        }

        /// <summary>
        /// Ends the login's sessions, waits until SQL Server no longer lists them, then drops the user and the login.
        /// EF Core may have pooled connections under another form of the connection string, so all pools are cleared
        /// first, and the drop is retried while SQL Server still reports the login as logged in (error 15434). A
        /// failure here is written to the test output instead of thrown, so it cannot hide the test's own result; the
        /// server is disposable.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            try
            {
                SqlConnection.ClearAllPools();
                var admin = Environment.GetEnvironmentVariable(SqlServerDatabase.ServerVariable)!;
                await using var server = new SqlConnection(admin);
                await server.OpenAsync();
                var deadline = DateTime.UtcNow.AddSeconds(30);
                for (var attempt = 1; ; attempt++)
                {
                    var sessions = await ScalarAsync(server,
                        $"DECLARE @s int; DECLARE c CURSOR LOCAL FOR SELECT session_id FROM sys.dm_exec_sessions WHERE login_name = N'{_name}'; " +
                        "OPEN c; FETCH NEXT FROM c INTO @s; WHILE @@FETCH_STATUS = 0 BEGIN EXEC (N'KILL ' + @s); FETCH NEXT FROM c INTO @s; END; " +
                        $"SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE login_name = N'{_name}'");
                    if (sessions == 0)
                    {
                        try
                        {
                            await using (var database = new SqlConnection(_database))
                            {
                                await database.OpenAsync();
                                await ScalarAsync(database, $"IF USER_ID(N'{_name}') IS NOT NULL DROP USER [{_name}]; SELECT 0");
                            }
                            await ScalarAsync(server, $"IF SUSER_ID(N'{_name}') IS NOT NULL DROP LOGIN [{_name}]; SELECT 0");
                            return;
                        }
                        catch (SqlException ex) when (ex.Number == 15434 && DateTime.UtcNow < deadline)
                        {
                        }
                    }
                    if (DateTime.UtcNow >= deadline)
                        throw new TimeoutException($"{sessions} session(s) of the test login remained after {attempt} attempts.");
                    await Task.Delay(100);
                }
            }
            catch (Exception ex)
            {
                _output.WriteLine($"Cleanup of the test login failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static async Task<int> ScalarAsync(SqlConnection connection, string sql)
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 30 };
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }
    }
}
