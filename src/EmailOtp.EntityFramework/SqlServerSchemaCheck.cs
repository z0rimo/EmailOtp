using System.Data.Common;
using EmailOtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace EmailOtp.EntityFramework;

/// <summary>
/// Before a code is issued on SQL Server, checks that the table has the structure the mapping expects: Email and
/// Purpose as <c>nvarchar</c> of the mapped length, with the collation of the chosen
/// <see cref="EmailOtpSqlServerComparison"/>, and the filtered unique index on (Email, Purpose). A table that differs
/// stops the request with <see cref="EmailOtpSchemaException"/> before anything is saved or mailed. So does a check
/// that fails with a permission error (<see cref="EmailOtpSchemaProblem.PermissionDenied"/>) or a transient error
/// (<see cref="EmailOtpSchemaProblem.TransientError"/>); any other error of the check, and cancellation, propagate
/// unchanged, and nothing is saved or mailed then either. The columns and the database collation must be readable,
/// or the request stops with <see cref="EmailOtpSchemaProblem.PermissionDenied"/>. The text of the index filter is
/// the one thing a user without <c>VIEW DEFINITION</c> on the table cannot read (SQL Server returns <c>NULL</c> for
/// it); it is then not compared, and the index must still be unique, filtered, enabled and on (Email, Purpose).
/// The 0.3.0 migration does not change the filter. It runs on every request, with the application's own database
/// user, inside the context's execution strategy; nothing is cached, so a migration takes effect with the next request.
/// </summary>
internal static class SqlServerSchemaCheck
{
    internal const string ProviderName = "Microsoft.EntityFrameworkCore.SqlServer";

    private const string HelpLink = "https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-sql-server";

    // One batch, read with the application's connection. Values are parameters; QUOTENAME builds the object name.
    // Without a schema in the model, EF Core writes a one-part name, which SQL Server looks up in the user's default
    // schema and then in dbo; OBJECT_ID with a one-part name does the same.
    private const string Sql = """
        DECLARE @id int = OBJECT_ID(CASE WHEN @schema IS NULL THEN QUOTENAME(@table)
            ELSE QUOTENAME(@schema) + N'.' + QUOTENAME(@table) END);
        SELECT o.type, CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128))
        FROM sys.objects o WHERE o.object_id = @id;
        SELECT c.name, t.name, c.max_length, c.collation_name
        FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
        WHERE c.object_id = @id AND c.name IN (@email, @purpose);
        SELECT i.is_unique, i.has_filter, i.filter_definition, c.name, ic.key_ordinal, i.is_disabled, i.is_hypothetical
        FROM sys.indexes i
        LEFT JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
        LEFT JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE i.object_id = @id AND i.name = @index
        ORDER BY ic.key_ordinal;
        """;

    /// <summary>Server errors that mean the user may not read the structure.</summary>
    private static readonly HashSet<int> PermissionErrors = [229, 230, 262, 297, 300];

    /// <summary>
    /// Server and client errors after which the same check may work: timeout (-2), deadlock (1205), lock timeout
    /// (1222), broken or refused connections, and the Azure SQL Database errors for a database that is moving or busy.
    /// </summary>
    private static readonly HashSet<int> TransientErrors =
        [-2, 20, 53, 64, 121, 233, 1205, 1222, 10053, 10054, 10060, 10928, 10929, 40143, 40197, 40501, 40613, 49918, 49919, 49920];

    public static async Task EnsureAsync(DbContext db, CancellationToken cancellationToken)
    {
        if (!string.Equals(db.Database.ProviderName, ProviderName, StringComparison.Ordinal))
            return;

        // The runtime model drops collations and index filters; the design-time model has them, built from
        // OnModelCreating even when the application uses a compiled model.
        var expected = Expected.From(db.GetService<IDesignTimeModel>().Model);
        Found found;
        try
        {
            // Inside the execution strategy, like the store's other commands: a retrying strategy retries transient
            // errors of the check too, and inside a strategy the caller already runs, the check runs once.
            found = await db.Database.CreateExecutionStrategy().ExecuteAsync(
                (db, expected), static (_, state, ct) => ReadAsync(state.db, state.expected, ct), null, cancellationToken);
        }
        catch (Exception ex) when (Number(ex) is { } number && PermissionErrors.Contains(number))
        {
            // Only TransientError carries the server's exception.
            throw Unreadable(expected.Table);
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            throw new EmailOtpSchemaException(
                EmailOtpSchemaProblem.TransientError,
                $"No code was issued: the structure of table {expected.Table} could not be checked this time. " +
                "Retry the request.",
                ex);
        }

        var problem = Compare(expected, found);
        if (problem is not null)
            throw problem;
    }

