namespace EmailOtp.EntityFramework;

/// <summary>
/// Options for <see cref="ModelBuilderExtensions.AddEmailOtp(Microsoft.EntityFrameworkCore.ModelBuilder, System.Action{EmailOtpModelOptions}?)"/>.
/// A property left <see langword="null"/> uses its default.
/// </summary>
public sealed class EmailOtpModelOptions
{
    /// <summary>Table name. Default: <c>EmailOtpChallenges</c>.</summary>
    public string? TableName { get; set; }

    /// <summary>
    /// SQL filter of the unique index that allows one active code per email and purpose. By default it is chosen for
    /// the database provider: <c>"Status" = 0</c> on PostgreSQL and <c>[Status] = 0</c> otherwise (SQL Server,
    /// SQLite). Set it for a provider that needs a different syntax. A value set here is always used as given.
    /// </summary>
    public string? ActiveIndexFilter { get; set; }

    /// <summary>
    /// How the email and purpose columns compare values on SQL Server. Default:
    /// <see cref="EmailOtpSqlServerComparison.Binary"/>. <see cref="EmailOtpSqlServerComparison.DatabaseCollation"/>
    /// protects less; see its description. Other providers ignore it.
    /// </summary>
    public EmailOtpSqlServerComparison SqlServerComparison { get; set; } = EmailOtpSqlServerComparison.Binary;
}
