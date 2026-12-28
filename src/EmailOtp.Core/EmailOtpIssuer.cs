using Microsoft.Extensions.Options;

namespace EmailOtp;

/// <summary>
/// Default <see cref="IEmailOtpIssuer"/>: the steps of <see cref="IEmailOtpService.RequestAsync"/>, with the mail sent by
/// the application in between. It needs no <see cref="IEmailOtpSender"/>.
/// </summary>
internal sealed class EmailOtpIssuer : IEmailOtpIssuer
{
    private const string NotIssuedHere =
        "The ticket was not issued by this service provider, or the provider was disposed.";

    private const string Busy = "Another confirmation or report with this ticket is still running.";

    private readonly EmailOtpIssuance _issuance;
    private readonly EmailOtpDeliveryKey _key;

    public EmailOtpIssuer(
        IOptions<EmailOtpOptions> options,
        IEmailOtpStore store,
        IEmailOtpCodeGenerator generator,
        IEmailOtpHasher hasher,
        IEmailOtpEmailNormalizer normalizer,
        TimeProvider clock,
        EmailOtpDeliveryKey key)
    {
        _issuance = new EmailOtpIssuance(options.Value, store, generator, hasher, normalizer, clock);
        _key = key;
    }

    public async Task<EmailOtpIssuedCode> IssueAsync(
        string email, string purpose = EmailOtpPurposes.Login, CancellationToken cancellationToken = default)
    {
        var (pending, code) = await _issuance.CreatePendingAsync(email, purpose, cancellationToken);
        return new EmailOtpIssuedCode(
            _key.Issue(pending.Id), pending.Email, pending.Purpose, pending.DeliveryDeadline, code);
    }

    public async Task<EmailOtpDeliveryOutcome> ConfirmDeliveredAsync(
        EmailOtpDeliveryTicket ticket, CancellationToken cancellationToken = default)
    {
        Check(ticket);

        if (!ticket.TryMove(EmailOtpDeliveryTicket.Issued, EmailOtpDeliveryTicket.Confirming))
        {
            // The accepted confirmation is returned again as it was: the store would no longer accept a code that has
            // since been used or replaced. An ended ticket can never activate.
            return ticket.State switch
            {
                EmailOtpDeliveryTicket.Confirmed => ticket.Confirmation!,
                EmailOtpDeliveryTicket.Ended => EmailOtpDeliveryOutcome.NotActivated,
                _ => throw new InvalidOperationException(Busy),
            };
        }

        try
        {
            var activated = await _issuance.Store.ActivateAsync(
                ticket.ChallengeId, _issuance.Options.Expiry, cancellationToken);
            ticket.Confirmation = new EmailOtpDeliveryOutcome(EmailOtpDeliveryStatus.Activated, activated.ExpiresAt);
            Volatile.Write(ref ticket.StateField, EmailOtpDeliveryTicket.Confirmed);
            return ticket.Confirmation;
        }
        catch (EmailOtpActivationException)
        {
            // The row has ended (deadline passed, replaced, ended or removed) and cannot become active again.
            Volatile.Write(ref ticket.StateField, EmailOtpDeliveryTicket.Ended);
            return EmailOtpDeliveryOutcome.NotActivated;
        }
        catch
        {
            // Nothing is known about the commit; the caller may try again.
            Volatile.Write(ref ticket.StateField, EmailOtpDeliveryTicket.Issued);
            throw;
        }
    }

    public async Task ReportDeliveryFailedAsync(
        EmailOtpDeliveryTicket ticket, CancellationToken cancellationToken = default)
    {
        Check(ticket);

        if (!ticket.TryMove(EmailOtpDeliveryTicket.Issued, EmailOtpDeliveryTicket.Reporting))
        {
            // A confirmed code stays active, and an ended one has nothing left to end.
            if (ticket.State is EmailOtpDeliveryTicket.Confirmed or EmailOtpDeliveryTicket.Ended)
                return;
            throw new InvalidOperationException(Busy);
        }

        try
        {
            await _issuance.Store.InvalidateAsync(
                ticket.ChallengeId, EmailOtpStoreInvalidationReason.DeliveryFailed, cancellationToken);
            Volatile.Write(ref ticket.StateField, EmailOtpDeliveryTicket.Ended);
        }
        catch
        {
            Volatile.Write(ref ticket.StateField, EmailOtpDeliveryTicket.Issued);
            throw;
        }
    }

    private void Check(EmailOtpDeliveryTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        // One message for every reason, so a caller cannot tell another provider from a disposed one or a forgery.
        if (!_key.Signed(ticket))
            throw new ArgumentException(NotIssuedHere, nameof(ticket));
    }
}
