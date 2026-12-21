using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EmailOtp.IntegrationTests.Databases;

/// <summary>A temporary SQLite file; every context opens its own connection.</summary>
public sealed class SqliteDatabase : TestDatabase
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"emailotp-it-{Guid.NewGuid():N}.db");

    private SqliteDatabase() { }

    public string ConnectionString => new SqliteConnectionStringBuilder { DataSource = _path }.ConnectionString;

    public static async Task<SqliteDatabase> CreateAsync()
    {
        var database = new SqliteDatabase();
        await database.CreateSchemaAsync();
        return database;
    }

    public override void Configure(DbContextOptionsBuilder builder) => builder.UseSqlite(ConnectionString);

    public override ValueTask DisposeAsync()
    {
        using (var connection = new SqliteConnection(ConnectionString))
            SqliteConnection.ClearPool(connection);
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Delete(_path + suffix);
        return ValueTask.CompletedTask;
    }
}
