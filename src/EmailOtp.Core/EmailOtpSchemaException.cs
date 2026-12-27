namespace EmailOtp;

/// <summary>Why <see cref="EmailOtpSchemaException"/> stopped a code from being issued.</summary>
public enum EmailOtpSchemaProblem
{
    /// <summary>The database still has the schema of an earlier version. Apply your application's migrations.</summary>
    MigrationMissing = 0,

    /// <summary>
    /// The table's structure could not be read: the application's database user may not see it, or the table does
    /// not exist.
    /// </summary>
    PermissionDenied = 1,

    /// <summary>
    /// The table does not have the structure the mapping expects, for example another collation, column type or
    /// index, or it compares Email and Purpose in a way that could treat different addresses as the same. The message
    /// says what differs.
    /// </summary>
    UnsupportedConfiguration = 2,

    /// <summary>The structure could not be checked this time, for example after a timeout. Retrying may work.</summary>
    TransientError = 3,
}

/// <summary>
/// Thrown when a code is requested but the database table does not have the structure that makes codes safe to
/// issue. No code was saved and no mail was sent. Verifying codes that were issued earlier is not affected.
/// </summary>
/// <remarks>
/// It derives from <see cref="InvalidOperationException"/>, which also reports other configuration problems, and not
/// from <see cref="EmailOtpConcurrencyException"/>. Except for <see cref="EmailOtpSchemaProblem.TransientError"/>,
/// retrying does not help until the database or the mapping is changed.
/// </remarks>
public sealed class EmailOtpSchemaException : InvalidOperationException
{
    public EmailOtpSchemaException(EmailOtpSchemaProblem problem, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        if (!Enum.IsDefined(problem))
            throw new ArgumentOutOfRangeException(nameof(problem), problem, "Not a defined problem.");
        Problem = problem;
    }

    /// <summary>What is wrong with the table.</summary>
    public EmailOtpSchemaProblem Problem { get; }

    /// <summary>
    /// <see langword="true"/> only for <see cref="EmailOtpSchemaProblem.TransientError"/>: the same request may work
    /// if it is retried.
    /// </summary>
    public bool IsTransient => Problem == EmailOtpSchemaProblem.TransientError;
}
