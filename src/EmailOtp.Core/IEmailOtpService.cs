namespace EmailOtp;

/// <summary>
/// Entry point for EmailOtp. Responsible only for issuing and verifying email verification codes;
/// user lookup/creation and session issuance are the caller's job.
/// </summary>
public interface IEmailOtpService
{
    /// <summary>
    /// Issues a code for <paramref name="email"/> and delivers it. Any existing active challenge for the
    /// same (email, purpose) is superseded once the new code has been delivered, unless that one was requested
    /// later; then it stays active and the new code is not activated. If delivery fails, the new
    /// challenge is invalidated and the delivery exception propagates to the caller unchanged; the previous
    /// active code stays valid.
    /// </summary>
    /// <param name="email">The address to send the code to. It is normalized before use; see <see cref="IEmailOtpEmailNormalizer"/>.</param>
    /// <param name="purpose">Separates codes for different flows. Trimmed, then compared exactly (case-sensitive).</param>
    /// <param name="cancellationToken">Observed until the code has been delivered; activation afterwards is not cancelled.</param>
    /// <returns>The normalized email, the purpose and when the new code expires.</returns>
    /// <exception cref="ArgumentException">
    /// After normalization the email is empty, has no <c>@</c>, starts or ends with white space, or is longer than
    /// <see cref="EmailOtpOptions.MaxEmailLength"/>;
    /// or the purpose is empty or longer than <see cref="EmailOtpOptions.MaxPurposeLength"/>; or a custom
    /// <see cref="IEmailOtpHasher"/> returned a null, empty or too long hash (<see cref="ArgumentNullException"/> for null).
    /// Nothing is stored or sent. The Entity Framework store also throws it, before sending, if the email or purpose
    /// comes back from the database changed (for example a non-Unicode column).
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Entity Framework store: the <c>DbContext</c> did not write a change, or the new row could not be read back (for
    /// example from a read replica that lags behind). While the code is being created, no mail is sent; while it is
    /// being activated after delivery, the mail was sent but the code is not active. Retrying does not help; fix the
    /// configuration.
    /// </exception>
    /// <exception cref="EmailOtpSchemaException">
    /// Entity Framework store on SQL Server: the table does not have the structure the mapping expects, for example a
    /// migration was not applied. On PostgreSQL: the table could treat two different addresses as the same, for
    /// example with <c>citext</c> or a nondeterministic collation. Nothing is stored or sent. <see cref="EmailOtpSchemaException.Problem"/> says why;
    /// only <see cref="EmailOtpSchemaProblem.TransientError"/> may work when retried. It derives from
    /// <see cref="InvalidOperationException"/>.
    /// </exception>
    /// <exception cref="EmailOtpActivationException">
    /// The mail was sent but the new code was not activated: delivery finished after the code's delivery deadline, or
    /// a code requested later is already active (the later request finished first). The code that is active stays.
    /// Ask the user to use the latest code or try again. It derives from <see cref="EmailOtpConcurrencyException"/>.
    /// </exception>
    /// <exception cref="EmailOtpConcurrencyException">
    /// A conflict persisted after the built-in retries. The mail may already have been sent, but that code is not
    /// activated; the code that is active stays. Ask the user to try again.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before delivery finished.</exception>
    /// <remarks>
    /// Which of two requests is the later one is decided by the time the instance handling each request read from its
    /// clock when the request started; with the same time, the one activated last stays. Keep the clocks of all instances
    /// synchronized: if one runs behind, a request it handles shortly after one on another instance can count as the
    /// earlier one.
    /// Database errors other than conflicts (for example a timeout or a dropped connection) propagate unchanged. If one
    /// happens while the code is activated after delivery, the mail was sent but the code is not active; the code that
    /// is active stays.
    /// </remarks>
    Task<EmailOtpRequestResult> RequestAsync(
        string email,
        string purpose = EmailOtpPurposes.Login,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies <paramref name="code"/>. A wrong, expired, used or locked code is reported in the returned
    /// <see cref="EmailOtpVerifyResult"/>, not thrown; invalid input, storage problems and unresolved conflicts throw.
    /// On success the code is consumed atomically and cannot be reused.
    /// </summary>
    /// <param name="email">The address the code was sent to. It is normalized the same way as in <see cref="RequestAsync"/>.</param>
    /// <param name="code">What the user typed. An empty or overlong value is a mismatch that does not count as an attempt.</param>
    /// <param name="purpose">Must match the purpose of the request exactly after trimming.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentException">
    /// After normalization the email is empty, has no <c>@</c>, starts or ends with white space, or is longer than
    /// <see cref="EmailOtpOptions.MaxEmailLength"/>;
    /// or the purpose is empty or longer than <see cref="EmailOtpOptions.MaxPurposeLength"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The configured <see cref="IEmailOtpHasher"/> returned a null, empty or too long hash; or, with the Entity Framework
    /// store, the <c>DbContext</c> did not write the change. Retrying does not help; fix the configuration.
    /// </exception>
    /// <exception cref="EmailOtpConcurrencyException">A conflict persisted after the built-in retries. Ask the user to try again.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <remarks>Database errors other than conflicts (for example a timeout or a dropped connection) propagate unchanged.</remarks>
    Task<EmailOtpVerifyResult> VerifyAsync(
        string email,
        string code,
        string purpose = EmailOtpPurposes.Login,
        CancellationToken cancellationToken = default);
}
