using System.Data.Common;
using System.Runtime.CompilerServices;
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
/// <list type="bullet">
///   <item>schema-*: a difference means existing applications need a migration. Do not re-record to make it pass.</item>
///   <item>commands-*: may change with the store. Re-record from the current source and review the diff.</item>
/// </list>
/// To record, run these tests with EMAILOTP_RECORD_BASELINE=1; the original files came from a build with
/// -p:TestPublishedVersion=0.2.0.
/// </summary>
internal static class Baseline
{
    private const string Folder = "Baseline-0.2.0";

    public static void Check(string name, string actual, [CallerFilePath] string source = "")
    {
        actual = actual.ReplaceLineEndings("\n").TrimEnd() + "\n";
        if (Environment.GetEnvironmentVariable("EMAILOTP_RECORD_BASELINE") == "1")
        {
            var folder = Path.Combine(Path.GetDirectoryName(source)!, Folder);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, name), actual);
            return;
        }
        var expected = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Compatibility", Folder, name));
        Assert.Equal(expected.ReplaceLineEndings("\n"), actual);
    }
}

/// <summary>
/// Built from the model alone; no server is needed. Every way of adding the mapping must give the recorded schema:
/// the positional overload as 0.2.x applications call it, and the options overload. On PostgreSQL the 0.2.x schema
/// was made with an explicit filter; the filter chosen automatically must give the same schema.
/// </summary>
public class SchemaBaselineTests
{
    private const string PostgreSqlFilter = "\"Status\" = 0";

    [Theory]
    [InlineData("sqlite", "positional")]
    [InlineData("sqlite", "options-null")]
    [InlineData("sqlite", "options-empty")]
    [InlineData("sqlserver", "positional")]
    [InlineData("sqlserver", "options-null")]
    [InlineData("sqlserver", "options-empty")]
    [InlineData("postgresql", "positional-filter")]
    [InlineData("postgresql", "options-filter")]
    [InlineData("postgresql", "positional")]
    [InlineData("postgresql", "options-null")]
    public void Model_and_schema_match_0_2_0(string provider, string mapping)
    {
        Action<ModelBuilder> map = mapping switch
        {
            "positional" => b => b.AddEmailOtp(),
            "positional-filter" => b => b.AddEmailOtp(activeIndexFilter: PostgreSqlFilter),
            "options-null" => b => b.AddEmailOtp(configure: null),
            "options-empty" => b => b.AddEmailOtp(_ => { }),
            "options-filter" => b => b.AddEmailOtp(o => o.ActiveIndexFilter = PostgreSqlFilter),
            _ => throw new ArgumentOutOfRangeException(nameof(mapping)),
        };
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
        Baseline.Check($"schema-{provider}.txt", text.ToString());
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

        // EF Core writes slightly different SQL in each major version.
        Baseline.Check($"commands-{provider}-ef{typeof(DbContext).Assembly.GetName().Version!.Major}.txt", recorder.ToString());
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
