namespace EmailOtp;

/// <summary>
/// Normalizes an email before storage/lookup. This package is not an email-validation library; the
/// built-in default only trims and optionally lower-cases.
/// </summary>
/// <remarks>
/// The result is used as returned; EmailOtp does not trim or change it. From 0.3.0 a result that is empty, has no
/// <c>@</c>, or starts or ends with white space (as <see cref="char.IsWhiteSpace(char)"/> defines it) is rejected
/// with <see cref="ArgumentException"/> before anything is stored or sent, for requests and verifications alike.
/// </remarks>
public interface IEmailOtpEmailNormalizer
{
    string Normalize(string email);
}
