using System.Data;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace EmailOtp.EntityFramework;

/// <summary>
/// Finds a transaction the caller opened around a store call. Every provider: a transaction EF Core knows
/// (<c>BeginTransaction</c>, <c>UseTransaction</c>), one enlisted through EF Core (<c>EnlistTransaction</c>) and an
/// ambient <see cref="System.Transactions.TransactionScope"/>.
/// <list type="bullet">
/// <item>SQL Server: also any transaction open on the connection, however it was opened (on the connection, in SQL or
/// by enlisting the connection), by asking the server for <c>@@TRANCOUNT</c> on the connection EF Core uses, inside the
/// execution strategy, and refuses a connection with IMPLICIT_TRANSACTIONS on. One round trip per store call. Not
/// checked with distributed (DTC) transactions, which .NET supports only on Windows.</item>
/// <item>SQLite: also a transaction open on an open connection, however it was opened, by asking SQLite whether the
/// connection is in autocommit mode. No round trip.</item>
/// <item>PostgreSQL and other providers: only the transactions EF Core knows about. A transaction opened on the
/// connection, in SQL, or by enlisting the connection without EF Core is not seen.</item>
/// </list>
/// A check that cannot be made (the query fails, or the SQLite API is not found) throws, so the store call does not run.
/// Nothing is cached: every store call checks again.
/// </summary>
internal static class CallerTransactionCheck
{
    internal const string Refusal = "EmailOtp must not be called inside a transaction you opened";

    private const string SqliteProvider = "Microsoft.EntityFrameworkCore.Sqlite";

    public static async Task EnsureNoneAsync(DbContext db, CancellationToken cancellationToken)
    {
        if (db.GetService<IDbContextTransactionManager>() is not ITransactionEnlistmentManager enlistment)
            throw new InvalidOperationException(
                "EmailOtp could not check whether it is called inside a transaction: the provider's connection does " +
                "not report enlisted transactions. Nothing was done.");
        if (db.Database.CurrentTransaction is not null
            || enlistment.EnlistedTransaction is not null
            || System.Transactions.Transaction.Current is not null)
            throw Refused();

        if (string.Equals(db.Database.ProviderName, SqlServerSchemaCheck.ProviderName, StringComparison.Ordinal))
        {
            var count = await db.Database.CreateExecutionStrategy().ExecuteAsync(
                db, static (_, db, ct) => TranCountAsync(db, ct), null, cancellationToken);
            if (count != 0)
                throw Refused();
        }
        else if (string.Equals(db.Database.ProviderName, SqliteProvider, StringComparison.Ordinal))
        {
            // A closed connection holds no transaction of the caller's: EF Core opens it for each command.
            var connection = db.Database.GetDbConnection();
            if (connection.State == ConnectionState.Open && !SqliteAutocommit(connection))
                throw Refused();
        }
    }

    /// <summary>
    /// The open transactions on the connection, or -1 when IMPLICIT_TRANSACTIONS is on: then the store's own writes
    /// would open a transaction that the caller ends.
    /// </summary>
    private const string TranCountSql = "SELECT CASE WHEN @@OPTIONS & 2 = 2 THEN -1 ELSE @@TRANCOUNT END";

    private static async Task<int> TranCountAsync(DbContext db, CancellationToken cancellationToken)
    {
        var command = db.GetService<IRelationalCommandBuilderFactory>().Create().Append(TranCountSql).Build();
        var value = await command.ExecuteScalarAsync(
            new RelationalCommandParameterObject(
                db.GetService<IRelationalConnection>(), null, null, db,
                db.GetService<IRelationalCommandDiagnosticsLogger>()),
            cancellationToken);
        return value is int count
            ? count
            : throw new InvalidOperationException(
                "EmailOtp could not check whether it is called inside a transaction: @@TRANCOUNT returned " +
                $"{value?.GetType().Name ?? "null"}. Nothing was done.");
    }

    private static bool SqliteAutocommit(System.Data.Common.DbConnection connection)
    {
        // Reflection, as for BEGIN IMMEDIATE, so the store does not depend on Microsoft.Data.Sqlite.
        var handle = connection.GetType().GetProperty("Handle", BindingFlags.Public | BindingFlags.Instance)?.GetValue(connection);
        var getAutocommit = handle is null
            ? null
            : Type.GetType("SQLitePCL.raw, SQLitePCLRaw.core")?.GetMethod(
                "sqlite3_get_autocommit", BindingFlags.Public | BindingFlags.Static, [handle.GetType()]);
        if (getAutocommit is null)
            throw new InvalidOperationException(
                "EmailOtp could not check whether it is called inside a transaction: the SQLite connection handle or " +
                "sqlite3_get_autocommit was not found. Nothing was done.");
        return (int)getAutocommit.Invoke(null, [handle])! != 0;
    }

    private static InvalidOperationException Refused() => new(
        Refusal + " (on the DbContext, on its connection, in SQL, by enlisting the connection, or a TransactionScope). " +
        "Call RequestAsync, VerifyAsync and the IEmailOtpIssuer methods outside it; see the usage guide.");
}
