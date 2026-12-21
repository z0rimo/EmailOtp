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
        await ExecuteAsync(_admin, $"ALTER DATABASE [{_name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_name}]");
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        await command.ExecuteNonQueryAsync();
    }
}
