using EmailOtp.EntityFramework;
using Microsoft.EntityFrameworkCore;

namespace EmailOtp.IntegrationTests.Compatibility;

/// <summary>
/// The options overload, and the filter chosen for PostgreSQL when none is passed, give the recorded schema: 0.2.x,
/// and on SQL Server 0.3.0.
/// Uses API added after 0.2.2, so a build against a 0.2.2 or earlier package (TestPackageBaseline) leaves this file out.
/// </summary>
public class ModelOptionsBaselineTests
{
    [Theory]
    [InlineData("sqlite", "options-null")]
    [InlineData("sqlite", "options-empty")]
    [InlineData("sqlserver", "options-null")]
    [InlineData("sqlserver", "options-empty")]
    [InlineData("postgresql", "options-filter")]
    [InlineData("postgresql", "positional")]
    [InlineData("postgresql", "options-null")]
    public void Model_and_schema_match_the_baseline(string provider, string mapping)
    {
        Action<ModelBuilder> map = mapping switch
        {
            "positional" => b => b.AddEmailOtp(),
            "options-null" => b => b.AddEmailOtp(configure: null),
            "options-empty" => b => b.AddEmailOtp(_ => { }),
            "options-filter" => b => b.AddEmailOtp(o => o.ActiveIndexFilter = SchemaBaselineTests.PostgreSqlFilter),
            _ => throw new ArgumentOutOfRangeException(nameof(mapping)),
        };
        SchemaBaselineTests.Check(provider, map);
    }
}
