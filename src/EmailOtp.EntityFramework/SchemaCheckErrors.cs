using System.Data.Common;
using Microsoft.EntityFrameworkCore.Storage;

namespace EmailOtp.EntityFramework;

/// <summary>The error a schema check failed with, as the execution strategy passes it on.</summary>
internal static class SchemaCheckErrors
{
    /// <summary>
    /// The database's error behind <paramref name="ex"/>: a retrying strategy that gave up wraps the last error in
    /// <see cref="RetryLimitExceededException"/>, and the providers' default strategy, which does not retry, wraps a
    /// transient error in an <see cref="InvalidOperationException"/> that suggests enabling retries.
    /// </summary>
    public static Exception Innermost(Exception ex)
        => ex switch
        {
            RetryLimitExceededException { InnerException: { } inner } => inner,
            InvalidOperationException { InnerException: DbException or TimeoutException } wrapper
                when wrapper is not EmailOtpSchemaException => wrapper.InnerException!,
            _ => ex,
        };
}
