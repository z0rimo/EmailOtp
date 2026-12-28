using System.Diagnostics;

namespace EmailOtp;

/// <summary>The format new codes are hashed in. Verification accepts every format, whatever this is set to.</summary>
public enum EmailOtpHashFormat
{
    /// <summary>
    /// HMAC-SHA256 of the code under <see cref="EmailOtpOptions.Secret"/>, as in 0.2.x. The default. Works with a
    /// custom <see cref="IEmailOtpHasher"/> and any <see cref="IEmailOtpStore"/>.
    /// </summary>
    V1 = 0,

    /// <summary>
    /// HMAC-SHA256 under a key derived from the secret, over a random value made for each code, the email, the purpose
    /// and the code; it records the key id, so secrets can be rotated. Needs the built-in hasher and a store that
    /// implements <see cref="IEmailOtpHashMatchingStore"/>, such as the Entity Framework Core store. Turn it on only
    /// after every instance of the application runs this version: earlier versions reject such codes as wrong.
    /// </summary>
    V2 = 1,
}

/// <summary>
/// A secret that is no longer used for new codes but still verifies the codes made with it. See
/// <see cref="EmailOtpOptions.PreviousSecrets"/>.
/// </summary>
[DebuggerDisplay("EmailOtpPreviousSecret(KeyId = {KeyId})")]
public sealed class EmailOtpPreviousSecret
{
    /// <summary>Creates an entry for <paramref name="secret"/>, which was used with <paramref name="keyId"/>.</summary>
    public EmailOtpPreviousSecret(int keyId, string secret)
    {
        KeyId = keyId;
        Secret = secret;
    }

    /// <summary>The key id the secret had while it was <see cref="EmailOtpOptions.Secret"/>, from 1 to 255.</summary>
    public int KeyId { get; }

    /// <summary>The secret. It is never shown by <see cref="ToString"/>.</summary>
    public string Secret { get; }

    /// <summary>Shows the key id only.</summary>
    public override string ToString() => $"EmailOtpPreviousSecret(KeyId = {KeyId})";
}
