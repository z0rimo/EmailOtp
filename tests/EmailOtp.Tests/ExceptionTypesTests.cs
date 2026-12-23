namespace EmailOtp.Tests;

public class ExceptionTypesTests
{
    [Fact]
    public void Activation_exception_is_a_concurrency_exception()
    {
        var ex = new EmailOtpActivationException("not activated");

        Assert.IsAssignableFrom<EmailOtpConcurrencyException>(ex);
        Assert.Equal("not activated", ex.Message);
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public void A_handler_for_the_concurrency_exception_catches_the_activation_exception()
    {
        EmailOtpConcurrencyException? caught = null;
        try
        {
            throw new EmailOtpActivationException("not activated");
        }
        catch (EmailOtpConcurrencyException ex)
        {
            caught = ex;
        }

        Assert.IsType<EmailOtpActivationException>(caught);
    }

    [Fact]
    public void Concurrency_exception_can_be_derived_from()
    {
        Assert.False(typeof(EmailOtpConcurrencyException).IsSealed);
    }
}
