using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace EmailOtp.IntegrationTests.Databases;

public sealed class PostgreSqlDatabase : TestDatabase
{
    /// <summary>Environment variable with the server's connection string (no database name). The login must be
    /// allowed to create databases.</summary>
    public const string ServerVariable = "EMAILOTP_TEST_POSTGRESQL";

    private readonly string _admin;
    private readonly string _name;

    private PostgreSqlDatabase(string admin, string name)
    {
        (_admin, _name) = (admin, name);
        ConnectionString = new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
    }

    public string ConnectionString { get; }

    protected override string ActiveIndexFilter => "\"Status\" = 0";

    public static async Task<PostgreSqlDatabase> CreateAsync()
    {
        var admin = RequireServer(ServerVariable);
        var name = $"emailotp_it_{Guid.NewGuid():N}";
        await ExecuteAsync(admin, $"CREATE DATABASE {name}");
        var database = new PostgreSqlDatabase(admin, name);
        try
        {
            await database.CreateSchemaAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    public override void Configure(DbContextOptionsBuilder builder) => builder.UseNpgsql(ConnectionString);

    public override async ValueTask DisposeAsync()
    {
        await using (var connection = new NpgsqlConnection(ConnectionString))
            NpgsqlConnection.ClearPool(connection);
        await ExecuteAsync(_admin, $"DROP DATABASE {_name} WITH (FORCE)");
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
