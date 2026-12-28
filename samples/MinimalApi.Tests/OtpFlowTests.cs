using System.Net;
using System.Net.Http.Json;
using EmailOtp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi;

namespace MinimalApi.Tests;

/// <summary>Each test gets its own application and SQLite file, so rate limits and codes don't leak between tests.</summary>
public sealed class OtpFlowTests : IDisposable
{
    private const string Email = "user@example.com";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"emailotp-sample-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _app;
    private readonly HttpClient _client;

    public OtpFlowTests()
    {
        _app = CreateApp("sample-test-pepper-0123456789abcdef");
        _client = _app.CreateClient();
    }

    private WebApplicationFactory<Program> CreateApp(string pepper, Action<IServiceCollection>? services = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseEnvironment("Production")
            .UseSetting("EMAILOTP_PEPPER", pepper)
            .UseSetting("ConnectionStrings:App", $"Data Source={_dbPath}")
            .ConfigureTestServices(services ?? (_ => { })));

    public void Dispose()
    {
        _client.Dispose();
        _app.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    private Outbox Outbox => _app.Services.GetRequiredService<Outbox>();

    private Task<HttpResponseMessage> RequestCode(string email = Email) =>
        _client.PostAsJsonAsync("/auth/request-code", new { email });

    private Task<HttpResponseMessage> VerifyCode(string code, string email = Email) =>
        _client.PostAsJsonAsync("/auth/verify-code", new { email, code });

    private async Task<string> RequestAndReadCode()
    {
        Assert.Equal(HttpStatusCode.OK, (await RequestCode()).StatusCode);
        return Outbox.Messages.Last().Code;
    }

    private static string WrongCodeFor(string code) => (code[0] == '9' ? '0' : (char)(code[0] + 1)) + code[1..];

    [Fact]
    public async Task Correct_code_is_accepted_once()
    {
        var code = await RequestAndReadCode();

        Assert.Equal(HttpStatusCode.OK, (await VerifyCode(code)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await VerifyCode(code)).StatusCode);
    }

    [Fact]
    public async Task Correct_code_is_rejected_after_five_wrong_ones()
    {
        var code = await RequestAndReadCode();

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await VerifyCode(WrongCodeFor(code))).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await VerifyCode(code)).StatusCode);
    }

    [Fact]
    public async Task Failure_responses_do_not_say_why()
    {
        var code = await RequestAndReadCode();

        var wrongCode = await (await VerifyCode(WrongCodeFor(code))).Content.ReadAsStringAsync();
        var neverRequested = await (await VerifyCode(code, "other@example.com")).Content.ReadAsStringAsync();
        var malformed = await (await VerifyCode(code, "not-an-email")).Content.ReadAsStringAsync();

        Assert.Equal(wrongCode, neverRequested);
        Assert.Equal(wrongCode, malformed);
    }

    [Fact]
    public async Task Requesting_too_many_codes_for_one_address_returns_429()
    {
        for (var i = 0; i < OtpRateLimits.CodesPerEmailPer10Minutes; i++)
            Assert.Equal(HttpStatusCode.OK, (await RequestCode()).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await RequestCode(" USER@example.com")).StatusCode);
        Assert.Equal(OtpRateLimits.CodesPerEmailPer10Minutes, Outbox.Messages.Count);
        Assert.Equal(HttpStatusCode.OK, (await RequestCode("other@example.com")).StatusCode);
    }

    [Fact]
    public async Task Retry_after_is_the_time_left_in_the_address_window()
    {
        var clock = new ManualClock();
        using var app = CreateApp("sample-test-pepper-0123456789abcdef", s => s.AddSingleton<TimeProvider>(clock));
        using var client = app.CreateClient();
        Task<HttpResponseMessage> Request() => client.PostAsJsonAsync("/auth/request-code", new { email = Email });

        for (var i = 0; i < OtpRateLimits.CodesPerEmailPer10Minutes; i++)
        {
            var allowed = await Request();
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            Assert.Null(allowed.Headers.RetryAfter);
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        clock.Advance(TimeSpan.FromSeconds(90.5));   // 4:30.5 after the first code
        var refused = await Request();
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(330), refused.Headers.RetryAfter?.Delta);   // 5:29.5, rounded up

        clock.Advance(TimeSpan.FromSeconds(329.5));   // the window ends 10 minutes after the first code
        Assert.Equal(HttpStatusCode.OK, (await Request()).StatusCode);
    }

    [Fact]
    public async Task An_address_the_normalizer_rejects_returns_400_and_is_not_counted()
    {
        using var app = CreateApp("sample-test-pepper-0123456789abcdef",
            s => s.AddSingleton<IEmailOtpEmailNormalizer, RejectingNormalizer>());
        using var client = app.CreateClient();

        for (var i = 0; i <= OtpRateLimits.CodesPerEmailPer10Minutes; i++)
            Assert.Equal(HttpStatusCode.BadRequest,
                (await client.PostAsJsonAsync("/auth/request-code", new { email = "reject@example.com" })).StatusCode);

        Assert.Empty(app.Services.GetRequiredService<Outbox>().Messages);
    }

    [Fact]
    public void The_address_key_depends_on_the_secret_and_the_purpose_and_hides_the_address()
    {
        var normalizer = _app.Services.GetRequiredService<IEmailOtpEmailNormalizer>();
        OtpRateLimits Limits(string? secret) => new(normalizer, TimeProvider.System, new ConfigurationBuilder()
            .AddInMemoryCollection(secret is null ? [] : [new("OTP_RATE_LIMIT_SECRET", secret)]).Build());

        var a = Limits("secret-a");
        Assert.Equal(a.AddressKey(Email, "login"), Limits("secret-a").AddressKey(" USER@Example.com ", "login"));
        Assert.NotEqual(a.AddressKey(Email, "login"), Limits("secret-b").AddressKey(Email, "login"));
        Assert.NotEqual(a.AddressKey(Email, "login"), a.AddressKey(Email, "other"));
        // Without a configured secret, each start makes its own.
        Assert.NotEqual(Limits(null).AddressKey(Email, "login"), Limits(null).AddressKey(Email, "login"));
        Assert.DoesNotContain("user", a.AddressKey(Email, "login"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Parallel_requests_for_one_address_never_pass_the_limit()
    {
        var normalizer = _app.Services.GetRequiredService<IEmailOtpEmailNormalizer>();
        for (var round = 0; round < 20; round++)
        {
            var limits = new OtpRateLimits(normalizer, TimeProvider.System, new ConfigurationBuilder().Build());
            var key = limits.AddressKey(Email, "login");
            using var start = new ManualResetEventSlim();
            var calls = Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
            {
                start.Wait();
                return limits.TryRequestCode(key) is null;
            })).ToList();
            start.Set();

            Assert.Equal(OtpRateLimits.CodesPerEmailPer10Minutes, (await Task.WhenAll(calls)).Count(allowed => allowed));
        }
    }

    [Fact]
    public void Ended_windows_are_removed_at_most_once_per_cleanup_interval_and_a_full_table_refuses_new_addresses()
    {
        var clock = new ManualClock();
        var limits = new OtpRateLimits(_app.Services.GetRequiredService<IEmailOtpEmailNormalizer>(), clock,
            new ConfigurationBuilder().Build()) { MaxAddresses = 2 };

        Assert.Null(limits.TryRequestCode("a"));
        Assert.Null(limits.TryRequestCode("b"));
        Assert.Equal(OtpRateLimits.CleanupInterval, limits.TryRequestCode("c"));   // full: fail closed
        Assert.Null(limits.TryRequestCode("a"));                                     // counted addresses still work

        clock.Advance(TimeSpan.FromSeconds(570));   // 9:30: a cleanup runs, but no window has ended
        Assert.Equal(TimeSpan.FromMinutes(1), limits.TryRequestCode("c"));

        clock.Advance(TimeSpan.FromSeconds(40));    // 10:10: the windows have ended, the next cleanup is at 10:30
        Assert.Equal(TimeSpan.FromSeconds(20), limits.TryRequestCode("c"));

        clock.Advance(TimeSpan.FromSeconds(20));    // 10:30: the cleanup removes a and b
        Assert.Null(limits.TryRequestCode("c"));
        Assert.Null(limits.TryRequestCode("d"));
        Assert.NotNull(limits.TryRequestCode("e"));
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class RejectingNormalizer : IEmailOtpEmailNormalizer
    {
        public string Normalize(string email) =>
            email.StartsWith("reject", StringComparison.Ordinal)
                ? throw new ArgumentException("Rejected by the normalizer.", nameof(email))
                : email.Trim().ToLowerInvariant();
    }

    [Fact]
    public async Task Too_many_calls_from_one_client_return_429()
    {
        for (var i = 0; i < OtpRateLimits.PerClientPerMinute; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await VerifyCode("000000")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await VerifyCode("000000")).StatusCode);
    }

    [Fact]
    public async Task Malformed_email_returns_400_and_sends_nothing()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await RequestCode("not-an-email")).StatusCode);
        Assert.Empty(Outbox.Messages);
    }

    [Fact]
    public async Task Missing_fields_return_400()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync("/auth/request-code", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync("/auth/verify-code", new { email = Email })).StatusCode);
    }

    [Fact]
    public async Task Codes_are_not_exposed_outside_development() =>
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/dev/outbox")).StatusCode);

    [Fact]
    public async Task Persistent_conflicts_return_503()
    {
        using var app = CreateApp("sample-test-pepper-0123456789abcdef")
            .WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddScoped<IEmailOtpService, ConflictingOtpService>()));
        using var client = app.CreateClient();

        var request = await client.PostAsJsonAsync("/auth/request-code", new { email = Email });
        var verify = await client.PostAsJsonAsync("/auth/verify-code", new { email = Email, code = "000000" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, request.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, verify.StatusCode);
    }

    private sealed class ConflictingOtpService : IEmailOtpService
    {
        public Task<EmailOtpRequestResult> RequestAsync(
            string email, string purpose = EmailOtpPurposes.Login, CancellationToken cancellationToken = default) =>
            throw new EmailOtpConcurrencyException("conflict");

        public Task<EmailOtpVerifyResult> VerifyAsync(
            string email, string code, string purpose = EmailOtpPurposes.Login, CancellationToken cancellationToken = default) =>
            throw new EmailOtpConcurrencyException("conflict");
    }

    [Fact]
    public void Missing_pepper_stops_the_application_at_startup()
    {
        using var app = CreateApp("");
        Assert.ThrowsAny<Exception>(() => app.CreateClient());
    }
}
