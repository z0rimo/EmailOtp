using System.Security.Cryptography;
using System.Text;
using EmailOtp;

namespace AccountRecovery;

/// <summary>
/// EmailOtp limits wrong guesses for one code. It does not limit how often codes are requested or how many
/// codes are tried in a row, so the application has to. These counters live in memory: with several
/// instances, use a shared store or a limit in front of the application.
/// </summary>
/// <remarks>
/// The per-address counter is keyed by an HMAC of the address as EmailOtp normalizes it, so variants of one address
/// share a counter and the address itself is not kept. The HMAC secret comes from <c>OTP_RATE_LIMIT_SECRET</c>; without
/// it, a random one is made at startup, which is enough because the counters are lost on restart anyway.
/// </remarks>
public sealed class OtpRateLimits
{
    public const string RequestPerClient = "request-per-client";
    public const string ResetPerClient = "reset-per-client";
    public const string SignInPerClient = "sign-in-per-client";
    public const int PerClientPerMinute = 10;
    public const int CodesPerEmailPer10Minutes = 3;
    public static readonly TimeSpan EmailWindow = TimeSpan.FromMinutes(10);

    private readonly IEmailOtpEmailNormalizer _normalizer;
    private readonly TimeProvider _time;
    private readonly byte[] _secret;
    private readonly Dictionary<string, (DateTimeOffset Start, int Count)> _windows = new();
    private DateTimeOffset _lastCleanup;

    public static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);

    /// <summary>The most addresses counted at once. Above it, new addresses are refused until a cleanup.</summary>
    public int MaxAddresses { get; init; } = 100_000;

    public OtpRateLimits(IEmailOtpEmailNormalizer normalizer, TimeProvider time, IConfiguration configuration)
    {
        _normalizer = normalizer;
        _time = time;
        _lastCleanup = time.GetUtcNow();
        var configured = configuration["OTP_RATE_LIMIT_SECRET"];
        _secret = string.IsNullOrEmpty(configured) ? RandomNumberGenerator.GetBytes(32) : Encoding.UTF8.GetBytes(configured);
    }

    /// <summary>
    /// The key for the per-address counter: an HMAC of the purpose and the normalized address. Throws what the
    /// normalizer throws.
    /// </summary>
    public string AddressKey(string email, string purpose)
    {
        var normalized = _normalizer.Normalize(email);
        var input = Encoding.UTF8.GetBytes($"v1\n{purpose}\n{normalized}");
        return Convert.ToHexString(HMACSHA256.HashData(_secret, input), 0, 16);
    }

    /// <summary>
    /// Counts one code for <paramref name="key"/>. Returns <see langword="null"/> if it is allowed, or how long to wait.
    /// A window starts with the first code for the key, and the wait is the time left in it.
    /// </summary>
    /// <remarks>
    /// The check and the count happen under one lock, so parallel requests cannot pass the limit. Ended windows are
    /// removed at most once per <see cref="CleanupInterval"/>, not on every call. When <see cref="MaxAddresses"/>
    /// addresses are counted, a new address is refused until a cleanup makes room (fail closed), so a flood of random
    /// addresses cannot make the counters grow without bound; the wait is then the time until the next cleanup.
    /// </remarks>
    public TimeSpan? TryRequestCode(string key)
    {
        var now = _time.GetUtcNow();
        lock (_windows)
        {
            if (now - _lastCleanup >= CleanupInterval)
            {
                foreach (var ended in _windows.Where(w => now - w.Value.Start >= EmailWindow).Select(w => w.Key).ToList())
                    _windows.Remove(ended);
                _lastCleanup = now;
            }

            if (!_windows.TryGetValue(key, out var window) || now - window.Start >= EmailWindow)
            {
                if (!_windows.ContainsKey(key) && _windows.Count >= MaxAddresses)
                    return _lastCleanup + CleanupInterval - now;
                window = (now, 0);
            }
            if (window.Count >= CodesPerEmailPer10Minutes)
                return window.Start + EmailWindow - now;
            _windows[key] = (window.Start, window.Count + 1);
            return null;
        }
    }

    /// <summary>429 with <c>Retry-After</c> in whole seconds, rounded up.</summary>
    public static IResult TooManyRequests(HttpContext http, TimeSpan retryAfter)
    {
        http.Response.Headers.RetryAfter = ((long)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }
}
