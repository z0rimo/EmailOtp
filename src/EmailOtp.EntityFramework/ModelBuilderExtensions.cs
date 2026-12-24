using Microsoft.EntityFrameworkCore;

namespace EmailOtp.EntityFramework;

/// <summary>Extension for registering the EmailOtp mapping in a consumer DbContext's <c>OnModelCreating</c>.</summary>
public static class ModelBuilderExtensions
{
    /// <summary>
    /// Adds the EmailOtp challenge entity mapping (the <c>EmailOtpChallenges</c> table) to a consumer
    /// DbContext. The entity type itself is internal to this adapter — consumers only call this method.
    /// <code>
    /// protected override void OnModelCreating(ModelBuilder b) => b.AddEmailOtp();
    /// </code>
    /// A <see langword="null"/> argument uses the default; see <see cref="EmailOtpModelOptions"/>.
    /// </summary>
    public static ModelBuilder AddEmailOtp(
        this ModelBuilder modelBuilder, string? tableName = null, string? activeIndexFilter = null)
        => modelBuilder.AddEmailOtp(o =>
        {
            o.TableName = tableName;
            o.ActiveIndexFilter = activeIndexFilter;
        });

    /// <summary>
    /// Adds the EmailOtp challenge entity mapping to a consumer DbContext, configured with
    /// <see cref="EmailOtpModelOptions"/>. A <see langword="null"/> <paramref name="configure"/> uses the defaults.
    /// <code>
    /// protected override void OnModelCreating(ModelBuilder b) => b.AddEmailOtp(o => o.TableName = "OtpCodes");
    /// </code>
    /// </summary>
    public static ModelBuilder AddEmailOtp(this ModelBuilder modelBuilder, Action<EmailOtpModelOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        var options = new EmailOtpModelOptions();
        configure?.Invoke(options);
        modelBuilder.ApplyConfiguration(new EmailOtpChallengeConfiguration(
            options.TableName,
            options.ActiveIndexFilter ?? EmailOtpChallengeConfiguration.DefaultActiveIndexFilterFor(modelBuilder)));
        return modelBuilder;
    }
}
