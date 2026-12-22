using System.Net;
using System.Net.Http.Json;
using EmailOtp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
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

    private WebApplicationFactory<Program> CreateApp(string pepper) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseEnvironment("Production")
            .UseSetting("EMAILOTP_PEPPER", pepper)
            .UseSetting("ConnectionStrings:App", $"Data Source={_dbPath}"));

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
