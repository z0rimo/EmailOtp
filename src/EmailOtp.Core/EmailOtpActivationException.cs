namespace EmailOtp;

/// <summary>
/// Thrown when a newly issued code could not be made the active code for its email and purpose. The new code does
/// not work; the user can request another one.
/// </summary>
/// <remarks>
/// It derives from <see cref="EmailOtpConcurrencyException"/>, so code that already catches that type keeps handling
/// this case the same way. Catch this type first if you want to tell it apart.
/// </remarks>
public class EmailOtpActivationException : EmailOtpConcurrencyException
{
    public EmailOtpActivationException(string message) : base(message) { }
}
