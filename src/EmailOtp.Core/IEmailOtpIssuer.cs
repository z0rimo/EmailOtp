namespace EmailOtp;

/// <summary>
/// Issues a code without sending it, for applications that deliver the mail themselves, for example from a background
/// worker in the same process. <see cref="IEmailOtpService.RequestAsync"/> does the same steps and sends the mail
/// itself; use it unless you need to send the mail outside the request.
/// </summary>
/// <remarks>
/// <para>
/// A code from <see cref="IssueAsync"/> cannot be verified until <see cref="ConfirmDeliveredAsync"/> accepts its
/// delivery. Until then the code that is already active stays valid. A code that is never confirmed ends at its
/// <see cref="EmailOtpIssuedCode.DeliveryDeadline"/> and is removed by <see cref="IEmailOtpStore.PurgeExpiredAsync"/>.
/// </para>
/// <para>
/// The <see cref="EmailOtpDeliveryTicket"/> only works inside the process that issued it, with the same root
/// <see cref="IServiceProvider"/>: it can be passed between scopes of that provider, but not to another provider,
/// another process or another instance of the application, and not across a restart. It cannot be serialized. It is
/// a contract between the application's own code and this library, not a protection against other code running in
/// the same process.
/// </para>
/// <para>
/// The library sends no mail here and does not resend. A code can be mailed more than once before it is confirmed;
/// how often to send is the application's decision. Do not store the code in a durable queue: queue what to send
/// (the address and the purpose), and issue the code when the mail is sent.
/// </para>
/// </remarks>
public interface IEmailOtpIssuer
{
    /// <summary>
    /// Creates a code for <paramref name="email"/> that is not yet active, and returns it so the application can mail
    /// it. Nothing is sent, and the code that is active stays valid.
    /// </summary>
    /// <param name="email">The address. It is normalized before use; send the mail to <see cref="EmailOtpIssuedCode.Email"/>.</param>
    /// <param name="purpose">Separates codes for different flows. Trimmed, then compared exactly (case-sensitive).</param>
    /// <param name="cancellationToken">Cancels the request. If it is cancelled, the code may or may not have been created; it is not returned, so it cannot be sent, and it ends at its deadline.</param>
    /// <returns>The code, the ticket to confirm or report its delivery, the normalized email, the purpose and the delivery deadline.</returns>
    /// <exception cref="ArgumentException">
    /// The email or the purpose is not valid, as for <see cref="IEmailOtpService.RequestAsync"/>. Nothing is stored.
    /// </exception>
    /// <exception cref="EmailOtpSchemaException">
    /// Entity Framework store: the table does not have the structure the mapping expects, as for
    /// <see cref="IEmailOtpService.RequestAsync"/>. Nothing is stored.
    /// </exception>
    Task<EmailOtpIssuedCode> IssueAsync(
        string email, string purpose = EmailOtpPurposes.Login, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells the library that the code of <paramref name="ticket"/> was sent. It becomes the active code for its
    /// email and purpose and replaces the one that was active, unless its delivery deadline has passed or a code
    /// issued later is already active; then it is not activated and the active code stays.
    /// </summary>
    /// <remarks>
    /// <see cref="EmailOtpDeliveryStatus.Activated"/> means the confirmation was accepted. Calling this again with the
    /// same ticket returns the same outcome without going to the store, even if the code was used, locked or replaced
    /// in between. After <see cref="EmailOtpDeliveryStatus.NotActivated"/> or <see cref="ReportDeliveryFailedAsync"/>,
    /// it returns <see cref="EmailOtpDeliveryStatus.NotActivated"/> without changing anything. If the call throws, for
    /// example because it was cancelled, it may or may not have been committed; calling it again with the same ticket
    /// is safe, but if the code was used or replaced in between, the store may answer
    /// <see cref="EmailOtpDeliveryStatus.NotActivated"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="ticket"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="ticket"/> was not issued by this service provider, or the provider was disposed. Nothing is changed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Another confirmation or report with the same ticket is still running. Nothing is changed by this call.
    /// </exception>
    /// <exception cref="EmailOtpConcurrencyException">A conflict persisted after the built-in retries. The code may not be active; call again.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    Task<EmailOtpDeliveryOutcome> ConfirmDeliveredAsync(
        EmailOtpDeliveryTicket ticket, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells the library that the code of <paramref name="ticket"/> was not sent, or will not be. The code ends and
    /// can never be activated; the code that was active stays valid.
    /// </summary>
    /// <remarks>
    /// After a successful <see cref="ConfirmDeliveredAsync"/> with the same ticket, this does nothing: a confirmed
    /// code stays active. Calling it again does nothing either. If an earlier confirmation threw, it may have been
    /// committed all the same; this call then ends the confirmed code too, and the user has to request a new one.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="ticket"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="ticket"/> was not issued by this service provider, or the provider was disposed. Nothing is changed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Another confirmation or report with the same ticket is still running. Nothing is changed by this call.
    /// </exception>
    /// <exception cref="EmailOtpConcurrencyException">A conflict persisted after the built-in retries; call again.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    Task ReportDeliveryFailedAsync(EmailOtpDeliveryTicket ticket, CancellationToken cancellationToken = default);
}
