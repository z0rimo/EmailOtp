using EmailOtp.EntityFramework;
using Microsoft.EntityFrameworkCore.Storage;
using static EmailOtp.EntityFramework.PostgreSqlSchemaCheck;

namespace EmailOtp.Tests;

/// <summary>
/// The schema check before a code is issued on PostgreSQL: which tables compare Email and Purpose as plain strings,
/// and which problem each other table is reported as. The database side is a recorded result here; the integration
/// tests read real databases.
/// </summary>
public class PostgreSqlSchemaCheckTests
{
    private const long DefaultCollation = 100;
    private const long CaseInsensitive = 16_384;

    private static readonly Expected Mapping = new(
        "EmailOtpChallenges", "EmailOtpChallenges", null, "Email", "Purpose", 320, 64,
        "IX_EmailOtpChallenges_Email_Purpose", "\"Status\" = 0", null);

    // ---- tables that issue codes

    [Fact]
    public void The_table_made_by_AddEmailOtp_is_accepted()
        => Assert.Null(Compare(Mapping, Table()));

    public static TheoryData<string> Accepted() => new()
    {
        "text", "longer varchar", "varchar without a length", "varchar domain", "domain over a domain",
        "domain with a deterministic collation", "different deterministic collations", "text_pattern_ops",
        "varchar_pattern_ops", "bpchar_pattern_ops", "partitioned table", "key collation none",
    };

    [Theory, MemberData(nameof(Accepted))]
    public void Tables_that_compare_plain_strings_are_accepted(string change)
        => Assert.Null(Compare(Mapping, Change(change)));

