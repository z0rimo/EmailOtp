using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace EmailOtp.EntityFramework;

/// <summary>
/// Before a code is issued on PostgreSQL, checks that Email and Purpose compare as plain strings: the columns are
/// <c>varchar</c> or <c>text</c> (also through a domain) with a deterministic collation, and the unique index on
/// (Email, Purpose) is a valid B-tree index with deterministic key collations, a built-in operator class and the mapped
/// filter. <c>citext</c>, a nondeterministic collation or another operator class would let the database treat two
/// different addresses as the same, so such a table stops the request with <see cref="EmailOtpSchemaException"/>
/// before anything is saved or mailed. So does a check that fails with a permission error
/// (<see cref="EmailOtpSchemaProblem.PermissionDenied"/>) or a transient error
/// (<see cref="EmailOtpSchemaProblem.TransientError"/>); any other error of the check, and cancellation, propagate
/// unchanged, and nothing is saved or mailed then either. On PostgreSQL every value read here is
/// visible to a user with <c>USAGE</c> on the table's schema; nothing is skipped. It runs on every request, with the
/// application's own database user, inside the context's execution strategy; nothing is cached.
/// </summary>
internal static class PostgreSqlSchemaCheck
{
    internal const string ProviderName = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private const string HelpLink = "https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-postgresql";

    /// <summary>Built-in operator classes that compare bytes, so equality is string equality.</summary>
    internal static readonly HashSet<string> PatternOperatorClasses = ["text_pattern_ops", "varchar_pattern_ops", "bpchar_pattern_ops"];

    // Without a schema in the model, EF Core writes an unqualified name, which PostgreSQL looks up in the search path;
    // to_regclass with an unqualified name does the same.
    private const string Relation =
        "to_regclass(CASE WHEN @schema IS NULL THEN quote_ident(@table) ELSE quote_ident(@schema) || '.' || quote_ident(@table) END)";

    // One batch, three result sets. Values are parameters; quote_ident builds the name.
    // 2) The column's type chain: a domain row for each domain, then its base type, so a domain over a domain is
    //    followed to the end.
    // 3) Key columns only (ord <= indnkeyatts); INCLUDE columns do not take part in uniqueness.
    private const string Sql = $"""
        SELECT c.relkind::text
        FROM pg_catalog.pg_class c WHERE c.oid = {Relation};
        WITH RECURSIVE chain(attname, attcollation, atttypmod, typ, depth) AS (
            SELECT a.attname::text, a.attcollation, a.atttypmod, a.atttypid, 0
            FROM pg_catalog.pg_attribute a
            WHERE a.attrelid = {Relation} AND a.attname IN (@email, @purpose) AND a.attnum > 0 AND NOT a.attisdropped
            UNION ALL
            SELECT ch.attname, ch.attcollation, ch.atttypmod, t.typbasetype, ch.depth + 1
            FROM chain ch JOIN pg_catalog.pg_type t ON t.oid = ch.typ
            WHERE t.typtype = 'd' AND ch.depth < 16)
        SELECT ch.attname, ch.depth, t.typname::text, n.nspname::text, t.typtype::text, t.typtypmod, ch.atttypmod,
               ch.attcollation::int8, co.collisdeterministic,
               t.typcollation::int8, tco.collisdeterministic
        FROM chain ch
        JOIN pg_catalog.pg_type t ON t.oid = ch.typ
        JOIN pg_catalog.pg_namespace n ON n.oid = t.typnamespace
        LEFT JOIN pg_catalog.pg_collation co ON co.oid = ch.attcollation
        LEFT JOIN pg_catalog.pg_collation tco ON tco.oid = t.typcollation
        ORDER BY ch.attname, ch.depth;
        SELECT i.indisunique, i.indisvalid, i.indisready, i.indislive, i.indnkeyatts::int4, i.indexprs IS NOT NULL,
               pg_catalog.pg_get_expr(i.indpred, i.indrelid), am.amname::text,
               k.ord::int4, a.attname::text, k.coll::int8, kc.collisdeterministic,
               oc.opcname::text, oc.opcdefault, ocn.nspname::text
        FROM pg_catalog.pg_index i
        JOIN pg_catalog.pg_class ic ON ic.oid = i.indexrelid
        JOIN pg_catalog.pg_am am ON am.oid = ic.relam
        CROSS JOIN LATERAL unnest(i.indkey::int2[], i.indcollation::oid[], i.indclass::oid[])
            WITH ORDINALITY AS k(attnum, coll, opclass, ord)
        LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum AND k.attnum > 0
        LEFT JOIN pg_catalog.pg_collation kc ON kc.oid = k.coll
        LEFT JOIN pg_catalog.pg_opclass oc ON oc.oid = k.opclass
        LEFT JOIN pg_catalog.pg_namespace ocn ON ocn.oid = oc.opcnamespace
        WHERE i.indrelid = {Relation} AND ic.relname = @index AND k.ord <= i.indnkeyatts
        ORDER BY k.ord;
        """;

    /// <summary>insufficient_privilege: the user may not read the schema or a catalog.</summary>
    private const string PermissionError = "42501";