    /// <summary>What the model says the table must look like. <c>Table</c> is the name shown in messages, with its schema if the model sets one.</summary>
    internal sealed record Expected(
        string Table, string TableName, string? Schema, string Email, string Purpose, int EmailLength, int PurposeLength,
        string Index, string? Filter, EmailOtpSqlServerComparison? Comparison, string? ModelProblem,
        string? ActiveCondition = null)
    {
        public static Expected From(IModel model)
        {
            var entity = model.FindEntityType(typeof(EmailOtpChallenge))
                ?? throw new InvalidOperationException(
                    "The DbContext has no EmailOtp mapping. Call modelBuilder.AddEmailOtp() in OnModelCreating.");
            var tableName = entity.GetTableName()!;
            var schema = entity.GetSchema();
            var table = StoreObjectIdentifier.Table(tableName, schema);
            var email = entity.FindProperty(nameof(EmailOtpChallenge.Email))!;
            var purpose = entity.FindProperty(nameof(EmailOtpChallenge.Purpose))!;
            var index = entity.GetIndexes().SingleOrDefault(i =>
                i.IsUnique && i.Properties.Select(p => p.Name).SequenceEqual([email.Name, purpose.Name]));

            var (comparison, modelProblem) = index is null
                ? (null, "the mapping has no unique index on Email and Purpose; it was changed after AddEmailOtp")
                : ComparisonOf(entity, email, purpose);
            return new Expected(
                schema is null ? tableName : $"{schema}.{tableName}", tableName, schema,
                email.GetColumnName(table)!, purpose.GetColumnName(table)!,
                email.GetMaxLength() ?? EmailOtpSchema.EmailColumnLength,
                purpose.GetMaxLength() ?? EmailOtpSchema.PurposeColumnLength,
                index?.GetDatabaseName(table) ?? "", index?.GetFilter(), comparison, modelProblem,
                ActiveConditionOf(entity, table));
        }

        /// <summary>
        /// The mode follows from the mapping that <c>AddEmailOtp</c> made: the binary collation on both columns, or no
        /// collation and the annotation of the database-collation mode. A mapping changed in any other way is not one
        /// of the modes.
        /// </summary>
        private static (EmailOtpSqlServerComparison?, string?) ComparisonOf(IEntityType entity, IProperty email, IProperty purpose)
        {
            var annotation = entity.FindAnnotation(EmailOtpChallengeConfiguration.SqlServerComparisonAnnotation)?.Value;
            var (emailCollation, purposeCollation) = (email.GetCollation(), purpose.GetCollation());
            if (annotation is null
                && emailCollation == EmailOtpChallengeConfiguration.SqlServerBinaryCollation
                && purposeCollation == EmailOtpChallengeConfiguration.SqlServerBinaryCollation)
                return (EmailOtpSqlServerComparison.Binary, null);
            if (annotation is EmailOtpChallengeConfiguration.DatabaseCollationAnnotationValue
                && emailCollation is null && purposeCollation is null)
                return (EmailOtpSqlServerComparison.DatabaseCollation, null);
            return (null,
                "the mapping of the Email and Purpose columns was changed after AddEmailOtp. Choose the comparison " +
                "with EmailOtpModelOptions.SqlServerComparison instead of setting a collation or the " +
                $"{EmailOtpChallengeConfiguration.SqlServerComparisonAnnotation} annotation yourself");
        }
    }

    internal sealed record Column(string Name, string Type, int MaxLength, string? Collation);

    internal sealed record Found(
        string? ObjectType, string? DatabaseCollation, IReadOnlyList<Column> Columns,
        bool IndexFound, bool IsUnique, bool HasFilter, string? Filter, IReadOnlyList<string> IndexKeys,
        bool IsDisabled = false, bool IsHypothetical = false);

