using EmailOtp.EntityFramework;
using EmailOtp.IntegrationTests.Databases;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace EmailOtp.IntegrationTests.Compatibility;

/// <summary>
/// The SQL Server migration from the 0.2 schema to the 0.3 schema, where Email and Purpose use a binary collation.
/// The SQL is the one EF Core generates for an application's migration, as <c>dotnet ef migrations add</c> would.
/// Built from the model alone; no server is needed. A build against a 0.2.2 or earlier package (TestPackageBaseline)
/// leaves this file out.
/// </summary>
public class SqlServerCollationMigrationTests
{
    private const string BinaryCollation = "Latin1_General_100_BIN2";

    [Fact]
    public void The_mapping_without_the_collation_is_the_0_2_schema()
        => SchemaBaselineTests.Check("sqlserver", CollationMigration.Map02, Baseline.Folder);

    [Fact]
    public void The_migration_changes_only_the_collation_of_email_and_purpose()
    {
        var operations = CollationMigration.Operations(CollationMigration.Map02, CollationMigration.Map03);

        Assert.Equal(["Email", "Purpose"], operations.Select(o => Assert.IsType<AlterColumnOperation>(o).Name).Order());
        foreach (var column in operations.Cast<AlterColumnOperation>())
        {
            Assert.Equal(BinaryCollation, column.Collation);
            Assert.Null(column.OldColumn.Collation);
            Assert.Equal(column.OldColumn.ColumnType, column.ColumnType);
            Assert.Equal(column.OldColumn.MaxLength, column.MaxLength);
            Assert.Equal(column.OldColumn.IsNullable, column.IsNullable);
            Assert.Equal(column.OldColumn.ClrType, column.ClrType);
        }
    }

    [Fact]
    public void The_generated_SQL_matches_the_recording()
    {
        // The index on (Email, Purpose) is dropped and created again around each column change, with its filter.
        var sql = string.Join("\n", CollationMigration.Script(CollationMigration.Map02, CollationMigration.Map03));
        Assert.Contains("DROP INDEX [IX_EmailOtpChallenges_Email_Purpose]", sql);
        Assert.Contains(
            "CREATE UNIQUE INDEX [IX_EmailOtpChallenges_Email_Purpose] ON [EmailOtpChallenges] ([Email], [Purpose]) WHERE [Status] = 0;",
            sql);

        // EF Core writes slightly different SQL in each major version.
        Baseline.Check($"migration-sqlserver-ef{typeof(DbContext).Assembly.GetName().Version!.Major}.txt", sql, Baseline.Folder030);
    }
}

/// <summary>Applies the generated migration to a real SQL Server database.</summary>
[Trait("Database", "SqlServer")]
public class SqlServerCollationMigrationServerTests
{
    private const string Victim = "victim@strasse.com";
    private const string DatabaseEqual = "victim@straße.com"; // equal to Victim in each collation below

    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS")]
    [InlineData("Korean_Wansung_CI_AS")]
    [InlineData("Korean_100_CI_AS")]
    [InlineData("Latin1_General_100_CI_AS_SC_UTF8")]
    public async Task Migrating_a_0_2_database_keeps_its_rows_and_separates_database_equal_addresses(string collation)
    {
        await using var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(Collation: collation));
        await CollationMigration.ApplyAsync(database, CollationMigration.Map03, CollationMigration.Map02);
        Assert.Equal([collation, collation], await ColumnCollationsAsync(database));

        await InsertAsync(database, Victim, "Login", status: 0);
        await InsertAsync(database, Victim, "Login", status: 2);
        await InsertAsync(database, DatabaseEqual, "Login", status: 3);
        await InsertAsync(database, "other@example.com", "LOGIN", status: 0);
        var before = await RowsAsync(database);

        await CollationMigration.ApplyAsync(database, CollationMigration.Map02, CollationMigration.Map03);

        Assert.Equal(["Latin1_General_100_BIN2", "Latin1_General_100_BIN2"], await ColumnCollationsAsync(database));
        Assert.Equal("1 ([Status]=(0))", await ActiveIndexAsync(database));
        Assert.Equal(before, await RowsAsync(database));