    public static async Task EnsureAsync(DbContext db, CancellationToken cancellationToken)
    {
        if (!string.Equals(db.Database.ProviderName, ProviderName, StringComparison.Ordinal))
            return;

        var expected = Expected.From(db.GetService<IDesignTimeModel>().Model);
        Found found;
        try
        {
            found = await db.Database.CreateExecutionStrategy().ExecuteAsync(
                (db, expected), static (_, state, ct) => ReadAsync(state.db, state.expected, ct), null, cancellationToken);
        }
        catch (Exception ex) when (Classify(ex, expected.Table) is { } classified)
        {
            throw classified;
        }

        var problem = Compare(expected, found);
        if (problem is not null)
            throw problem;
    }

    /// <summary>What the model says the table must look like. <c>Table</c> is the name shown in messages.</summary>
    internal sealed record Expected(
        string Table, string TableName, string? Schema, string Email, string Purpose, int EmailLength, int PurposeLength,
        string Index, string? Filter, string? ModelProblem, string? ActiveCondition = null)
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
            return new Expected(
                schema is null ? tableName : $"{schema}.{tableName}", tableName, schema,
                email.GetColumnName(table)!, purpose.GetColumnName(table)!,
                email.GetMaxLength() ?? EmailOtpSchema.EmailColumnLength,
                purpose.GetMaxLength() ?? EmailOtpSchema.PurposeColumnLength,
                index?.GetDatabaseName(table) ?? "", index?.GetFilter(),
                index is null ? "the mapping has no unique index on Email and Purpose; it was changed after AddEmailOtp" : null,
                SqlServerSchemaCheck.ActiveConditionOf(entity, table));
        }
    }

    /// <summary>
    /// One step of a column's type chain: the column's own type at depth 0, then the base type of each domain.
    /// <c>Collation</c> and <c>CollationDeterministic</c> are the column's; <c>TypeCollation</c> and
    /// <c>TypeCollationDeterministic</c> are the type's (a domain's collation). A collation oid of 0 means none; a
    /// deterministic flag of null means the collation was not found.
    /// </summary>
    internal sealed record TypeStep(
        string Column, int Depth, string Type, string TypeSchema, string Kind, int TypeTypmod, int ColumnTypmod,
        long Collation, bool? CollationDeterministic, long TypeCollation, bool? TypeCollationDeterministic);

    /// <summary>One key column of the index. A key that is an expression has no <c>Column</c>.</summary>
    internal sealed record IndexKey(
        string? Column, long Collation, bool? CollationDeterministic, string? OperatorClass, bool OperatorClassDefault,
        string? OperatorClassSchema);

    internal sealed record IndexInfo(
        bool IsUnique, bool IsValid, bool IsReady, bool IsLive, int KeyCount, bool HasExpressions, string? Predicate,
        string AccessMethod, IReadOnlyList<IndexKey> Keys);

    internal sealed record Found(string? RelationKind, IReadOnlyList<TypeStep> Types, IndexInfo? Index);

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

        string? kind = null;
        if (await reader.ReadAsync(cancellationToken))
            kind = reader.GetString(0);

        await reader.NextResultAsync(cancellationToken);
        var types = new List<TypeStep>();
        while (await reader.ReadAsync(cancellationToken))
            types.Add(new TypeStep(
                reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetInt32(5), reader.GetInt32(6), reader.GetInt64(7), NullableBool(reader, 8),
                reader.GetInt64(9), NullableBool(reader, 10)));

        await reader.NextResultAsync(cancellationToken);
        IndexInfo? index = null;
        var keys = new List<IndexKey>();
        while (await reader.ReadAsync(cancellationToken))
        {
            index ??= new IndexInfo(
                reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3), reader.GetInt32(4),
                reader.GetBoolean(5), NullableString(reader, 6), reader.GetString(7), keys);
            keys.Add(new IndexKey(
                NullableString(reader, 9), reader.IsDBNull(10) ? 0 : reader.GetInt64(10), NullableBool(reader, 11),
                NullableString(reader, 12), !reader.IsDBNull(13) && reader.GetBoolean(13), NullableString(reader, 14)));
        }
        return new Found(kind, types, index);
    }

    /// <summary>The problem with <paramref name="found"/>, or <see langword="null"/> if it compares as plain strings.</summary>
    internal static EmailOtpSchemaException? Compare(Expected expected, Found found)
    {
        var table = expected.Table;
        var email = found.Types.Where(t => t.Column == expected.Email).OrderBy(t => t.Depth).ToList();
        var purpose = found.Types.Where(t => t.Column == expected.Purpose).OrderBy(t => t.Depth).ToList();
        // Not found and not visible are not told apart; a column that is not listed is not assumed missing.
        if (found.RelationKind is null || email.Count == 0 || purpose.Count == 0)
            return Unreadable(table);
        // A partitioned table's index is valid once every partition has its index (indisvalid of the parent).
        if (found.RelationKind is not ("r" or "p"))
            return Unsupported(table, "it is not a table (for example a view, a materialized view or a foreign table)");
        if (expected.ModelProblem is { } modelProblem)
            return Unsupported(table, modelProblem);

        foreach (var (chain, length) in new[] { (email, expected.EmailLength), (purpose, expected.PurposeLength) })
            if (ColumnProblem(chain, length) is { } problem)
                return problem(table);

        var index = found.Index;
        if (index is null || !index.IsUnique || !index.IsValid || !index.IsReady || !index.IsLive
            || index.AccessMethod != "btree" || index.HasExpressions || index.KeyCount != 2 || index.Keys.Count != 2
            || index.Keys[0].Column != expected.Email || index.Keys[1].Column != expected.Purpose
            || index.Predicate is null
            || !SqlServerSchemaCheck.FilterMatches(index.Predicate, expected.Filter, expected.ActiveCondition, StringComparison.Ordinal))
            return Unsupported(table,
                $"the index {expected.Index} is missing or is not a valid unique B-tree index on ({expected.Email}, " +
                $"{expected.Purpose}) with the mapped filter");

        foreach (var key in index.Keys)
        {
            if (key.Collation != 0 && key.CollationDeterministic is null)
                return Unreadable(table);
            if (key.CollationDeterministic == false)
                return Unsupported(table, $"the index {expected.Index} uses a nondeterministic collation for {key.Column}");
            var builtIn = key.OperatorClassSchema == "pg_catalog"
                && (key.OperatorClassDefault || PatternOperatorClasses.Contains(key.OperatorClass ?? ""));
            if (!builtIn)
                return Unsupported(table,
                    $"the index {expected.Index} uses an operator class for {key.Column} other than the default or a " +
                    "built-in pattern operator class");
        }
        return null;
    }

    /// <summary>The problem with one column's type chain (depth 0 is the column itself), as a function of the table name.</summary>
    private static Func<string, EmailOtpSchemaException>? ColumnProblem(IReadOnlyList<TypeStep> chain, int length)
    {
        var column = chain[0];
        var name = column.Column;
        var final = chain[^1];
        if (final.Kind == "d")
            return Unreadable; // the chain did not reach a base type
        if (final.TypeSchema != "pg_catalog" || final.Type is not ("varchar" or "text"))
            return t => Unsupported(t, $"the column {name} is not varchar or text (for example citext)");
        foreach (var domain in chain.Where(s => s.Kind == "d"))
        {
            if (domain.TypeCollation != 0 && domain.TypeCollationDeterministic is null)
                return Unreadable;
            if (domain.TypeCollationDeterministic == false)
                return t => Unsupported(t, $"the domain of the column {name} has a nondeterministic collation");
        }

        // The length: the column's own, else the nearest domain's. varchar(n) stores n + 4; -1 means no limit.
        if (final.Type == "varchar")
        {
            var typmod = column.ColumnTypmod != -1
                ? column.ColumnTypmod
                : chain.Where(s => s.Kind == "d" && s.TypeTypmod != -1).Select(s => s.TypeTypmod).DefaultIfEmpty(-1).First();
            if (typmod != -1 && typmod - 4 < length)
                return t => Unsupported(t, $"the column {name} is shorter than {length} characters");
        }

        if (column.Collation == 0 || column.CollationDeterministic is null)
            return Unreadable;
        if (column.CollationDeterministic == false)
            return t => Unsupported(t, $"the column {name} has a nondeterministic collation");
        return null;
    }

    private static EmailOtpSchemaException Unreadable(string table)
        => new(
            EmailOtpSchemaProblem.PermissionDenied,
            $"No code was issued: the structure of table {table} could not be found or read. The table may not exist, " +
            $"or the database user may lack permission to see it (USAGE on its schema). See {HelpLink}.");

    private static EmailOtpSchemaException Unsupported(string table, string reason)
        => new(
            EmailOtpSchemaProblem.UnsupportedConfiguration,
            $"No code was issued: table {table} does not compare Email and Purpose as plain strings: {reason}. " +
            $"See {HelpLink}.");

    private static string? NullableString(DbDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static bool? NullableBool(DbDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetBoolean(ordinal);

    /// <summary>
    /// The schema exception for an error of the check, or <see langword="null"/> to let the error pass unchanged:
    /// cancellation and errors that are neither a permission error nor transient. Only TransientError carries the
    /// error it was made from.
    /// </summary>
    internal static EmailOtpSchemaException? Classify(Exception ex, string table)
    {
        if (ex is OperationCanceledException)
            return null;
        if (SqlState(ex) == PermissionError)
            return Unreadable(table);
        if (IsTransient(ex))
            return new EmailOtpSchemaException(
                EmailOtpSchemaProblem.TransientError,
                $"No code was issued: the structure of table {table} could not be checked this time. Retry the request.",
                ex);
        return null;
    }

    private static string? SqlState(Exception ex) => (SchemaCheckErrors.Innermost(ex) as DbException)?.SqlState;

    /// <summary>A timeout, or an error the provider marks as transient, also as the execution strategy passes it on.</summary>
    private static bool IsTransient(Exception ex)
        => SchemaCheckErrors.Innermost(ex) is TimeoutException or DbException { IsTransient: true };
}