    /// <summary>
    /// Runs the query as EF Core runs its own commands: on the context's connection and transaction, with its command
    /// timeout, logging and interceptors.
    /// </summary>
    private static async Task<Found> ReadAsync(DbContext db, Expected expected, CancellationToken cancellationToken)
    {
        var text = db.GetService<IRelationalTypeMappingSource>().FindMapping(typeof(string))!;
        var builder = db.GetService<IRelationalCommandBuilderFactory>().Create().Append(Sql);
        var values = new Dictionary<string, object?>
        {
            ["schema"] = expected.Schema,
            ["table"] = expected.TableName,
            ["email"] = expected.Email,
            ["purpose"] = expected.Purpose,
            ["index"] = expected.Index,
        };
        foreach (var name in values.Keys)
            builder.AddParameter(name, "@" + name, text, nullable: true);

        await using var result = await builder.Build().ExecuteReaderAsync(
            new RelationalCommandParameterObject(
                db.GetService<IRelationalConnection>(), values, null, db,
                db.GetService<IRelationalCommandDiagnosticsLogger>()),
            cancellationToken);
        var reader = result.DbDataReader;

        string? objectType = null, databaseCollation = null;
        if (await reader.ReadAsync(cancellationToken))
            (objectType, databaseCollation) = (reader.GetString(0).Trim(), NullableString(reader, 1));

        await reader.NextResultAsync(cancellationToken);
        var columns = new List<Column>();
        while (await reader.ReadAsync(cancellationToken))
            columns.Add(new Column(reader.GetString(0), reader.GetString(1), reader.GetInt16(2), NullableString(reader, 3)));

        await reader.NextResultAsync(cancellationToken);
        var (indexFound, unique, hasFilter, filter, keys) = (false, false, false, (string?)null, new List<string>());
        var (disabled, hypothetical) = (false, false);
        while (await reader.ReadAsync(cancellationToken))
        {
            (indexFound, unique, hasFilter, filter) = (true, reader.GetBoolean(0), reader.GetBoolean(1), NullableString(reader, 2));
            (disabled, hypothetical) = (reader.GetBoolean(5), reader.GetBoolean(6));
            if (!reader.IsDBNull(3))
                keys.Add(reader.GetString(3));
        }
        return new Found(objectType, databaseCollation, columns, indexFound, unique, hasFilter, filter, keys, disabled, hypothetical);
    }

    /// <summary>The problem with <paramref name="found"/>, or <see langword="null"/> if it is what the model expects.</summary>
    internal static EmailOtpSchemaException? Compare(Expected expected, Found found)
    {
        var table = expected.Table;
        if (found.ObjectType is null || found.Columns.Count == 0)
            return Unreadable(table);
        if (found.ObjectType != "U")
            return Unsupported(table, "it is not a table (for example a view or a synonym)");
        if (expected.ModelProblem is { } modelProblem)
            return Unsupported(table, modelProblem);

        // SQL Server matches names with the database collation, and stores a filter as it was written: in a database
        // that tells names apart by case, [status] can be another column than [Status].
        var names = NameComparison(found.DatabaseCollation);
        bool SameName(string found, string expected) => string.Equals(found, expected, names);
        var email = found.Columns.FirstOrDefault(c => SameName(c.Name, expected.Email));
        var purpose = found.Columns.FirstOrDefault(c => SameName(c.Name, expected.Purpose));
        // A column that is not listed may only be hidden (permissions granted on single columns): not assumed missing.
        if (email is null || purpose is null)
            return Unreadable(table);
        foreach (var (column, length) in new[] { (email, expected.EmailLength), (purpose, expected.PurposeLength) })
            if (column.Type != "nvarchar" || column.MaxLength != 2 * length)
                return Unsupported(table, $"the column {column.Name} is not nvarchar({length})");

        // The collations decide the result: if one cannot be read, nothing about them is assumed.
        if (email.Collation is null || purpose.Collation is null || found.DatabaseCollation is null)
            return Unreadable(table);

        // Without VIEW DEFINITION the filter text reads as NULL while has_filter is still 1: only the text is skipped.
        var filterReadable = found.Filter is not null;
        // A disabled index does not enforce uniqueness; a hypothetical one does not exist.
        if (!found.IndexFound || !found.IsUnique || !found.HasFilter || found.IsDisabled || found.IsHypothetical
            || found.IndexKeys.Count != 2 || !SameName(found.IndexKeys[0], expected.Email) || !SameName(found.IndexKeys[1], expected.Purpose)
            || (filterReadable && !FilterMatches(found.Filter!, expected.Filter, expected.ActiveCondition, names)))
            return Unsupported(table,
                $"the index {expected.Index} is missing or is not the unique index on ({expected.Email}, {expected.Purpose}) " +
                "with the mapped filter, or it is disabled");

        var binary = EmailOtpChallengeConfiguration.SqlServerBinaryCollation;
        var (emailCollation, purposeCollation) = (email.Collation, purpose.Collation);
        if (emailCollation != purposeCollation)
            return Unsupported(table, "the Email and Purpose columns use different collations");
        var collation = emailCollation;

        if (expected.Comparison == EmailOtpSqlServerComparison.Binary)
        {
            if (collation == binary)
                return null;
            if (collation == found.DatabaseCollation)
                return new EmailOtpSchemaException(
                    EmailOtpSchemaProblem.MigrationMissing,
                    $"No code was issued: the Email and Purpose columns of table {table} still have the database " +
                    $"collation, as in 0.2.x. Apply your application's migrations, which change them to {binary}. " +
                    $"See {HelpLink}.");
            return Unsupported(table, $"the Email and Purpose columns use a collation other than {binary}");
        }

        // Database-collation mode.
        if (collation == found.DatabaseCollation)
            return null;
        if (collation == binary)
            return Unsupported(table,
                $"the Email and Purpose columns already use {binary}, but the mapping expects the database collation. " +
                "Set EmailOtpModelOptions.SqlServerComparison to Binary");
        return Unsupported(table,
            "the Email and Purpose columns use a collation other than the database collation (for example after the " +
            "database collation was changed)");
    }

