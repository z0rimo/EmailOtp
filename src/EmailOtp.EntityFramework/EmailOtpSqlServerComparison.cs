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
    /// migration is needed. If that collation treats two different addresses as equal, requesting a code for one can
    /// end the active code of the other. A code still verifies only for the address and purpose it was issued for.
    /// </summary>
    DatabaseCollation = 1,
}