    /// <summary>INCLUDE columns are stored in the index but take no part in uniqueness; only key columns are read.</summary>
    [Fact]
    public void An_index_with_INCLUDE_columns_is_judged_by_its_key_columns()
    {
        // The query returns key columns only: indnkeyatts is 2 while the index has three columns.
        var found = Table() with { Index = Table().Index! with { KeyCount = 2 } };
        Assert.Null(Compare(Mapping, found));

        // An INCLUDE column that was returned as a key would no longer match.
        var three = Table() with { Index = Table().Index! with { KeyCount = 3, Keys = [.. Table().Index!.Keys, Key("Id")] } };
        AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration, Compare(Mapping, three), "valid unique B-tree index");
    }

    /// <summary>
    /// On a partitioned table the parent index is valid only once each partition has its index; that flag is what is
    /// read, so a parent index that is not valid yet stops the request.
    /// </summary>
    [Fact]
    public void A_partitioned_table_is_judged_by_the_validity_of_its_parent_index()
    {
        var partitioned = Table() with { RelationKind = "p" };
        Assert.Null(Compare(Mapping, partitioned));

        var pending = partitioned with { Index = partitioned.Index! with { IsValid = false } };
        AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration, Compare(Mapping, pending), "valid unique B-tree index");
    }

    // ---- tables that stop the request

    public static TheoryData<string, EmailOtpSchemaProblem, string> Differences() => new()
    {
        { "citext", EmailOtpSchemaProblem.UnsupportedConfiguration, "is not varchar or text" },
        { "citext domain", EmailOtpSchemaProblem.UnsupportedConfiguration, "is not varchar or text" },
        { "citext in pg_catalog name only", EmailOtpSchemaProblem.UnsupportedConfiguration, "is not varchar or text" },
        { "varchar of another schema", EmailOtpSchemaProblem.UnsupportedConfiguration, "is not varchar or text" },
        { "character", EmailOtpSchemaProblem.UnsupportedConfiguration, "is not varchar or text" },
        { "nondeterministic column", EmailOtpSchemaProblem.UnsupportedConfiguration, "the column Email has a nondeterministic collation" },
        { "nondeterministic Purpose", EmailOtpSchemaProblem.UnsupportedConfiguration, "the column Purpose has a nondeterministic collation" },
        { "nondeterministic domain", EmailOtpSchemaProblem.UnsupportedConfiguration, "domain of the column Email has a nondeterministic" },
        { "nondeterministic key only", EmailOtpSchemaProblem.UnsupportedConfiguration, "uses a nondeterministic collation for Email" },
        { "shorter varchar", EmailOtpSchemaProblem.UnsupportedConfiguration, "is shorter than 320 characters" },
        { "shorter varchar domain", EmailOtpSchemaProblem.UnsupportedConfiguration, "is shorter than 320 characters" },
        { "own operator class", EmailOtpSchemaProblem.UnsupportedConfiguration, "operator class" },
        { "pattern name in another schema", EmailOtpSchemaProblem.UnsupportedConfiguration, "operator class" },
        { "non-default built-in operator class", EmailOtpSchemaProblem.UnsupportedConfiguration, "operator class" },
        { "no index", EmailOtpSchemaProblem.UnsupportedConfiguration, "valid unique B-tree index" },
        { "not unique", EmailOtpSchemaProblem.UnsupportedConfiguration, "valid unique B-tree index" },
        { "not valid", EmailOtpSchemaProblem.UnsupportedConfiguration, "valid unique B-tree index" },
        { "not ready", EmailOtpSchemaProblem.UnsupportedConfiguration, "valid unique B-tree index" },
        { "not live", EmailOtpSchemaProblem.UnsupportedConfiguration, "valid unique B-tree index" },
        { "hash", EmailOtpSchemaProblem.UnsupportedConfiguration, "valid unique B-tree index" },
        { "expression", EmailOtpSchemaProblem.UnsupportedConfiguration, "valid unique B-tree index" },
        { "keys reversed", EmailOtpSchemaProblem.UnsupportedConfiguration, "valid unique B-tree index" },
        { "keys in other case", EmailOtpSchemaProblem.UnsupportedConfiguration, "valid unique B-tree index" },
        { "no filter", EmailOtpSchemaProblem.UnsupportedConfiguration, "valid unique B-tree index" },
        { "other filter", EmailOtpSchemaProblem.UnsupportedConfiguration, "valid unique B-tree index" },
        { "view", EmailOtpSchemaProblem.UnsupportedConfiguration, "it is not a table" },
        { "materialized view", EmailOtpSchemaProblem.UnsupportedConfiguration, "it is not a table" },
        { "foreign table", EmailOtpSchemaProblem.UnsupportedConfiguration, "it is not a table" },
        { "no table", EmailOtpSchemaProblem.PermissionDenied, "could not be found or read" },
        { "Email not listed", EmailOtpSchemaProblem.PermissionDenied, "could not be found or read" },
        { "Purpose not listed", EmailOtpSchemaProblem.PermissionDenied, "could not be found or read" },
        { "column collation not found", EmailOtpSchemaProblem.PermissionDenied, "could not be found or read" },
        { "column without collation", EmailOtpSchemaProblem.PermissionDenied, "could not be found or read" },
        { "domain collation not found", EmailOtpSchemaProblem.PermissionDenied, "could not be found or read" },
        { "key collation not found", EmailOtpSchemaProblem.PermissionDenied, "could not be found or read" },
        { "domain chain not ended", EmailOtpSchemaProblem.PermissionDenied, "could not be found or read" },
    };

    [Theory, MemberData(nameof(Differences))]
    public void Other_tables_stop_the_request(string change, EmailOtpSchemaProblem problem, string message)
        => AssertProblem(problem, Compare(Mapping, Change(change)), message);

    [Fact]
    public void A_mapping_without_the_unique_index_is_unsupported()
        => AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration,
            Compare(Mapping with { ModelProblem = "the mapping has no unique index on Email and Purpose" }, Table()),
            "no unique index");

    [Fact]
    public void Not_found_and_not_visible_are_reported_alike()
    {
        var missing = Compare(Mapping, Change("no table"))!;
        var hidden = Compare(Mapping, Change("Email not listed"))!;

        Assert.Equal(missing.Message, hidden.Message);
        Assert.Contains("could not be found or read", missing.Message);
    }

    /// <summary>
    /// PostgreSQL stores a filter in its own form: <c>"Status" IN (0)</c>, or <c>"Status" = 0::integer</c>, as
    /// <c>("Status" = 0)</c>. A mapping written that way, with the index made from it, is accepted; any other stored
    /// condition is not, unless it is the mapped filter itself.
    /// </summary>
    [Theory]
    [InlineData("\"Status\" IN (0)", "(\"Status\" = 0)", true)]
    [InlineData("\"Status\" = 0::integer", "(\"Status\" = 0)", true)]
    [InlineData("\"Status\" = 1", "(\"Status\" = 1)", true)] // the mapped filter, as before
    [InlineData("\"Status\" IN (0)", "(\"Status\" = ANY (ARRAY[0, 1]))", false)]
    [InlineData("\"Status\" IN (0)", "(\"Status\" = 1)", false)]
    [InlineData("\"Status\" IN (0)", "((\"Status\" = 0) AND (\"AttemptCount\" < 5))", false)]
    [InlineData("\"Status\" IN (0)", "((\"Status\" = 0) OR (\"Status\" = 1))", false)]
    [InlineData("\"Status\" IN (0)", "(\"AttemptCount\" = 0)", false)]
    [InlineData("\"Status\" IN (0)", "(status = 0)", false)] // another column: PostgreSQL names are case-sensitive
    [InlineData("\"Status\" = 0", "(status = 0)", false)] // also against the mapped filter itself
    public void A_filter_is_accepted_as_mapped_or_as_the_stored_form_of_the_active_status(string mapped, string stored, bool accepted)
    {
        var found = Table() with { Index = Table().Index! with { Predicate = stored } };
        var problem = Compare(Mapping with { Filter = mapped, ActiveCondition = "\"Status\" = 0" }, found);

        if (accepted)
            Assert.Null(problem);
        else
            AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration, problem, "with the mapped filter");
    }

    [Fact]
    public void Without_the_active_condition_only_the_mapped_filter_is_accepted()
    {
        var found = Table() with { Index = Table().Index! with { Predicate = "(\"Status\" = 0)" } };

        AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration,
            Compare(Mapping with { Filter = "\"Status\" IN (0)", ActiveCondition = null }, found), "with the mapped filter");
        Assert.Null(Compare(Mapping with { Filter = "\"Status\" = 0", ActiveCondition = null }, found));
    }

    [Fact]
    public void Filters_are_compared_without_quoting_and_parentheses()
        => Assert.Null(Compare(Mapping, Table() with { Index = Table().Index! with { Predicate = "(\"Status\" = 0)" } }));

    [Fact]
    public void Messages_carry_no_data_and_name_the_table_with_its_schema()
    {
        var mapping = Mapping with { Table = "app.EmailOtpChallenges", Schema = "app" };
        foreach (var change in Differences().Select(row => (string)row[0]))
        {
            var message = Compare(mapping, Change(change))!.Message;
            Assert.Contains("app.EmailOtpChallenges", message);
            Assert.Contains("docs/providers.md#schema-check-on-postgresql", message);
            Assert.DoesNotContain("@", message);
            Assert.DoesNotContain("denied", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("pg_catalog", message);
            Assert.DoesNotContain("Host=", message);
        }
    }

    // ---- errors, as the execution strategy passes them on

    [Fact]
    public void The_error_behind_the_strategys_wrappers_is_classified()
    {
        var timeout = new TimeoutException();
        Assert.Same(timeout, SchemaCheckErrors.Innermost(new RetryLimitExceededException("retries", timeout)));
        Assert.Same(timeout, SchemaCheckErrors.Innermost(new InvalidOperationException("transient", timeout)));
        Assert.Same(timeout, SchemaCheckErrors.Innermost(timeout));

        // Anything else is left as it is.
        var other = new InvalidOperationException("other", new ArgumentException());
        Assert.Same(other, SchemaCheckErrors.Innermost(other));
        var plain = new InvalidOperationException("no inner");
        Assert.Same(plain, SchemaCheckErrors.Innermost(plain));
        var schema = new EmailOtpSchemaException(EmailOtpSchemaProblem.TransientError, "message", timeout);
        Assert.Same(schema, SchemaCheckErrors.Innermost(schema));
    }

    [Fact]
    public void A_permission_error_carries_no_inner_exception_also_when_the_strategy_wrapped_it()
    {
        var denied = new FakeDbException("42501", transient: false);
        foreach (var ex in new Exception[]
                 {
                     denied, new InvalidOperationException("transient", denied), new RetryLimitExceededException("retries", denied),
                 })
        {
            var classified = Classify(ex, "EmailOtpChallenges");
            Assert.NotNull(classified);
            Assert.Equal(EmailOtpSchemaProblem.PermissionDenied, classified.Problem);
            Assert.Null(classified.InnerException);
        }
    }

    [Fact]
    public void A_transient_error_keeps_the_exception_it_was_received_as()
    {
        var wrapper = new InvalidOperationException("transient", new FakeDbException("08006", transient: true));

        var classified = Classify(wrapper, "EmailOtpChallenges");

        Assert.Equal(EmailOtpSchemaProblem.TransientError, classified!.Problem);
        Assert.Same(wrapper, classified.InnerException);
    }

    [Fact]
    public void Other_errors_and_cancellation_are_not_classified()
    {
        Assert.Null(Classify(new FakeDbException("42P01", transient: false), "EmailOtpChallenges"));
        Assert.Null(Classify(new InvalidOperationException("other", new FakeDbException("42P01", transient: false)), "EmailOtpChallenges"));
        Assert.Null(Classify(new OperationCanceledException(), "EmailOtpChallenges"));
        Assert.Null(Classify(new TaskCanceledException("cancelled", new TimeoutException()), "EmailOtpChallenges"));
        // One level only: a transient error two levels down is not looked for.
        Assert.Null(Classify(
            new InvalidOperationException("outer", new InvalidOperationException("inner", new TimeoutException())), "EmailOtpChallenges"));
    }

    private sealed class FakeDbException(string sqlState, bool transient) : System.Data.Common.DbException("simulated")
    {
        public override string SqlState => sqlState;

        public override bool IsTransient => transient;
    }

    // ---- helpers

    private static void AssertProblem(EmailOtpSchemaProblem problem, EmailOtpSchemaException? ex, string messagePart)
    {
        Assert.NotNull(ex);
        Assert.Equal(problem, ex.Problem);
        Assert.False(ex.IsTransient);
        Assert.Null(ex.InnerException);
        Assert.Contains(messagePart, ex.Message);
    }

    private static TypeStep Column(string name, int length, long collation = DefaultCollation, bool? deterministic = true)
        => new(name, 0, "varchar", "pg_catalog", "b", -1, length + 4, collation, deterministic, DefaultCollation, true);

    private static IndexKey Key(string column, long collation = DefaultCollation, bool? deterministic = true,
        string operatorClass = "text_ops", bool isDefault = true, string schema = "pg_catalog")
        => new(column, collation, deterministic, operatorClass, isDefault, schema);

    private static Found Table()
        => new("r", [Column("Email", 320), Column("Purpose", 64)],
            new IndexInfo(true, true, true, true, 2, false, "(\"Status\" = 0)", "btree", [Key("Email"), Key("Purpose")]));

    /// <summary>The table with Email (or its index key) changed as named.</summary>
    private static Found Change(string change)
    {
        var table = Table();
        var email = table.Types[0];
        var index = table.Index!;
        Found WithEmail(params TypeStep[] chain) => table with { Types = [.. chain, table.Types[1]] };
        Found WithIndex(IndexInfo changed) => table with { Index = changed };
        Found WithEmailKey(IndexKey key) => WithIndex(index with { Keys = [key, index.Keys[1]] });
        TypeStep Domain(string name, int typmod = -1, long collation = 0, bool? deterministic = null)
            => email with { Type = name, TypeSchema = "public", Kind = "d", TypeTypmod = typmod, TypeCollation = collation, TypeCollationDeterministic = deterministic };
        TypeStep Base(int depth, string type = "varchar", string schema = "pg_catalog", int typmod = -1)
            => email with { Depth = depth, Type = type, TypeSchema = schema, Kind = "b", TypeTypmod = typmod };

        return change switch
        {
            "text" => WithEmail(email with { Type = "text", ColumnTypmod = -1 }),
            "longer varchar" => WithEmail(email with { ColumnTypmod = 404 }),
            "varchar without a length" => WithEmail(email with { ColumnTypmod = -1 }),
            "varchar domain" => WithEmail(Domain("email_address", typmod: 324) with { ColumnTypmod = -1 }, Base(1) with { ColumnTypmod = -1 }),
            "domain over a domain" => WithEmail(
                Domain("email_address") with { ColumnTypmod = -1 }, Domain("email_base", typmod: 324) with { Depth = 1, ColumnTypmod = -1 },
                Base(2) with { ColumnTypmod = -1 }),
            "domain with a deterministic collation" => WithEmail(Domain("email_address", collation: 950, deterministic: true), Base(1)),
            "different deterministic collations" => WithEmail(email with { Collation = 950 }),
            "text_pattern_ops" => WithEmailKey(Key("Email", operatorClass: "text_pattern_ops", isDefault: false)),
            "varchar_pattern_ops" => WithEmailKey(Key("Email", operatorClass: "varchar_pattern_ops", isDefault: false)),
            "bpchar_pattern_ops" => WithEmailKey(Key("Email", operatorClass: "bpchar_pattern_ops", isDefault: false)),
            "partitioned table" => table with { RelationKind = "p" },
            "key collation none" => WithEmailKey(Key("Email", collation: 0, deterministic: null)),

            "citext" => WithEmail(email with { Type = "citext", TypeSchema = "public", ColumnTypmod = -1 }),
            "citext domain" => WithEmail(Domain("email_address"), Base(1, "citext", "public")),
            "citext in pg_catalog name only" => WithEmail(email with { Type = "citext", ColumnTypmod = -1 }),
            "varchar of another schema" => WithEmail(email with { TypeSchema = "public" }),
            "character" => WithEmail(email with { Type = "bpchar" }),
            "nondeterministic column" => WithEmail(email with { Collation = CaseInsensitive, CollationDeterministic = false }),
            "nondeterministic Purpose" => table with
            {
                Types = [email, table.Types[1] with { Collation = CaseInsensitive, CollationDeterministic = false }],
            },
            "nondeterministic domain" => WithEmail(Domain("email_address", collation: CaseInsensitive, deterministic: false), Base(1)),
            "nondeterministic key only" => WithEmailKey(Key("Email", CaseInsensitive, false)),
            "shorter varchar" => WithEmail(email with { ColumnTypmod = 104 }),
            "shorter varchar domain" => WithEmail(Domain("email_address", typmod: 104) with { ColumnTypmod = -1 }, Base(1) with { ColumnTypmod = -1 }),
            "own operator class" => WithEmailKey(Key("Email", operatorClass: "plain_text_ops", isDefault: false, schema: "public")),
            "pattern name in another schema" => WithEmailKey(Key("Email", operatorClass: "text_pattern_ops", isDefault: false, schema: "public")),
            "non-default built-in operator class" => WithEmailKey(Key("Email", operatorClass: "varchar_ops", isDefault: false)),
            "no index" => table with { Index = null },
            "not unique" => WithIndex(index with { IsUnique = false }),
            "not valid" => WithIndex(index with { IsValid = false }),
            "not ready" => WithIndex(index with { IsReady = false }),
            "not live" => WithIndex(index with { IsLive = false }),
            "hash" => WithIndex(index with { AccessMethod = "hash" }),
            "expression" => WithIndex(index with { HasExpressions = true, Keys = [Key(null!), index.Keys[1]] }),
            "keys reversed" => WithIndex(index with { Keys = [index.Keys[1], index.Keys[0]] }),
            "keys in other case" => WithEmailKey(Key("email")),
            "no filter" => WithIndex(index with { Predicate = null }),
            "other filter" => WithIndex(index with { Predicate = "(\"Status\" = 1)" }),
            "view" => table with { RelationKind = "v" },
            "materialized view" => table with { RelationKind = "m" },
            "foreign table" => table with { RelationKind = "f" },
            "no table" => new Found(null, [], null),
            "Email not listed" => table with { Types = [table.Types[1]] },
            "Purpose not listed" => table with { Types = [email] },
            "column collation not found" => WithEmail(email with { CollationDeterministic = null }),
            "column without collation" => WithEmail(email with { Collation = 0, CollationDeterministic = null }),
            "domain collation not found" => WithEmail(Domain("email_address", collation: 950, deterministic: null), Base(1)),
            "key collation not found" => WithEmailKey(Key("Email", 950, null)),
            "domain chain not ended" => WithEmail(Domain("email_address")),
            _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
        };
    }
}
