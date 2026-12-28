using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace EmailOtp;

/// <summary>
/// Configuration for EmailOtp. Configured through <c>AddEmailOtp(...)</c> in DI.
/// </summary>
[DebuggerDisplay("{ToString(),nq}")]
public sealed class EmailOtpOptions
{
    /// <summary>Number of digits in a generated code. Default 6.</summary>
    public int CodeLength { get; set; } = 6;

    /// <summary>Code lifetime. Default 10 minutes.</summary>
    public TimeSpan Expiry { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Maximum verification attempts per challenge before it is locked. Default 5.</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>
    /// Server-side secret (pepper) used for HMAC hashing. Inject from an environment variable or a
    /// secret store, never from the database, and never store it alongside the code hashes.
    /// </summary>
    public string Secret { get; set; } = string.Empty;

    /// <summary>Lower-cases the email during normalization. Default true.</summary>
    public bool NormalizeEmailToLowerInvariant { get; set; } = true;

    /// <summary>Maximum accepted email length. Default 320 (RFC 5321).</summary>
    public int MaxEmailLength { get; set; } = 320;

    /// <summary>Maximum accepted purpose length. Default 64.</summary>
    public int MaxPurposeLength { get; set; } = 64;

    /// <summary>
    /// The format new codes are hashed in. Default <see cref="EmailOtpHashFormat.V1"/>, the format of 0.2.x. Codes are
    /// verified in every format whatever this is set to, so switching back keeps codes in progress working. Set
    /// <see cref="EmailOtpHashFormat.V2"/> only after every instance of the application runs this version.
    /// </summary>
    public EmailOtpHashFormat HashFormat { get; set; } = EmailOtpHashFormat.V1;

    /// <summary>
    /// The key id of <see cref="Secret"/>, from 1 to 255. Default 1. <see cref="EmailOtpHashFormat.V2"/> records it with
    /// each code, so that a code is verified with the secret it was made with. Give each new secret a new id and do not
    /// reuse an id.
    /// </summary>
    public int SecretKeyId { get; set; } = 1;

    /// <summary>
    /// Secrets that verify codes made before the last rotation, but are not used for new codes. At most 8; key ids must differ from each other and from <see cref="SecretKeyId"/>, and
    /// each secret follows the same rule as <see cref="Secret"/>. Keep a previous secret for twice
    /// <see cref="Expiry"/> after every instance uses the new one, then remove it; remove a leaked secret at once.
    /// Needs the built-in hasher and a store that implements <see cref="IEmailOtpHashMatchingStore"/>.
    /// </summary>
    public IList<EmailOtpPreviousSecret> PreviousSecrets { get; } = new List<EmailOtpPreviousSecret>();

    /// <summary>
    /// Describes the settings without <see cref="Secret"/> or the secrets in <see cref="PreviousSecrets"/>, so that the
    /// options can be logged. Previous secrets are shown by key id.
    /// </summary>
    public override string ToString()
    {
        var previous = string.Join(", ", PreviousSecrets.Select(p => p is null ? "null" : p.KeyId.ToString(CultureInfo.InvariantCulture)));
        return string.Create(CultureInfo.InvariantCulture,
            $"EmailOtpOptions(CodeLength = {CodeLength}, Expiry = {Expiry}, MaxAttempts = {MaxAttempts}, " +
            $"HashFormat = {HashFormat}, SecretKeyId = {SecretKeyId}, PreviousSecretKeyIds = [{previous}], " +
            $"NormalizeEmailToLowerInvariant = {NormalizeEmailToLowerInvariant}, MaxEmailLength = {MaxEmailLength}, " +
            $"MaxPurposeLength = {MaxPurposeLength})");
    }

    /// <summary>The most entries <see cref="PreviousSecrets"/> may have.</summary>
    internal const int MaxPreviousSecrets = 8;

    /// <summary>Minimum pepper length in bytes. Anything shorter is a configuration error.</summary>
    internal const int MinSecretBytes = 16;

    private static bool IsShortSecret(string? secret)
        => string.IsNullOrWhiteSpace(secret) || Encoding.UTF8.GetByteCount(secret) < MinSecretBytes;

    /// <summary>Validates the configuration. Throws immediately on invalid settings (startup fail-fast).</summary>
    internal void Validate()
    {
        if (IsShortSecret(Secret))
            throw new InvalidOperationException(
                $"EmailOtpOptions.Secret (pepper) must be at least {MinSecretBytes} bytes. " +
                "Inject a sufficiently long random value, e.g. via an environment variable.");

        if (CodeLength is < 4 or > 12)
            throw new InvalidOperationException("EmailOtpOptions.CodeLength must be between 4 and 12.");

        if (MaxAttempts < 1)
            throw new InvalidOperationException("EmailOtpOptions.MaxAttempts must be at least 1.");

        if (Expiry <= TimeSpan.Zero)
            throw new InvalidOperationException("EmailOtpOptions.Expiry must be greater than zero.");

        if (MaxEmailLength is < 3 or > EmailOtpSchema.EmailColumnLength)
            throw new InvalidOperationException($"EmailOtpOptions.MaxEmailLength must be between 3 and {EmailOtpSchema.EmailColumnLength}.");

        if (MaxPurposeLength is < 1 or > EmailOtpSchema.PurposeColumnLength)
            throw new InvalidOperationException($"EmailOtpOptions.MaxPurposeLength must be between 1 and {EmailOtpSchema.PurposeColumnLength}.");
        if (!Enum.IsDefined(HashFormat))
            throw new InvalidOperationException("EmailOtpOptions.HashFormat must be V1 or V2.");
        if (SecretKeyId is < 1 or > 255)
            throw new InvalidOperationException("EmailOtpOptions.SecretKeyId must be between 1 and 255.");
        if (PreviousSecrets.Count > MaxPreviousSecrets)
            throw new InvalidOperationException(
                $"EmailOtpOptions.PreviousSecrets may have at most {MaxPreviousSecrets} entries.");
        var ids = new HashSet<int> { SecretKeyId };
        foreach (var previous in PreviousSecrets)
        {
            if (previous is null)
                throw new InvalidOperationException("EmailOtpOptions.PreviousSecrets must not contain null.");
            if (previous.KeyId is < 1 or > 255)
                throw new InvalidOperationException(
                    "Each key id in EmailOtpOptions.PreviousSecrets must be between 1 and 255.");
            if (!ids.Add(previous.KeyId))
                throw new InvalidOperationException(
                    $"Key id {previous.KeyId} is used twice; the key ids of EmailOtpOptions.SecretKeyId and " +
                    "EmailOtpOptions.PreviousSecrets must all differ.");
            if (IsShortSecret(previous.Secret))
                throw new InvalidOperationException(
                    $"The secret with key id {previous.KeyId} in EmailOtpOptions.PreviousSecrets must be at least " +
                    $"{MinSecretBytes} bytes, as EmailOtpOptions.Secret.");
        }
    }
}

/// <summary>Common OTP purpose constants. Consumers may use any string they like.</summary>
public static class EmailOtpPurposes
{
    public const string Login = "login";
}
