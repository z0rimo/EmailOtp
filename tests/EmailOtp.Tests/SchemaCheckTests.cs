using EmailOtp.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using static EmailOtp.EntityFramework.SqlServerSchemaCheck;

namespace EmailOtp.Tests;

/// <summary>
/// The schema check before a code is issued on SQL Server: what each mode expects, and which problem each difference
/// is reported as. The database side is a recorded result here; the integration tests read real databases.
/// </summary>
public class SchemaCheckTests
{
    private const string Binary = "Latin1_General_100_BIN2";
    private const string DatabaseDefault = "SQL_Latin1_General_CP1_CI_AS";

    // ---- the exception ----

    [Theory]
    [InlineData(EmailOtpSchemaProblem.MigrationMissing)]
    [InlineData(EmailOtpSchemaProblem.PermissionDenied)]
    [InlineData(EmailOtpSchemaProblem.UnsupportedConfiguration)]
    [InlineData(EmailOtpSchemaProblem.TransientError)]
    public void IsTransient_is_true_exactly_for_TransientError(EmailOtpSchemaProblem problem)
    {
        var ex = new EmailOtpSchemaException(problem, "message");

        Assert.Equal(problem, ex.Problem);
        Assert.Equal(problem == EmailOtpSchemaProblem.TransientError, ex.IsTransient);
    }

    [Fact]
    public void Every_problem_is_covered_by_the_transient_test()
        => Assert.Equal(4, Enum.GetValues<EmailOtpSchemaProblem>().Length);

    [Fact]
    public void The_exception_is_a_configuration_error_and_not_a_concurrency_error()
    {
        var ex = new EmailOtpSchemaException(EmailOtpSchemaProblem.MigrationMissing, "message");

        Assert.IsAssignableFrom<InvalidOperationException>(ex);
        Assert.False(typeof(EmailOtpConcurrencyException).IsAssignableFrom(typeof(EmailOtpSchemaException)));
        Assert.True(typeof(EmailOtpSchemaException).IsSealed);
        Assert.Throws<ArgumentOutOfRangeException>(() => new EmailOtpSchemaException((EmailOtpSchemaProblem)42, "message"));
    }

    // ---- the mapping of each mode ----

    [Fact]
    public void Binary_mode_sets_the_collation_and_no_annotation()
    {
        var entity = Entity("sqlserver", b => b.AddEmailOtp(o => o.SqlServerComparison = EmailOtpSqlServerComparison.Binary));

        Assert.Equal(Binary, entity.FindProperty("Email")!.GetCollation());
        Assert.Equal(Binary, entity.FindProperty("Purpose")!.GetCollation());
        Assert.Null(entity.FindAnnotation("EmailOtp:SqlServerComparison"));
    }

    [Fact]
    public void Database_collation_mode_keeps_the_database_collation_and_records_the_choice()
    {
        var entity = Entity("sqlserver", b => b.AddEmailOtp(o => o.SqlServerComparison = EmailOtpSqlServerComparison.DatabaseCollation));

        Assert.Null(entity.FindProperty("Email")!.GetCollation());
        Assert.Null(entity.FindProperty("Purpose")!.GetCollation());
        Assert.Equal("DatabaseCollation", entity.FindAnnotation("EmailOtp:SqlServerComparison")?.Value);
    }

    [Theory]
    [InlineData(EmailOtpSqlServerComparison.Binary)]
    [InlineData(EmailOtpSqlServerComparison.DatabaseCollation)]
    public void Other_providers_get_neither(EmailOtpSqlServerComparison comparison)
    {
        var entity = Entity("sqlite", b => b.AddEmailOtp(o => o.SqlServerComparison = comparison));

        Assert.All(entity.GetProperties(), p => Assert.Null(p.GetCollation()));
        Assert.Null(entity.FindAnnotation("EmailOtp:SqlServerComparison"));
    }

