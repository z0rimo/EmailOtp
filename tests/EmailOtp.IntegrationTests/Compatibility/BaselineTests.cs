using System.Data.Common;
using System.Reflection;
using System.Text;
using EmailOtp.EntityFramework;
using EmailOtp.IntegrationTests.Databases;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace EmailOtp.IntegrationTests.Compatibility;

/// <summary>
/// Compares the EF model, the schema and the SQL commands with files recorded from the published 0.2.0 package.
/// On SQL Server, 0.3.0 changed the schema on purpose; its schema is compared with Baseline-0.3.0, and
/// <c>SqlServerCollationMigrationTests</c> checks the migration between the two. The commands of SQL Server and
/// PostgreSQL are compared with Baseline-0.3.0, because 0.3.0 checks the schema there before each code is issued.
/// <list type="bullet">
///   <item>schema-*: a difference means existing applications need a migration. Do not re-record to make it pass.</item>
///   <item>commands-*: may change with the store. Re-record from the current source and review the diff.</item>
/// </list>
/// To record, run these tests with EMAILOTP_RECORD_BASELINE=1; the original files came from a build with
/// -p:TestPublishedVersion=0.2.0. To record from a 0.2.x package now, also pass -p:TestPackageBaseline=true.
/// </summary>
internal static class Baseline
{
    public const string Folder = "Baseline-0.2.0";

    /// <summary>Schema changed on SQL Server: Email and Purpose use a binary collation. Commands changed on SQL Server and PostgreSQL.</summary>
    public const string Folder030 = "Baseline-0.3.0";

    public static void Check(string name, string actual, string folderName = Folder)
    {
        actual = actual.ReplaceLineEndings("\n").TrimEnd() + "\n";
        if (Environment.GetEnvironmentVariable("EMAILOTP_RECORD_BASELINE") == "1")
        {
            var folder = Path.Combine(SourceFolder(), folderName);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, name), actual);
            return;
        }
        var expected = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Compatibility", folderName, name));
        Assert.Equal(expected.ReplaceLineEndings("\n"), actual);
    }

    // The Compatibility folder of the test project, set at build time. [CallerFilePath] is not used: a
    // deterministic build (ContinuousIntegrationBuild) maps source paths to /_/.
    private static string SourceFolder()
        => typeof(Baseline).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "BaselineSourceFolder").Value!;
}

/// <summary>
/// Built from the model alone; no server is needed. The mapping is added the way 0.2.x applications add it; on
/// PostgreSQL the 0.2.x schema was made with an explicit filter. Other ways of adding it are in
/// <c>ModelOptionsBaselineTests</c>, which a build against a 0.2.2 or earlier package leaves out. SQLite and
/// PostgreSQL still match 0.2.0; SQL Server matches 0.3.0, or 0.2.0 for a 0.2.2 or earlier package.
/// </summary>
public class SchemaBaselineTests
{
    internal const string PostgreSqlFilter = "\"Status\" = 0";

    [Theory]
    [InlineData("sqlite")]
    [InlineData("sqlserver")]
    [InlineData("postgresql")]
    public void Model_and_schema_match_the_baseline(string provider)
        => Check(provider, b => b.AddEmailOtp(activeIndexFilter: provider == "postgresql" ? PostgreSqlFilter : null));

    /// <summary>The baseline of the library under test for <paramref name="provider"/>.</summary>
    internal static string FolderFor(string provider)
#if PACKAGE_BASELINE
        => Baseline.Folder;
#else
        => provider == "sqlserver" ? Baseline.Folder030 : Baseline.Folder;
#endif

    /// <summary>Builds the model with <paramref name="map"/> and compares it with the recorded schema.</summary>
    internal static void Check(string provider, Action<ModelBuilder> map) => Check(provider, map, FolderFor(provider));

