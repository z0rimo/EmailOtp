namespace EmailOtp;

/// <summary>
/// Compares a submitted code with a stored hash. EmailOtp creates it for each verification; a store only calls it.
/// </summary>
public interface IEmailOtpCodeMatcher
{
    /// <summary>
    /// Whether <paramref name="storedHash"/>, the hash stored with the active challenge, belongs to the submitted code.
    /// Compares in fixed time. Returns false for a hash it cannot read, such as an unknown format or key id.
    /// </summary>
    bool Matches(ReadOnlySpan<byte> storedHash);
}

/// <summary>
/// An <see cref="IEmailOtpStore"/> that lets EmailOtp compare the code with the stored hash after the row is read.
/// <see cref="EmailOtpHashFormat.V2"/> and <see cref="EmailOtpOptions.PreviousSecrets"/> need it, because the hash
/// to compare with depends on values stored with the row. The Entity Framework Core store implements it.
/// </summary>
/// <remarks>
/// <para>An implementation follows the rules of <see cref="IEmailOtpStore.VerifyAsync"/>, with one change: instead
/// of comparing a given hash, it calls <see cref="IEmailOtpCodeMatcher.Matches"/>.</para>
/// <list type="bullet">
///   <item>Call <see cref="IEmailOtpCodeMatcher.Matches"/> on the one active challenge whose email and purpose are
///   exactly the given ones, once per attempt, and on no other row. Calling it on several rows lets one request try
///   one guess against several codes.</item>
///   <item>Record the result once: on a match consume the challenge, otherwise count one failed attempt and lock at
///   <c>maxAttempts</c>. If the save conflicts and nothing was written, read the row again and repeat the attempt;
///   never count it twice and never report an attempt that was not counted.</item>
///   <item>Check expiry first, read and transition in one linearizable step, and report persistent conflicts as
///   <see cref="EmailOtpConcurrencyException"/>, as <see cref="IEmailOtpStore.VerifyAsync"/> does.</item>
/// </list>
/// </remarks>
public interface IEmailOtpHashMatchingStore
{
    /// <summary>
    /// Atomically verifies the active challenge for (email, purpose) with <paramref name="matcher"/>: checks it
    /// exists and is unexpired, then either consumes it (a match) or counts the failed attempt, locking at
    /// <paramref name="maxAttempts"/>.
    /// </summary>
    Task<EmailOtpStoreVerificationResult> VerifyAsync(
        string email, string purpose, IEmailOtpCodeMatcher matcher, int maxAttempts,
        CancellationToken cancellationToken = default);
}
