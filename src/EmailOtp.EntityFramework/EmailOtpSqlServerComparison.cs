namespace EmailOtp.EntityFramework;

/// <summary>
/// How the email and purpose columns compare values on SQL Server, and so which schema EmailOtp expects to find there
/// before it issues a code. Other database providers ignore it.
/// </summary>
public enum EmailOtpSqlServerComparison
{
    /// <summary>
    /// Default. The columns use the binary collation <c>Latin1_General_100_BIN2</c>, so the database compares them
    /// exactly. A database created with 0.2.x needs a migration.
    /// </summary>
    Binary = 0,

    /// <summary>
    /// Protects less than <see cref="Binary"/>. The columns keep the database's default collation, as in 0.2.x, so no
    /// migration is needed. A request for an address that collation treats as equal to another user's address can make
    /// that user's code in progress invalid. It does not let anyone sign in as that user: a code still verifies only
    /// for the address and purpose it was issued for, and only once.
    /// </summary>
    DatabaseCollation = 1,
}
