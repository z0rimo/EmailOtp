using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace EmailOtp.IntegrationTests.Databases;

/// <param name="ReadCommittedSnapshot">READ_COMMITTED_SNAPSHOT. SQL Server's default is off.</param>
/// <param name="Collation">Database collation; null keeps the server default.</param>
/// <param name="Language">Session language (e.g. "Korean"); null keeps the login default.</param>
/// <param name="Provider">Extra provider options, e.g. a retrying execution strategy.</param>
public sealed record SqlServerSettings(
    bool ReadCommittedSnapshot = false,
    string? Collation = null,
    string? Language = null,
    Action<SqlServerDbContextOptionsBuilder>? Provider = null);

public sealed class SqlServerDatabase : TestDatabase
{
    /// <summary>Environment variable with the server's connection string (no database name). The login must be
    /// allowed to create databases.</summary>
    public const string ServerVariable = "EMAILOTP_TEST_SQLSERVER";

    private readonly string _admin;
    private readonly string _name;
    private readonly SqlServerSettings _settings;

    private SqlServerDatabase(string admin, string name, SqlServerSettings settings)
    {
        (_admin, _name, _settings) = (admin, name, settings);
        var builder = new SqlConnectionStringBuilder(admin) { InitialCatalog = name };
        if (settings.Language is not null)
            builder.CurrentLanguage = settings.Language;
        ConnectionString = builder.ConnectionString;
    }

    public string ConnectionString { get; }

    public static async Task<SqlServerDatabase> CreateAsync(SqlServerSettings? settings = null)
    {
        settings ??= new SqlServerSettings();
        if (settings.Collation is { } collation && !collation.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new ArgumentException($"Not a collation name: {collation}", nameof(settings));

        var admin = RequireServer(ServerVariable);
        var name = $"emailotp_it_{Guid.NewGuid():N}";
        await ExecuteAsync(admin, $"CREATE DATABASE [{name}]" + (settings.Collation is null ? "" : $" COLLATE {settings.Collation}"));
        var database = new SqlServerDatabase(admin, name, settings);
        try
        {
            await ExecuteAsync(admin, $"ALTER DATABASE [{name}] SET READ_COMMITTED_SNAPSHOT {(settings.ReadCommittedSnapshot ? "ON" : "OFF")} WITH ROLLBACK IMMEDIATE");
            await database.CreateSchemaAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public override void Configure(DbContextOptionsBuilder builder)
        => builder.UseSqlServer(ConnectionString, _settings.Provider);

    public override async ValueTask DisposeAsync()
    {
        await using (var connection = new SqlConnection(ConnectionString))
            SqlConnection.ClearPool(connection);
        await DropAsync(_admin, _name);
    }

    /// <summary>Server errors that mean "busy, try again": a database lock could not be placed (5061) or timed out
    /// (1222), the database is still in use (3702, 5070), or a deadlock (1205).</summary>
    private static readonly HashSet<int> BusyErrors = [5061, 1222, 3702, 5070, 1205];

    /// <summary>
    /// Drops a test database. While other tests create and drop databases on the same server, the server can report
    /// it busy; that is retried a few times with a growing pause. A database that is already gone counts as dropped.
    /// If it still fails, the error says that only the cleanup failed, so it can be told apart from a test failure.
    /// </summary>
    internal static async Task DropAsync(string admin, string name)
    {
        const int attempts = 5;
        var sql = $"IF DB_ID(N'{name}') IS NOT NULL BEGIN " +
                  $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END";
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await ExecuteAsync(admin, sql);
                return;
            }
            catch (SqlException e) when (e.Errors.Cast<SqlError>().Any(x => BusyErrors.Contains(x.Number)))
            {
                if (attempt == attempts)
                    throw new InvalidOperationException(
                        $"Cleanup only: could not drop test database {name} after {attempts} attempts; " +
                        "the test had already finished.", e);
                await Task.Delay(TimeSpan.FromSeconds(attempt));
            }
        }
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        await command.ExecuteNonQueryAsync();
    }
}
