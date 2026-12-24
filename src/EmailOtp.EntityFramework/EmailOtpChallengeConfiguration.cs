using EmailOtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace EmailOtp.EntityFramework;

/// <summary>
/// Maps <see cref="EmailOtpChallenge"/>. Key points:
/// <list type="bullet">
///   <item>a <b>filtered unique index</b> on (Email, Purpose) WHERE Status = Active enforces a single
///         active challenge per slot at the database level;</item>
///   <item><see cref="EmailOtpChallenge.RowVersion"/> is an optimistic-concurrency token (rotated by the
///         store) so consume/attempt updates are compare-and-set on any provider, including SQLite;</item>
///   <item>DateTimeOffset is stored as UtcTicks(long) so comparisons translate across providers;</item>
///   <item>on SQL Server, Email and Purpose use a binary collation, so the index and every lookup compare them
///         exactly, as the store does.</item>
/// </list>
/// </summary>
internal sealed class EmailOtpChallengeConfiguration : IEntityTypeConfiguration<EmailOtpChallenge>
{
    internal const string DefaultTableName = "EmailOtpChallenges";

    /// <summary>Default active-slot index filter. Works on SQLite and SQL Server; override for others.</summary>
    internal static readonly string DefaultActiveIndexFilter = $"[Status] = {(int)EmailOtpChallengeStatus.Active}";

    /// <summary>Active-slot index filter for PostgreSQL, which quotes identifiers with double quotes.</summary>
    internal static readonly string PostgreSqlActiveIndexFilter = $"\"Status\" = {(int)EmailOtpChallengeStatus.Active}";

    /// <summary>
    /// The default filter for the provider of <paramref name="modelBuilder"/>. The provider is recognized by the
    /// model annotations its conventions add before <c>OnModelCreating</c> runs; a model without them (for example
    /// a <see cref="ModelBuilder"/> created by hand) gets <see cref="DefaultActiveIndexFilter"/>, as before.
    /// </summary>
    internal static string DefaultActiveIndexFilterFor(ModelBuilder modelBuilder)
        => IsPostgreSql(modelBuilder) ? PostgreSqlActiveIndexFilter : DefaultActiveIndexFilter;

    /// <summary>
    /// Collation of Email and Purpose on SQL Server. Binary, so values are equal only if they are the same code
    /// points; the case-, accent- and width-insensitive collations SQL Server uses by default treat some different
    /// addresses as equal. The <c>_100_</c> version compares supplementary characters by code point too.
    /// </summary>
    internal const string SqlServerBinaryCollation = "Latin1_General_100_BIN2";

    /// <summary>
    /// Entity annotation that records <see cref="EmailOtpSqlServerComparison.DatabaseCollation"/> on SQL Server, where
    /// Email and Purpose then have no collation of their own. The schema check reads it. Its value is a fixed string,
    /// not the enum number, so a migration snapshot keeps its meaning. The binary mode needs no annotation: the
    /// columns' collation says it.
    /// </summary>
    internal const string SqlServerComparisonAnnotation = "EmailOtp:SqlServerComparison";

    internal const string DatabaseCollationAnnotationValue = "DatabaseCollation";

    /// <summary>
    /// The collation of Email and Purpose for the provider of <paramref name="modelBuilder"/>, recognized like
    /// <see cref="DefaultActiveIndexFilterFor"/>: on SQL Server <see cref="SqlServerBinaryCollation"/> unless
    /// <paramref name="comparison"/> keeps the database collation; otherwise <see langword="null"/>, which keeps the
    /// database collation.
    /// </summary>
    internal static string? TextCollationFor(ModelBuilder modelBuilder, EmailOtpSqlServerComparison comparison)
        => IsSqlServer(modelBuilder) && comparison == EmailOtpSqlServerComparison.Binary ? SqlServerBinaryCollation : null;

    /// <summary>Whether to record <see cref="EmailOtpSqlServerComparison.DatabaseCollation"/> in the model.</summary>
    internal static bool RecordsDatabaseCollation(ModelBuilder modelBuilder, EmailOtpSqlServerComparison comparison)
        => IsSqlServer(modelBuilder) && comparison == EmailOtpSqlServerComparison.DatabaseCollation;

    private static bool IsPostgreSql(ModelBuilder modelBuilder) => HasAnnotationFrom(modelBuilder, "Npgsql:");

    private static bool IsSqlServer(ModelBuilder modelBuilder) => HasAnnotationFrom(modelBuilder, "SqlServer:");

    private static bool HasAnnotationFrom(ModelBuilder modelBuilder, string prefix)
        => modelBuilder.Model.GetAnnotations().Any(a => a.Name.StartsWith(prefix, StringComparison.Ordinal));

    private readonly string _tableName;
    private readonly string _activeIndexFilter;
    private readonly string? _textCollation;
    private readonly bool _recordDatabaseCollation;

    public EmailOtpChallengeConfiguration(
        string? tableName = null, string? activeIndexFilter = null, string? textCollation = null,
        bool recordDatabaseCollation = false)
    {
        _tableName = tableName ?? DefaultTableName;
        _activeIndexFilter = activeIndexFilter ?? DefaultActiveIndexFilter;
        _textCollation = textCollation;
        _recordDatabaseCollation = recordDatabaseCollation;
    }

    public void Configure(EntityTypeBuilder<EmailOtpChallenge> builder)
    {
        builder.ToTable(_tableName);
        builder.HasKey(x => x.Id);
        if (_recordDatabaseCollation)
            builder.HasAnnotation(SqlServerComparisonAnnotation, DatabaseCollationAnnotationValue);

        var email = builder.Property(x => x.Email).IsRequired().HasMaxLength(EmailOtpSchema.EmailColumnLength);
        var purpose = builder.Property(x => x.Purpose).IsRequired().HasMaxLength(EmailOtpSchema.PurposeColumnLength);
        if (_textCollation is not null)
        {
            email.UseCollation(_textCollation);
            purpose.UseCollation(_textCollation);
        }
        builder.Property(x => x.CodeHash).IsRequired().HasMaxLength(EmailOtpSchema.CodeHashColumnBytes);
        builder.Property(x => x.Status).IsRequired();
        builder.Property(x => x.AttemptCount).IsRequired();

        var toTicks = new ValueConverter<DateTimeOffset, long>(
            v => v.UtcTicks,
            v => new DateTimeOffset(v, TimeSpan.Zero));

        builder.Property(x => x.ExpiresAt).IsRequired().HasConversion(toTicks);
        builder.Property(x => x.CreatedAt).IsRequired().HasConversion(toTicks);
        builder.Property(x => x.UpdatedAt).IsRequired().HasConversion(toTicks);

        // Manually rotated optimistic-concurrency token (provider-general, works on SQLite).
        builder.Property(x => x.RowVersion).IsRequired().IsConcurrencyToken();

        // At most one Active challenge per (Email, Purpose), enforced by a partial/filtered unique index.
        // The default [Status] bracket-quoting is accepted by both SQLite and SQL Server; providers without
        // filtered-index support (or different quoting, e.g. PostgreSQL) pass a custom filter — see docs.
        builder.HasIndex(x => new { x.Email, x.Purpose })
            .IsUnique()
            .HasFilter(_activeIndexFilter);

        // Lookup helper for non-active history / purge scans.
        builder.HasIndex(x => x.ExpiresAt);
    }
}
