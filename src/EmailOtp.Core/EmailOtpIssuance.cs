namespace EmailOtp;

/// <summary>
/// The first step of issuing a code, shared by <see cref="EmailOtpService.RequestAsync"/> and
/// <see cref="EmailOtpIssuer.IssueAsync"/>: check the email and the purpose, make the code and store it as pending
/// (not verifiable) under a new id.
/// </summary>
internal sealed class EmailOtpIssuance(
    EmailOtpOptions options,
    IEmailOtpStore store,
    IEmailOtpCodeGenerator generator,
    IEmailOtpHasher hasher,
    IEmailOtpEmailNormalizer normalizer,
    TimeProvider clock)
{
    public EmailOtpOptions Options => options;

    public IEmailOtpStore Store => store;

    public EmailOtpCodeHashing Hashing { get; } = new(options);

    /// <summary>Stores a new pending code for the normalized email and the trimmed purpose, and returns it with the code.</summary>
    public async Task<(EmailOtpPendingChallenge Pending, string Code)> CreatePendingAsync(
        string email, string purpose, CancellationToken cancellationToken)
    {
        email = normalizer.Normalize(email);
        ValidateEmail(email);
        purpose = ValidatePurpose(purpose);
        Hashing.RequireSupport(hasher, store);

        var now = clock.GetUtcNow();
        var code = generator.Generate(options.CodeLength);

        var pending = new EmailOtpPendingChallenge(
            id: EmailOtpService.NewChallengeId(),
            email: email,
            purpose: purpose,
            codeHash: Hashing.IssuesV2 ? Hashing.HashV2(email, purpose, code) : hasher.Hash(code),
            deliveryDeadline: now + options.Expiry,
            createdAt: now);

        await store.CreatePendingAsync(pending, cancellationToken);
        return (pending, code);
    }

    public void ValidateEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            throw new ArgumentException("Not a valid email address.", nameof(email));
        // The result of a custom normalizer is not trimmed or changed. White space is what char.IsWhiteSpace says,
        // the same rule string.Trim() uses, so a result of the default normalizer always passes.
        if (char.IsWhiteSpace(email[0]) || char.IsWhiteSpace(email[^1]))
            throw new ArgumentException("The normalized email must not start or end with white space.", nameof(email));
        if (email.Length > options.MaxEmailLength)
            throw new ArgumentException($"Email exceeds the maximum length of {options.MaxEmailLength}.", nameof(email));
    }

    public string ValidatePurpose(string purpose)
    {
        purpose = (purpose ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(purpose))
            throw new ArgumentException("purpose must not be empty.", nameof(purpose));
        if (purpose.Length > options.MaxPurposeLength)
            throw new ArgumentException($"purpose exceeds the maximum length of {options.MaxPurposeLength}.", nameof(purpose));
        return purpose;
    }
}