    private static EmailOtpSchemaException Unreadable(string table)
        => new(
            EmailOtpSchemaProblem.PermissionDenied,
            $"No code was issued: the structure of table {table} could not be read. The database user may lack " +
            $"permission to see it, or the table does not exist. See {HelpLink}.");

    /// <summary>
    /// How names compare in a database with <paramref name="collation"/>: ignoring case only for a case-insensitive
    /// collation (<c>_CI</c>, not binary). Turkish and Azeri collations are compared exactly too, since they do not
    /// treat <c>i</c> and <c>I</c> as the same letter; so is a collation that could not be read. A contained database
    /// (<c>CONTAINMENT = PARTIAL</c>) resolves names with a fixed case-insensitive catalog collation instead; with a
    /// case-sensitive database collation the comparison here is then stricter than SQL Server's, which only stops requests.
    /// </summary>
    internal static StringComparison NameComparison(string? collation)
    {
        if (collation is null || collation.StartsWith("Turkish", StringComparison.OrdinalIgnoreCase)
            || collation.StartsWith("Azeri", StringComparison.OrdinalIgnoreCase))
            return StringComparison.Ordinal;
        var parts = collation.Split('_');
        return parts.Contains("CI") && !parts.Any(p => p is "BIN" or "BIN2")
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
    }

    private static EmailOtpSchemaException Unsupported(string table, string reason)
        => new(
            EmailOtpSchemaProblem.UnsupportedConfiguration,
            $"No code was issued: table {table} does not have the structure the mapping expects: {reason}. See {HelpLink}.");

    /// <summary>
    /// Whether the filter the database stored for the index is the mapped one, or exactly <paramref name="activeCondition"/>
    /// (Status equal to the active value): the only rows the index must keep unique are the active ones. The database
    /// stores a filter in its own form (SQL Server writes <c>[Status] IN (0)</c> as <c>([Status]=(0))</c>, PostgreSQL
    /// <c>"Status" IN (0)</c> as <c>("Status" = 0)</c>), so a mapped filter written another way is accepted when the
    /// stored form is that condition and nothing else. Both comparisons ignore quoting, brackets, parentheses and spaces,
    /// and compare the rest with <paramref name="names"/>: PostgreSQL tells quoted names apart by case, so
    /// <c>status</c> is another column than <c>"Status"</c>; SQL Server matches names as its collation does.
    /// </summary>
    internal static bool FilterMatches(string stored, string? mapped, string? activeCondition, StringComparison names)
        => (mapped is not null && string.Equals(Strip(stored), Strip(mapped), names))
           || (activeCondition is not null && string.Equals(Strip(stored), Strip(activeCondition), names));

    /// <summary>
    /// <c>Status = 0</c> with the mapped column name and the active value, or <see langword="null"/> when the column does
    /// not store the status as that number (a value converter, or another provider type): then only the mapped filter
    /// is accepted.
    /// </summary>
    internal static string? ActiveConditionOf(IReadOnlyEntityType entity, StoreObjectIdentifier table)
    {
        var status = entity.FindProperty(nameof(EmailOtpChallenge.Status))!;
        if (status.GetValueConverter() is not null || status.GetProviderClrType() is not null)
            return null;
        var stored = status.ClrType.IsEnum ? Enum.GetUnderlyingType(status.ClrType) : status.ClrType;
        return stored == typeof(int) ? $"{status.GetColumnName(table)} = {(int)EmailOtpChallengeStatus.Active}" : null;
    }

    private static string Strip(string filter)
        => new(filter.Where(c => !char.IsWhiteSpace(c) && c is not ('[' or ']' or '(' or ')' or '"')).ToArray());

    private static string? NullableString(DbDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>
    /// A timeout, or a transient server or client error, also as the execution strategy passes it on
    /// (<see cref="SchemaCheckErrors.Innermost"/>).
    /// </summary>
    private static bool IsTransient(Exception ex)
    {
        var last = SchemaCheckErrors.Innermost(ex);
        return last is TimeoutException || (Number(last) is { } number && TransientErrors.Contains(number));
    }

    /// <summary>The SQL Server error number of <paramref name="ex"/>, or of the error the execution strategy wrapped.</summary>
    private static int? Number(Exception ex)
    {
        ex = SchemaCheckErrors.Innermost(ex);
        return ex.GetType().FullName is "Microsoft.Data.SqlClient.SqlException" or "System.Data.SqlClient.SqlException"
            ? ex.GetType().GetProperty("Number")?.GetValue(ex) as int?
            : null;
    }
}
