using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace EmailOtp;

/// <summary>
/// Default <see cref="IEmailOtpService"/>. Holds the issue/verify contracts; storage atomicity
/// (single active slot, atomic verify/consume, attempt cap with lock) is delegated to
/// <see cref="IEmailOtpStore"/>.
/// </summary>
internal sealed class EmailOtpService : IEmailOtpService
{
    /// <summary>Fills <paramref name="bytes"/> with random bytes; tests replace it.</summary>
    internal delegate void RandomFill(Span<byte> bytes);

    /// <summary>
    /// A challenge id of 16 bytes from the operating system's cryptographic random number generator, so an id cannot be
    /// guessed from another one. <see cref="Guid.Empty"/> is drawn again: a store may treat it as "no id".
    /// </summary>
    internal static Guid NewChallengeId(RandomFill? fill = null)
    {
        fill ??= RandomNumberGenerator.Fill;
        Span<byte> bytes = stackalloc byte[16];
        while (true)
        {
            fill(bytes);
            var id = new Guid(bytes);
            if (id != Guid.Empty)
                return id;
        }
    }

    /// <summary>Upper bound on submitted code length before hashing — guards against oversized input.</summary>
    private const int MaxCodeInputLength = 64;

    private readonly EmailOtpOptions _options;
    private readonly IEmailOtpStore _store;
    private readonly IEmailOtpHasher _hasher;
    private readonly IEmailOtpSender _sender;
    private readonly IEmailOtpEmailNormalizer _normalizer;
    private readonly EmailOtpIssuance _issuance;

    public EmailOtpService(
        IOptions<EmailOtpOptions> options,
        IEmailOtpStore store,
        IEmailOtpCodeGenerator generator,
        IEmailOtpHasher hasher,
        IEmailOtpSender sender,
        IEmailOtpEmailNormalizer normalizer,
        TimeProvider clock)
    {
        _options = options.Value;
        _store = store;
        _hasher = hasher;
        _sender = sender;
        _normalizer = normalizer;
        _issuance = new EmailOtpIssuance(_options, store, generator, hasher, normalizer, clock);
    }

    public async Task<EmailOtpRequestResult> RequestAsync(
        string email, string purpose = EmailOtpPurposes.Login, CancellationToken cancellationToken = default)
    {
        // Crash-safe issuance: persist as pending (non-verifiable), deliver, then activate. If we crash or
        // delivery fails before activation, the previous active code is untouched and no undelivered code is
        // ever verifiable. Abandoned pending rows expire and are removed by PurgeExpired.
        var (pending, code) = await _issuance.CreatePendingAsync(email, purpose, cancellationToken);
        var challengeId = pending.Id;
        email = pending.Email;
        purpose = pending.Purpose;

        try
        {
            await _sender.SendAsync(email, code, purpose, cancellationToken);
        }
        catch
        {
            // The caller needs the delivery error. If marking the code fails as well, that failure is dropped: the
            // code was never activated, so it cannot be verified, and it expires at its delivery deadline.
            try
            {
                await _store.InvalidateAsync(challengeId, EmailOtpStoreInvalidationReason.DeliveryFailed, CancellationToken.None);
            }
            catch
            {
            }

            throw;
        }

        // Delivery already succeeded — finalize activation independently of the request's cancellation token,
        // so a client disconnect in this window can't leave a delivered code stuck pending and unusable.
        // (The store's own database command timeouts still bound the operation.) The lifetime is passed so the
        // store stamps ExpiresAt from its own clock at activation time.
        var activated = await _store.ActivateAsync(challengeId, _options.Expiry, CancellationToken.None);
        return new EmailOtpRequestResult(email, purpose, activated.ExpiresAt);
    }

    public async Task<EmailOtpVerifyResult> VerifyAsync(
        string email, string code, string purpose = EmailOtpPurposes.Login, CancellationToken cancellationToken = default)
    {
        email = _normalizer.Normalize(email);
        ValidateEmail(email);
        purpose = ValidatePurpose(purpose);

        // Bound the input before hashing; an oversized/empty code is a non-match, not a real attempt.
        if (string.IsNullOrEmpty(code) || code.Length > MaxCodeInputLength)
            return EmailOtpVerifyResult.Fail(EmailOtpFailureReason.CodeMismatch, email, purpose);

        // With the built-in hasher and a store that compares after reading, every format and secret verifies, so
        // switching HashFormat back keeps codes in progress working. Otherwise one hash is compared, as in 0.2.x.
        _issuance.Hashing.RequireSupport(_hasher, _store);
        var result = EmailOtpCodeHashing.CanMatch(_hasher, _store)
            ? await VerifyWithMatcherAsync(email, purpose, code, cancellationToken)
            : await VerifyWithHashAsync(email, purpose, code, cancellationToken);

        return result.Outcome switch
        {
            EmailOtpStoreVerificationOutcome.Success =>
                EmailOtpVerifyResult.Success(email, purpose),
            EmailOtpStoreVerificationOutcome.Expired =>
                EmailOtpVerifyResult.Fail(EmailOtpFailureReason.Expired, email, purpose),
            EmailOtpStoreVerificationOutcome.MaxAttemptsExceeded =>
                EmailOtpVerifyResult.Fail(EmailOtpFailureReason.MaxAttemptsExceeded, email, purpose),
            EmailOtpStoreVerificationOutcome.CodeMismatch =>
                EmailOtpVerifyResult.Fail(
                    EmailOtpFailureReason.CodeMismatch, email, purpose,
                    Math.Max(0, _options.MaxAttempts - result.AttemptCount)),
            _ => EmailOtpVerifyResult.Fail(EmailOtpFailureReason.NotFound, email, purpose),
        };
    }

    // The store reads the row, then the matcher compares with what is stored there.
    private Task<EmailOtpStoreVerificationResult> VerifyWithMatcherAsync(
        string email, string purpose, string code, CancellationToken cancellationToken)
    {
        return ((IEmailOtpHashMatchingStore)_store).VerifyAsync(
            email, purpose, _issuance.Hashing.CreateMatcher(email, purpose, code), _options.MaxAttempts,
            cancellationToken);
    }

    // A custom hasher or store, as in 0.2.x: one V1 hash under the current secret.
    private async Task<EmailOtpStoreVerificationResult> VerifyWithHashAsync(
        string email, string purpose, string code, CancellationToken cancellationToken)
    {
        var hashed = _hasher.Hash(code);
        if (hashed is null || hashed.Length is 0 or > EmailOtpSchema.CodeHashColumnBytes)
            throw new InvalidOperationException(
                $"The configured IEmailOtpHasher returned an invalid hash; it must be non-null and " +
                $"1..{EmailOtpSchema.CodeHashColumnBytes} bytes.");

        // Own the bytes before the async store call: the hasher contract permits reusing its output buffer,
        // so without this copy a concurrent verify could overwrite this candidate's hash while it is held
        // across the await — comparing a wrong code against another request's hash.
        var candidateHash = (byte[])hashed.Clone();

        // The store reads the clock itself, immediately before each transition, to decide expiry.
        return await _store.VerifyAsync(email, purpose, candidateHash, _options.MaxAttempts, cancellationToken);
    }

    private void ValidateEmail(string email) => _issuance.ValidateEmail(email);

    private string ValidatePurpose(string purpose) => _issuance.ValidatePurpose(purpose);
}
