namespace EmailOtp;

/// <summary>Result of issuing a code via <see cref="IEmailOtpService.RequestAsync"/>.</summary>
/// <param name="Email">The normalized email the code was sent to and stored for.</param>
/// <param name="Purpose">The trimmed purpose.</param>
/// <param name="ExpiresAt">When the new code expires, set by the store when it activated the code.</param>
public sealed record EmailOtpRequestResult(
    string Email,
    string Purpose,
    DateTimeOffset ExpiresAt);

/// <summary>Why a verification failed.</summary>
public enum EmailOtpFailureReason
{
    /// <summary>No active challenge for the slot (never issued, already used, superseded, or locked).</summary>
    NotFound = 0,

    /// <summary>The active challenge is past its expiry.</summary>
    Expired = 1,

    /// <summary>The code did not match.</summary>
    CodeMismatch = 2,

    /// <summary>The attempt cap was reached; the challenge is now locked.</summary>
    MaxAttemptsExceeded = 3,
}

/// <summary>
/// Result of <see cref="IEmailOtpService.VerifyAsync"/>. A wrong, expired, used or locked code is reported here
/// instead of thrown; see <see cref="IEmailOtpService.VerifyAsync"/> for the cases that throw.
/// On success the caller has proof the user controls the inbox; user lookup/creation and session
/// issuance remain the application's responsibility. Keep <see cref="FailureReason"/> and
/// <see cref="RemainingAttempts"/> for logging/metrics — don't echo them to end users.
/// </summary>
public sealed record EmailOtpVerifyResult
{
    /// <summary>Whether the code was correct. It has been used up and cannot verify again.</summary>
    public bool Succeeded { get; init; }

    /// <summary>Why verification failed; <see langword="null"/> on success.</summary>
    public EmailOtpFailureReason? FailureReason { get; init; }

    /// <summary>
    /// For <see cref="EmailOtpFailureReason.CodeMismatch"/>, the wrong guesses left before the code locks (0 when the
    /// input was empty or too long to count as a guess). 0 in every other case.
    /// </summary>
    public int RemainingAttempts { get; init; }

    /// <summary>
    /// The <b>normalized</b> email that was checked, not necessarily the string the user typed. To find an account,
    /// look it up the way your application stores addresses and compare it with this value exactly.
    /// </summary>
    public string Email { get; init; } = string.Empty;

    /// <summary>The trimmed purpose that was checked.</summary>
    public string Purpose { get; init; } = string.Empty;

    /// <summary>Creates a successful result.</summary>
    public static EmailOtpVerifyResult Success(string email, string purpose) =>
        new() { Succeeded = true, Email = email, Purpose = purpose };

    /// <summary>Creates a failed result.</summary>
    public static EmailOtpVerifyResult Fail(
        EmailOtpFailureReason reason, string email, string purpose, int remainingAttempts = 0) =>
        new()
        {
            Succeeded = false,
            FailureReason = reason,
            Email = email,
            Purpose = purpose,
            RemainingAttempts = remainingAttempts,
        };
}
