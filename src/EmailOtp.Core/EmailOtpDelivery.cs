using System.Diagnostics;

namespace EmailOtp;

/// <summary>A code from <see cref="IEmailOtpIssuer.IssueAsync"/>, to be mailed by the application.</summary>
/// <remarks>
/// The code is returned by <see cref="RevealCode"/>, a method, so serializers and <see cref="ToString"/> leave it out.
/// Keep this object only until the mail is sent, and at most until <see cref="DeliveryDeadline"/>; after that the code
/// can no longer be activated.
/// </remarks>
[DebuggerDisplay("EmailOtpIssuedCode")]
public sealed class EmailOtpIssuedCode
{
    private readonly string _code;

    internal EmailOtpIssuedCode(
        EmailOtpDeliveryTicket ticket, string email, string purpose, DateTimeOffset deliveryDeadline, string code)
    {
        Ticket = ticket;
        Email = email;
        Purpose = purpose;
        DeliveryDeadline = deliveryDeadline;
        _code = code;
    }

    /// <summary>Confirms or reports the delivery of this code; see <see cref="IEmailOtpIssuer"/>.</summary>
    public EmailOtpDeliveryTicket Ticket { get; }

    /// <summary>The normalized address. Send the mail to this address only.</summary>
    public string Email { get; }

    /// <summary>The purpose, trimmed.</summary>
    public string Purpose { get; }

    /// <summary>The code can be activated until this time; a confirmation after it does not activate it.</summary>
    public DateTimeOffset DeliveryDeadline { get; }

    /// <summary>The code to put in the mail. Do not log or store it.</summary>
    public string RevealCode() => _code;

    /// <summary>Returns the type name; the code, the ticket and the address are left out.</summary>
    public override string ToString() => nameof(EmailOtpIssuedCode);
}

/// <summary>
/// Proves to <see cref="IEmailOtpIssuer"/> that the caller holds an issued code. Only the same instance works, only
/// in the service provider that issued it. It has no public data and cannot be serialized or created by other code.
/// </summary>
[DebuggerDisplay("EmailOtpDeliveryTicket")]
public sealed class EmailOtpDeliveryTicket
{
    // Issued -> Confirming -> Confirmed, Issued -> Reporting -> Ended. A call that throws goes back to Issued. A
    // confirmation that is refused (NotActivated) ends the ticket too.
    internal const int Issued = 0, Confirming = 1, Confirmed = 2, Reporting = 3, Ended = 4;

    // Read and written only with Volatile and Interlocked.
    internal int StateField = Issued;

    internal EmailOtpDeliveryTicket(Guid challengeId, byte[] nonce, byte[] tag)
    {
        ChallengeId = challengeId;
        Nonce = nonce;
        Tag = tag;
    }

    internal Guid ChallengeId { get; }

    internal byte[] Nonce { get; }

    internal byte[] Tag { get; }

    internal int State => Volatile.Read(ref StateField);

    /// <summary>The outcome of the accepted confirmation; set before the state becomes <see cref="Confirmed"/>.</summary>
    internal EmailOtpDeliveryOutcome? Confirmation { get; set; }

    /// <summary>Moves from <paramref name="from"/> to <paramref name="to"/> if no other call did first.</summary>
    internal bool TryMove(int from, int to) => Interlocked.CompareExchange(ref StateField, to, from) == from;

    /// <summary>Returns the type name; nothing about the code is included.</summary>
    public override string ToString() => nameof(EmailOtpDeliveryTicket);
}

/// <summary>Whether <see cref="IEmailOtpIssuer.ConfirmDeliveredAsync"/> activated the code.</summary>
public enum EmailOtpDeliveryStatus
{
    /// <summary>
    /// The confirmation was accepted: the code is, or was, the active code. On a repeated call the code may have been
    /// used, locked or replaced in between.
    /// </summary>
    Activated = 0,

    /// <summary>
    /// The code was not activated: its delivery deadline passed, a code issued later is active, or it had already
    /// ended (for example after a failed delivery was reported). The code that is active stays. Issue a new code if
    /// one is needed.
    /// </summary>
    NotActivated = 1,
}

/// <summary>The result of <see cref="IEmailOtpIssuer.ConfirmDeliveredAsync"/>.</summary>
public sealed class EmailOtpDeliveryOutcome
{
    internal EmailOtpDeliveryOutcome(EmailOtpDeliveryStatus status, DateTimeOffset? expiresAt)
    {
        Status = status;
        ExpiresAt = expiresAt;
    }

    internal static EmailOtpDeliveryOutcome NotActivated { get; } = new(EmailOtpDeliveryStatus.NotActivated, null);

    /// <summary>Whether the code was activated.</summary>
    public EmailOtpDeliveryStatus Status { get; }

    /// <summary>When the activated code expires; <see langword="null"/> unless <see cref="Status"/> is <see cref="EmailOtpDeliveryStatus.Activated"/>.</summary>
    public DateTimeOffset? ExpiresAt { get; }
}
