using System.Threading.RateLimiting;

namespace AccountRecovery;

/// <summary>
/// EmailOtp limits wrong guesses for one code. It does not limit how often codes are requested or how many
/// codes are tried in a row, so the application has to. These counters live in memory: with several
/// instances, use a shared store or a limit in front of the application.
/// </summary>
public sealed class OtpRateLimits : IDisposable
{
    public const string RequestPerClient = "request-per-client";
    public const string ResetPerClient = "reset-per-client";
    public const string SignInPerClient = "sign-in-per-client";
    public const int PerClientPerMinute = 10;
    public const int CodesPerEmailPer10Minutes = 3;

    private readonly PartitionedRateLimiter<string> _perEmail =
        PartitionedRateLimiter.Create<string, string>(email => RateLimitPartition.GetFixedWindowLimiter(
            email.Trim().ToLowerInvariant(),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = CodesPerEmailPer10Minutes,
                Window = TimeSpan.FromMinutes(10),
            }));

    public bool TryRequestCode(string email)
    {
        using var lease = _perEmail.AttemptAcquire(email);
        return lease.IsAcquired;
    }

    public void Dispose() => _perEmail.Dispose();
}