    internal static void Check(string provider, Action<ModelBuilder> map, string folder)
    {
        var builder = new DbContextOptionsBuilder<MappingDbContext>();
        _ = provider switch
        {
            "sqlite" => builder.UseSqlite("Data Source=unused"),
            "sqlserver" => builder.UseSqlServer("Server=unused"),
            _ => builder.UseNpgsql("Host=unused"),
        };
        builder.ReplaceService<IModelCacheKeyFactory, MappingDbContext.KeyFactory>();
        using var context = new MappingDbContext(builder.Options, map);
        var model = context.GetService<IDesignTimeModel>().Model;

        var text = new StringBuilder();
        foreach (var entity in model.GetEntityTypes())
        {
            // The entity name is stored in every application's migration snapshot.
            text.AppendLine($"entity {entity.Name}");
            foreach (var p in entity.GetProperties().OrderBy(p => p.Name, StringComparer.Ordinal))
                text.AppendLine(
                    $"  {p.Name}: {p.ClrType.Name} -> {p.GetColumnName()} {p.GetColumnType()}, nullable={p.IsNullable}, " +
                    $"max={p.GetMaxLength()}, token={p.IsConcurrencyToken}, generated={p.ValueGenerated}, collation={p.GetCollation()}");
        }
        text.AppendLine().Append(context.Database.GenerateCreateScript());
        Baseline.Check($"schema-{provider}.txt", text.ToString(), folder);
    }

    private sealed class MappingDbContext(DbContextOptions<MappingDbContext> options, Action<ModelBuilder> map)
        : DbContext(options)
    {
        private readonly object _key = new();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => map(modelBuilder);

        // Each instance builds its own model, so each case is checked with its own mapping.
        public sealed class KeyFactory : IModelCacheKeyFactory
        {
            public object Create(DbContext context, bool designTime) => (((MappingDbContext)context)._key, designTime);
        }
    }
}

public abstract class CommandBaselineTests(string provider)
{
    protected abstract Task<TestDatabase> CreateDatabaseAsync();

    [Fact]
    public async Task Commands_match_0_2_0()
    {
        await using var database = await CreateDatabaseAsync();
        var recorder = new Recorder();
        await using var app = database.CreateApp(o => o.CodeLength = 12, b => b.AddInterceptors(recorder));

        recorder.Step("first request");
        await app.RequestCodeAsync("user@example.com");
        recorder.Step("replacing request");
        var code = await app.RequestCodeAsync("user@example.com");
        recorder.Step("request with failed delivery");
        app.Outbox.FailDelivery = true;
        await Assert.ThrowsAsync<IOException>(() => app.RequestCodeAsync("user@example.com"));
        recorder.Step("wrong code");
        await app.VerifyAsync("user@example.com", "wrong");
        recorder.Step("correct code");
        Assert.True((await app.VerifyAsync("user@example.com", code)).Succeeded);
        recorder.Step("purge");
        Assert.Equal(3, await app.PurgeExpiredAsync(DateTimeOffset.UtcNow.AddDays(1)));

        // EF Core writes slightly different SQL in each major version. From 0.3.0 SQL Server and PostgreSQL also read
        // the table's structure before each code is issued.
#if PACKAGE_BASELINE
        var folder = Baseline.Folder;
#else
        var folder = provider is "sqlserver" or "postgresql" ? Baseline.Folder030 : Baseline.Folder;
#endif
        Baseline.Check($"commands-{provider}-ef{typeof(DbContext).Assembly.GetName().Version!.Major}.txt", recorder.ToString(), folder);
    }

    private sealed class Recorder : DbCommandInterceptor
    {
        private readonly StringBuilder _log = new();

        public void Step(string name) => _log.AppendLine($"## {name}");

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _log.AppendLine(command.CommandText.Trim()).AppendLine();
            return new(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _log.AppendLine(command.CommandText.Trim()).AppendLine();
            return new(result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            _log.AppendLine(command.CommandText.Trim()).AppendLine();
            return new(result);
        }

        public override string ToString() => _log.ToString();
    }
}

[Trait("Database", "SQLite")]
public sealed class SqliteCommandBaselineTests() : CommandBaselineTests("sqlite")
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqliteDatabase.CreateAsync();
}

[Trait("Database", "SqlServer")]
public sealed class SqlServerCommandBaselineTests() : CommandBaselineTests("sqlserver")
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await SqlServerDatabase.CreateAsync();
}

[Trait("Database", "PostgreSQL")]
public sealed class PostgreSqlCommandBaselineTests() : CommandBaselineTests("postgresql")
{
    protected override async Task<TestDatabase> CreateDatabaseAsync() => await PostgreSqlDatabase.CreateAsync();
}