        // Each address now has its own slot: the request for the other one leaves the victim's code active.
        await using var app = database.CreateApp();
        var victimCode = await app.RequestCodeAsync(Victim);
        var otherCode = await app.RequestCodeAsync(DatabaseEqual);
        Assert.Equal("2", await database.ScalarAsync("SELECT COUNT(*) FROM EmailOtpChallenges WHERE Status = 0 AND Purpose = N'login'"));
        Assert.True((await app.VerifyAsync(Victim, victimCode)).Succeeded);
        Assert.True((await app.VerifyAsync(DatabaseEqual, otherCode)).Succeeded);
    }

    [Fact]
    public async Task Rolling_back_fails_while_two_active_codes_differ_only_in_case_and_keeps_the_data()
    {
        await using var database = await SqlServerDatabase.CreateAsync(new SqlServerSettings(Collation: "SQL_Latin1_General_CP1_CI_AS"));
        await InsertAsync(database, "user@example.com", "Login", status: 0);
        await InsertAsync(database, "user@example.com", "login", status: 0);
        var before = await RowsAsync(database);

        await Assert.ThrowsAsync<SqlException>(
            () => CollationMigration.ApplyAsync(database, CollationMigration.Map03, CollationMigration.Map02));

        Assert.Equal(["Latin1_General_100_BIN2", "Latin1_General_100_BIN2"], await ColumnCollationsAsync(database));
        Assert.Equal("1 ([Status]=(0))", await ActiveIndexAsync(database));
        Assert.Equal(before, await RowsAsync(database));
    }

    private static async Task InsertAsync(SqlServerDatabase database, string email, string purpose, int status)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "INSERT INTO EmailOtpChallenges (Id, Email, Purpose, CodeHash, ExpiresAt, CreatedAt, UpdatedAt, AttemptCount, Status, RowVersion) " +
            "VALUES (NEWID(), @email, @purpose, CRYPT_GEN_RANDOM(32), @ticks, @ticks, @ticks, 1, @status, CRYPT_GEN_RANDOM(16))",
            connection);
        command.Parameters.AddWithValue("@email", email);
        command.Parameters.AddWithValue("@purpose", purpose);
        command.Parameters.AddWithValue("@ticks", DateTimeOffset.UtcNow.AddMinutes(10).UtcTicks);
        command.Parameters.AddWithValue("@status", status);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every column of every row, as text, in a fixed order.</summary>
    private static async Task<List<string>> RowsAsync(SqlServerDatabase database)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT Id, Email, Purpose, CodeHash, ExpiresAt, CreatedAt, UpdatedAt, AttemptCount, Status, RowVersion " +
            "FROM EmailOtpChallenges ORDER BY Id", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i) switch
            {
                byte[] bytes => Convert.ToHexString(bytes),
                var value => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
            })));
        return rows;
    }

    private static async Task<string[]> ColumnCollationsAsync(SqlServerDatabase database)
        => [
            (await database.ScalarAsync("SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID(N'EmailOtpChallenges') AND name = N'Email'"))!,
            (await database.ScalarAsync("SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID(N'EmailOtpChallenges') AND name = N'Purpose'"))!,
        ];

    private static Task<string?> ActiveIndexAsync(SqlServerDatabase database)
        => database.ScalarAsync(
            "SELECT CONCAT(CAST(is_unique AS int), ' ', filter_definition) FROM sys.indexes " +
            "WHERE object_id = OBJECT_ID(N'EmailOtpChallenges') AND name = N'IX_EmailOtpChallenges_Email_Purpose'");
}

/// <summary>The 0.2 and 0.3 mappings, and the migration EF Core generates between them.</summary>
internal static class CollationMigration
{
    /// <summary>The 0.3 mapping.</summary>
    public static void Map03(ModelBuilder modelBuilder) => modelBuilder.AddEmailOtp();

    /// <summary>The 0.2 mapping: the same without the collation.</summary>
    public static void Map02(ModelBuilder modelBuilder)
    {
        modelBuilder.AddEmailOtp();
        foreach (var entity in modelBuilder.Model.GetEntityTypes().ToList())
        {
            modelBuilder.Entity(entity.Name).Property("Email").UseCollation(null);
            modelBuilder.Entity(entity.Name).Property("Purpose").UseCollation(null);
        }
    }

    public static IReadOnlyList<MigrationOperation> Operations(Action<ModelBuilder> from, Action<ModelBuilder> to)
    {
        using var source = Context(from, "Server=unused");
        using var target = Context(to, "Server=unused");
        return target.GetService<IMigrationsModelDiffer>().GetDifferences(
            source.GetService<IDesignTimeModel>().Model.GetRelationalModel(),
            target.GetService<IDesignTimeModel>().Model.GetRelationalModel());
    }

    public static IEnumerable<string> Script(Action<ModelBuilder> from, Action<ModelBuilder> to)
    {
        using var target = Context(to, "Server=unused");
        return target.GetService<IMigrationsSqlGenerator>()
            .Generate(Operations(from, to), target.GetService<IDesignTimeModel>().Model)
            .Select(c => c.CommandText.ReplaceLineEndings("\n").Trim())
            .ToList();
    }

    /// <summary>Runs the migration in one transaction, as <c>Database.Migrate</c> does on SQL Server.</summary>
    public static async Task ApplyAsync(SqlServerDatabase database, Action<ModelBuilder> from, Action<ModelBuilder> to)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        foreach (var sql in Script(from, to))
        {
            await using var command = new SqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    private static MappingContext Context(Action<ModelBuilder> map, string connectionString)
    {
        var builder = new DbContextOptionsBuilder<MappingContext>().UseSqlServer(connectionString);
        builder.ReplaceService<IModelCacheKeyFactory, MappingContext.KeyFactory>();
        return new MappingContext(builder.Options, map);
    }

    private sealed class MappingContext(DbContextOptions<MappingContext> options, Action<ModelBuilder> map) : DbContext(options)
    {
        private readonly object _key = new();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => map(modelBuilder);

        // Each instance builds its own model.
        public sealed class KeyFactory : IModelCacheKeyFactory
        {
            public object Create(DbContext context, bool designTime) => (((MappingContext)context)._key, designTime);
        }
    }
}