    [Fact]
    public void An_undefined_comparison_is_rejected()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => Entity("sqlserver", b => b.AddEmailOtp(o => o.SqlServerComparison = (EmailOtpSqlServerComparison)7)));

    [Fact]
    public void The_check_reads_the_mode_from_the_mapping()
    {
        Assert.Equal(EmailOtpSqlServerComparison.Binary, ExpectedFor(b => b.AddEmailOtp()).Comparison);
        Assert.Equal(EmailOtpSqlServerComparison.DatabaseCollation,
            ExpectedFor(b => b.AddEmailOtp(o => o.SqlServerComparison = EmailOtpSqlServerComparison.DatabaseCollation)).Comparison);
    }

    public static TheoryData<string> ChangedMappings => new() { "collation removed", "annotation added", "other collation" };

    [Theory, MemberData(nameof(ChangedMappings))]
    public void A_mapping_changed_after_AddEmailOtp_is_unsupported(string change)
    {
        var expected = ExpectedFor(b =>
        {
            b.AddEmailOtp();
            var entity = b.Entity(b.Model.GetEntityTypes().Single().Name);
            switch (change)
            {
                case "collation removed":
                    entity.Property("Email").UseCollation(null);
                    entity.Property("Purpose").UseCollation(null);
                    break;
                case "annotation added":
                    entity.HasAnnotation("EmailOtp:SqlServerComparison", "DatabaseCollation");
                    break;
                default:
                    entity.Property("Email").UseCollation("Latin1_General_BIN2");
                    entity.Property("Purpose").UseCollation("Latin1_General_BIN2");
                    break;
            }
        });

        Assert.Null(expected.Comparison);
        AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration, Compare(expected, Table(Binary)), "SqlServerComparison");
    }

    // ---- what the database has ----

    [Fact]
    public void Binary_mode_accepts_binary_columns()
        => Assert.Null(Compare(ExpectedFor(b => b.AddEmailOtp()), Table(Binary)));

    [Fact]
    public void Binary_mode_reports_columns_with_the_database_collation_as_a_missing_migration()
        => AssertProblem(EmailOtpSchemaProblem.MigrationMissing,
            Compare(ExpectedFor(b => b.AddEmailOtp()), Table(DatabaseDefault)), "Apply your application's migrations");

    [Fact]
    public void Binary_mode_accepts_binary_columns_in_a_binary_database()
    {
        Assert.Null(Compare(ExpectedFor(b => b.AddEmailOtp()), Table(Binary, databaseCollation: Binary)));
    }

    [Theory]
    [InlineData("Latin1_General_BIN2")]
    [InlineData("Latin1_General_100_BIN2_UTF8")]
    [InlineData("Latin1_General_BIN")]
    [InlineData("Korean_Wansung_CI_AS")]
    public void Binary_mode_rejects_any_other_collation(string collation)
        => AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration,
            Compare(ExpectedFor(b => b.AddEmailOtp()), Table(collation)), "other than Latin1_General_100_BIN2");

    [Fact]
    public void Database_collation_mode_accepts_columns_with_the_database_collation()
        => Assert.Null(Compare(DatabaseCollationMode(), Table(DatabaseDefault)));

    [Fact]
    public void Database_collation_mode_rejects_binary_columns_and_says_to_choose_binary()
        => AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration,
            Compare(DatabaseCollationMode(), Table(Binary)), "Set EmailOtpModelOptions.SqlServerComparison to Binary");

    [Fact]
    public void Database_collation_mode_rejects_columns_that_no_longer_have_the_database_collation()
        => AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration,
            Compare(DatabaseCollationMode(), Table("Korean_Wansung_CI_AS")), "other than the database collation");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Columns_with_different_collations_are_unsupported(bool databaseCollationMode)
    {
        var expected = databaseCollationMode ? DatabaseCollationMode() : ExpectedFor(b => b.AddEmailOtp());
        var found = Table(Binary) with { Columns = [Email(Binary), Purpose(DatabaseDefault)] };

        AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration, Compare(expected, found), "different collations");
    }

    public static TheoryData<string> WrongStructures => new()
    {
        "varchar", "short", "no index", "not unique", "no filter", "other filter", "other keys", "view", "disabled", "hypothetical", "three keys",
    };

    [Theory, MemberData(nameof(WrongStructures))]
    public void Other_structures_are_unsupported(string change)
    {
        var found = Table(Binary);
        found = change switch
        {
            "varchar" => found with { Columns = [new Column("Email", "varchar", 320, Binary), Purpose(Binary)] },
            "short" => found with { Columns = [new Column("Email", "nvarchar", 2 * 100, Binary), Purpose(Binary)] },
            "no index" => found with { IndexFound = false, IndexKeys = [] },
            "not unique" => found with { IsUnique = false },
            "no filter" => found with { HasFilter = false, Filter = null },
            "other filter" => found with { Filter = "([Status]=(1))" },
            "other keys" => found with { IndexKeys = ["Purpose", "Email"] },
            "view" => found with { ObjectType = "V" },
            "disabled" => found with { IsDisabled = true },
            "hypothetical" => found with { IsHypothetical = true },
            _ => found with { IndexKeys = ["Email", "Purpose", "Status"] },
        };

        AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration, Compare(ExpectedFor(b => b.AddEmailOtp()), found), "EmailOtpChallenges");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_unreadable_table_is_reported_as_permission_or_missing(bool objectVisible)
    {
        var found = objectVisible ? Table(Binary) with { Columns = [] } : Table(Binary) with { ObjectType = null, Columns = [] };

        AssertProblem(EmailOtpSchemaProblem.PermissionDenied, Compare(ExpectedFor(b => b.AddEmailOtp()), found),
            "lack permission to see it, or the table does not exist");
    }

    // Without VIEW DEFINITION on the table, SQL Server returns NULL for filter_definition and everything else as is.

    public static TheoryData<string, string, EmailOtpSchemaProblem?> WithoutFilterText() => new()
    {
        { "binary", Binary, null },
        { "binary", DatabaseDefault, EmailOtpSchemaProblem.MigrationMissing },
        { "binary", "Korean_Wansung_CI_AS", EmailOtpSchemaProblem.UnsupportedConfiguration },
        { "database", DatabaseDefault, null },
        { "database", Binary, EmailOtpSchemaProblem.UnsupportedConfiguration },
    };

    [Theory, MemberData(nameof(WithoutFilterText))]
    public void An_unreadable_filter_text_skips_only_the_filter_text(string mode, string collation, EmailOtpSchemaProblem? problem)
    {
        var expected = mode == "binary" ? ExpectedFor(b => b.AddEmailOtp()) : DatabaseCollationMode();

        var ex = Compare(expected, Table(collation) with { Filter = null });

        Assert.Equal(problem, ex?.Problem);
    }

    [Theory]
    [InlineData("no index")]
    [InlineData("not unique")]
    [InlineData("no filter")]
    [InlineData("other keys")]
    public void An_unreadable_filter_text_still_needs_the_unique_filtered_index(string change)
    {
        var found = Table(Binary) with { Filter = null };
        found = change switch
        {
            "no index" => found with { IndexFound = false, IndexKeys = [] },
            "not unique" => found with { IsUnique = false },
            "no filter" => found with { HasFilter = false },
            _ => found with { IndexKeys = ["Purpose", "Email"] },
        };

        AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration, Compare(ExpectedFor(b => b.AddEmailOtp()), found),
            "is missing or is not the unique index");
    }

    [Theory]
    [InlineData("email")]
    [InlineData("purpose")]
    [InlineData("database")]
    public void An_unreadable_collation_is_never_taken_as_correct(string unreadable)
    {
        foreach (var expected in new[] { ExpectedFor(b => b.AddEmailOtp()), DatabaseCollationMode() })
        {
            var collation = expected.Comparison == EmailOtpSqlServerComparison.Binary ? Binary : DatabaseDefault;
            var found = Table(collation);
            found = unreadable switch
            {
                "email" => found with { Columns = [Email(collation) with { Collation = null }, Purpose(collation)] },
                "purpose" => found with { Columns = [Email(collation), Purpose(collation) with { Collation = null }] },
                _ => found with { DatabaseCollation = null },
            };

            AssertProblem(EmailOtpSchemaProblem.PermissionDenied, Compare(expected, found), "lack permission to see it");
        }
    }

    [Theory]
    [InlineData("Email")]
    [InlineData("Purpose")]
    public void A_column_that_is_not_listed_is_not_assumed_missing(string listed)
    {
        // Permissions granted on single columns hide the others.
        var found = Table(Binary) with { Columns = [listed == "Email" ? Email(Binary) : Purpose(Binary)] };

        AssertProblem(EmailOtpSchemaProblem.PermissionDenied, Compare(ExpectedFor(b => b.AddEmailOtp()), found),
            "lack permission to see it");
    }

    [Fact]
    public void Names_are_compared_ignoring_case_as_sql_server_resolves_them()
    {
        var found = Table(Binary) with
        {
            Columns = [Email(Binary) with { Name = "EMAIL" }, Purpose(Binary) with { Name = "purpose" }],
            IndexKeys = ["email", "PURPOSE"],
        };

        Assert.Null(Compare(ExpectedFor(b => b.AddEmailOtp()), found));
    }

    [Fact]
    public void A_mapping_without_the_unique_index_is_unsupported_not_a_crash()
    {
        var expected = ExpectedFor(b =>
        {
            b.AddEmailOtp();
            var entity = b.Model.GetEntityTypes().Single();
            foreach (var index in entity.GetIndexes().Where(i => i.IsUnique).ToList())
                entity.RemoveIndex(index);
        });

        AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration, Compare(expected, Table(Binary)), "no unique index");
    }

    /// <summary>
    /// SQL Server stores a filter in its own form, for example <c>[Status] IN (0)</c> as <c>([Status]=(0))</c>. A mapping
    /// written that way, with the index made from it, is accepted; any other stored condition is not, unless it is the
    /// mapped filter itself.
    /// </summary>
    [Theory]
    [InlineData("[Status] IN (0)", "([Status]=(0))", true)]
    [InlineData("[Status] = 1", "([Status]=(1))", true)] // the mapped filter, as before
    [InlineData("[Status] IN (0)", "([Status]=(0) OR [Status]=(1))", false)]
    [InlineData("[Status] IN (0)", "([Status]=(1))", false)]
    [InlineData("[Status] IN (0)", "([Status]=(0) AND [AttemptCount]<(5))", false)]
    [InlineData("[Status] IN (0)", "([AttemptCount]=(0))", false)]
    public void A_filter_is_accepted_as_mapped_or_as_the_stored_form_of_the_active_status(string mapped, string stored, bool accepted)
    {
        var expected = ExpectedFor(b => b.AddEmailOtp(o => o.ActiveIndexFilter = mapped));
        var problem = Compare(expected, Table(Binary) with { Filter = stored });

        if (accepted)
            Assert.Null(problem);
        else
            AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration, problem, "with the mapped filter");
    }

    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", StringComparison.OrdinalIgnoreCase)]
    [InlineData("Latin1_General_100_CI_AS_SC_UTF8", StringComparison.OrdinalIgnoreCase)]
    [InlineData("Korean_Wansung_CI_AS", StringComparison.OrdinalIgnoreCase)]
    [InlineData("Latin1_General_100_CS_AS", StringComparison.Ordinal)]
    [InlineData("Latin1_General_100_BIN2", StringComparison.Ordinal)]
    [InlineData("Latin1_General_BIN", StringComparison.Ordinal)]
    [InlineData("Turkish_CI_AS", StringComparison.Ordinal)]
    [InlineData("Azeri_Latin_100_CI_AS", StringComparison.Ordinal)]
    [InlineData(null, StringComparison.Ordinal)]
    public void Names_compare_as_the_database_collation_does(string? collation, StringComparison expected)
        => Assert.Equal(expected, NameComparison(collation));

    /// <summary>
    /// SQL Server stores a filter as it was written, so in a database that tells names apart by case, <c>[status]</c>
    /// can be another column: a filter or an index key on it is accepted only where case is ignored.
    /// </summary>
    [Theory]
    [InlineData(DatabaseDefault, true)]
    [InlineData("Latin1_General_100_CS_AS", false)]
    [InlineData(Binary, false)]
    public void Names_in_the_filter_and_the_keys_follow_the_database_collation(string databaseCollation, bool accepted)
    {
        var expected = ExpectedFor(b => b.AddEmailOtp());
        var filter = Compare(expected, Table(Binary, databaseCollation) with { Filter = "([status]=(0))" });
        var keys = Compare(expected, Table(Binary, databaseCollation) with { IndexKeys = ["email", "Purpose"] });

        if (accepted)
        {
            Assert.Null(filter);
            Assert.Null(keys);
        }
        else
        {
            AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration, filter, "with the mapped filter");
            AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration, keys, "with the mapped filter");
        }
    }

    [Fact]
    public void The_active_condition_comes_from_the_model()
    {
        Assert.Equal("Status = 0", ExpectedFor(b => b.AddEmailOtp()).ActiveCondition);
        Assert.Equal("state = 0", ExpectedFor(b =>
        {
            b.AddEmailOtp();
            b.Entity(b.Model.GetEntityTypes().Single().Name).Property("Status").HasColumnName("state");
        }).ActiveCondition);
    }

    [Fact]
    public void A_status_stored_another_way_accepts_only_the_mapped_filter()
    {
        var expected = ExpectedFor(b =>
        {
            b.AddEmailOtp(o => o.ActiveIndexFilter = "[Status] IN (0)");
            b.Entity(b.Model.GetEntityTypes().Single().Name).Property("Status").HasConversion<string>();
        });

        Assert.Null(expected.ActiveCondition);
        AssertProblem(EmailOtpSchemaProblem.UnsupportedConfiguration,
            Compare(expected, Table(Binary) with { Filter = "([Status]=(0))" }), "with the mapped filter");
    }

    [Theory]
    [InlineData("([Status]=(0))", "[Status] = 0")]
    [InlineData("([Status]=(0))", "\"Status\" = 0")]
    public void Filters_are_compared_without_quoting_and_spaces(string stored, string mapped)
        => Assert.True(FilterMatches(stored, mapped, activeCondition: null, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void Messages_carry_no_data()
    {
        foreach (var found in new[] { Table(DatabaseDefault), Table("Korean_Wansung_CI_AS"), Table(Binary) with { ObjectType = null, Columns = [] } })
        {
            var message = Compare(ExpectedFor(b => b.AddEmailOtp()), found)!.Message;
            Assert.DoesNotContain("@", message.Replace("@schema", "").Replace("@table", ""));
            Assert.DoesNotContain("Server=", message);
        }
    }

    // ---- helpers ----

    private static void AssertProblem(EmailOtpSchemaProblem problem, EmailOtpSchemaException? ex, string messagePart)
    {
        Assert.NotNull(ex);
        Assert.Equal(problem, ex.Problem);
        Assert.Equal(problem == EmailOtpSchemaProblem.TransientError, ex.IsTransient);
        Assert.Contains(messagePart, ex.Message);
    }

    private static Expected DatabaseCollationMode()
        => ExpectedFor(b => b.AddEmailOtp(o => o.SqlServerComparison = EmailOtpSqlServerComparison.DatabaseCollation));

    private static Column Email(string collation) => new("Email", "nvarchar", 2 * EmailOtpSchema.EmailColumnLength, collation);

    private static Column Purpose(string collation) => new("Purpose", "nvarchar", 2 * EmailOtpSchema.PurposeColumnLength, collation);

    private static Found Table(string collation, string databaseCollation = DatabaseDefault)
        => new("U", databaseCollation, [Email(collation), Purpose(collation)],
            IndexFound: true, IsUnique: true, HasFilter: true, Filter: "([Status]=(0))", IndexKeys: ["Email", "Purpose"]);

    private static Expected ExpectedFor(Action<ModelBuilder> map)
    {
        using var context = Context("sqlserver", map);
        return Expected.From(context.GetService<IDesignTimeModel>().Model);
    }

    private static IEntityType Entity(string provider, Action<ModelBuilder> map)
    {
        using var context = Context(provider, map);
        return context.GetService<IDesignTimeModel>().Model.GetEntityTypes().Single();
    }

    private static MappingContext Context(string provider, Action<ModelBuilder> map)
    {
        var builder = new DbContextOptionsBuilder<MappingContext>();
        _ = provider == "sqlite" ? builder.UseSqlite("Data Source=unused") : builder.UseSqlServer("Server=unused");
        builder.ReplaceService<IModelCacheKeyFactory, NoModelCache>();
        return new MappingContext(builder.Options, map);
    }

    private sealed class MappingContext(DbContextOptions<MappingContext> options, Action<ModelBuilder> map) : DbContext(options)
    {
        public object Key { get; } = new();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => map(modelBuilder);
    }

    private sealed class NoModelCache : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (((MappingContext)context).Key, designTime);
    }
}
