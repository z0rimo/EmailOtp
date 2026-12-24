using EmailOtp.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace EmailOtp.Tests;

/// <summary>
/// The mapping options of <see cref="ModelBuilderExtensions.AddEmailOtp(ModelBuilder, Action{EmailOtpModelOptions}?)"/>
/// and the index filter chosen for each provider. Built from the model alone; no database is needed.
/// </summary>
public class ModelOptionsTests
{
    public static TheoryData<string> Providers => new() { "sqlite", "sqlserver" };

    [Theory]
    [MemberData(nameof(Providers))]
    public void Defaults_are_the_table_name_and_the_bracketed_filter(string provider)
    {
        var entity = Entity(provider, b => b.AddEmailOtp(configure: null));

        Assert.Equal("EmailOtpChallenges", entity.GetTableName());
        Assert.Equal("[Status] = 0", ActiveIndex(entity).GetFilter());
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public void A_null_argument_means_the_defaults_after_recompiling(string provider)
    {
        // With both overloads, a literal null binds to the options overload; it must keep the old meaning.
        var withNull = Entity(provider, b => b.AddEmailOtp(null));
        var withoutArguments = Entity(provider, b => b.AddEmailOtp());

        Assert.Equal(withoutArguments.GetTableName(), withNull.GetTableName());
        Assert.Equal(ActiveIndex(withoutArguments).GetFilter(), ActiveIndex(withNull).GetFilter());
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public void Options_set_the_table_name_and_filter(string provider)
    {
        var entity = Entity(provider, b => b.AddEmailOtp(o =>
        {
            o.TableName = "OtpCodes";
            o.ActiveIndexFilter = "[Status] = 0 AND 1 = 1";
        }));

        Assert.Equal("OtpCodes", entity.GetTableName());
        Assert.Equal("[Status] = 0 AND 1 = 1", ActiveIndex(entity).GetFilter());
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public void Both_overloads_build_the_same_mapping(string provider)
    {
        var positional = Entity(provider, b => b.AddEmailOtp("OtpCodes", "[Status] = 0 AND 1 = 1"));
        var options = Entity(provider, b => b.AddEmailOtp(o =>
        {
            o.TableName = "OtpCodes";
            o.ActiveIndexFilter = "[Status] = 0 AND 1 = 1";
        }));

        Assert.Equal(positional.GetTableName(), options.GetTableName());
        Assert.Equal(ActiveIndex(positional).GetFilter(), ActiveIndex(options).GetFilter());
    }

    [Fact]
    public void A_model_builder_without_a_provider_gets_the_bracketed_filter()
    {
        var builder = new ModelBuilder();
        builder.AddEmailOtp();

        var entity = builder.Model.GetEntityTypes().Single();
        Assert.Equal("[Status] = 0", entity.GetIndexes().Single(i => i.IsUnique).GetFilter());
    }

    [Theory]
    [InlineData("positional")]
    [InlineData("options")]
    public void On_SQL_Server_email_and_purpose_use_the_binary_collation(string overload)
    {
        var entity = Entity("sqlserver", b => _ = overload == "positional" ? b.AddEmailOtp() : b.AddEmailOtp(_ => { }));

        Assert.Equal("Latin1_General_100_BIN2", entity.FindProperty("Email")!.GetCollation());
        Assert.Equal("Latin1_General_100_BIN2", entity.FindProperty("Purpose")!.GetCollation());
        Assert.All(entity.GetProperties().Where(p => p.Name is not ("Email" or "Purpose")), p => Assert.Null(p.GetCollation()));
    }

    [Fact]
    public void Other_providers_keep_the_database_collation()
    {
        var withProvider = Entity("sqlite", b => b.AddEmailOtp());
        var builder = new ModelBuilder();
        builder.AddEmailOtp();

        foreach (var entity in new[] { withProvider, (IEntityType)builder.Model.GetEntityTypes().Single() })
            Assert.All(entity.GetProperties(), p => Assert.Null(p.GetCollation()));
    }

#if NET9_0_OR_GREATER
    // UseAzureSql adds the same model annotations as UseSqlServer. Not tested against Azure SQL Database.
    [Fact]
    public void Azure_SQL_gets_the_SQL_Server_collation_from_its_annotations_untested_on_a_server()
    {
        var entity = Entity("azuresql", b => b.AddEmailOtp());

        Assert.Equal("Latin1_General_100_BIN2", entity.FindProperty("Email")!.GetCollation());
        Assert.Equal("Latin1_General_100_BIN2", entity.FindProperty("Purpose")!.GetCollation());
    }
#endif

    [Fact]
    public void A_null_model_builder_is_rejected()
    {
        Assert.Throws<ArgumentNullException>(() => ModelBuilderExtensions.AddEmailOtp(null!, configure: null));
    }

    private static IIndex ActiveIndex(IEntityType entity) => entity.GetIndexes().Single(i => i.IsUnique);

    private static IEntityType Entity(string provider, Action<ModelBuilder> map)
    {
        var builder = new DbContextOptionsBuilder<MappingContext>();
        _ = provider switch
        {
            "sqlite" => builder.UseSqlite("Data Source=unused"),
#if NET9_0_OR_GREATER
            "azuresql" => builder.UseAzureSql("Server=unused"),
#endif
            _ => builder.UseSqlServer("Server=unused"),
        };
        builder.ReplaceService<IModelCacheKeyFactory, NoModelCache>();
        using var context = new MappingContext(builder.Options, map);
        return context.GetService<IDesignTimeModel>().Model.GetEntityTypes().Single();
    }

    private sealed class MappingContext(DbContextOptions<MappingContext> options, Action<ModelBuilder> map)
        : DbContext(options)
    {
        public object Key { get; } = new();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => map(modelBuilder);
    }

    // Each context instance builds its own model, so each test sees its own mapping.
    private sealed class NoModelCache : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (((MappingContext)context).Key, designTime);
    }
}
