using System.Net;
using System.Net.Http.Json;
using EmailOtp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AccountRecovery.Tests;

/// <summary>Each test gets its own application and SQLite file, so rate limits and codes don't leak between tests.</summary>
public sealed class RecoveryFlowTests : IDisposable
{
    private const string Email = "user@example.com";
    private const string OldPassword = "old password 123";
    private const string NewPassword = "new password 456";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"emailotp-recovery-{Guid.NewGuid():N}.db");
    private readonly MemoryLoggerProvider _logs = new();
    private readonly WebApplicationFactory<Program> _app;
    private readonly HttpClient _client;

    public RecoveryFlowTests() : this(_ => { }) { }

    private RecoveryFlowTests(Action<IServiceCollection> configure)
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b
            .UseEnvironment("Production")
            .UseSetting("EMAILOTP_PEPPER", "sample-test-pepper-0123456789abcdef")
            .UseSetting("ConnectionStrings:App", $"Data Source={_dbPath}")
            .ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Debug).AddProvider(_logs))
            .ConfigureTestServices(configure));
        _client = _app.CreateClient();
        AddAccount(Email, OldPassword);
    }

    public void Dispose()
    {
        _client.Dispose();
        _app.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    private Outbox Outbox => _app.Services.GetRequiredService<Outbox>();

    private void AddAccount(string email, string password)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var account = new Account { Email = email, NormalizedEmail = Account.Normalize(email), PasswordHash = "" };
        account.PasswordHash = scope.ServiceProvider.GetRequiredService<IPasswordHasher<Account>>().HashPassword(account, password);
        db.Accounts.Add(account);
        db.SaveChanges();
    }

    private bool PasswordIs(string password, string email = Email)
    {
        using var scope = _app.Services.CreateScope();
        var account = scope.ServiceProvider.GetRequiredService<AppDbContext>().Accounts.Single(a => a.Email == email);
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<Account>>();
        return hasher.VerifyHashedPassword(account, account.PasswordHash, password) != PasswordVerificationResult.Failed;
    }

    private Task<HttpResponseMessage> RequestCode(string email = Email) =>
        _client.PostAsJsonAsync("/recovery/request-code", new { email });

    private Task<HttpResponseMessage> Reset(string code, string email = Email, string newPassword = NewPassword) =>
        _client.PostAsJsonAsync("/recovery/reset-password", new { email, code, newPassword });

    private async Task<string> RequestAndReadCode(string email = Email)
    {
        Assert.Equal(HttpStatusCode.OK, (await RequestCode(email)).StatusCode);
        return Outbox.Messages.Last().Code;
    }

    private static string WrongCodeFor(string code) => (code[0] == '9' ? '0' : (char)(code[0] + 1)) + code[1..];

    private static async Task<string> Describe(HttpResponseMessage response) =>
        $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()} " + string.Join("; ",
            response.Headers.Concat(response.Content.Headers)
                .Where(h => h.Key != "Date")
                .OrderBy(h => h.Key)
                .Select(h => $"{h.Key}={string.Join(",", h.Value)}"));

    [Fact]
    public async Task Correct_code_resets_the_password_once()
    {
        var code = await RequestAndReadCode();

        Assert.Equal(HttpStatusCode.OK, (await Reset(code)).StatusCode);
        Assert.True(PasswordIs(NewPassword));
        Assert.Equal(HttpStatusCode.BadRequest, (await Reset(code, newPassword: "another password 789")).StatusCode);
        Assert.True(PasswordIs(NewPassword));
    }

    [Fact]
    public async Task Unknown_address_gets_the_same_responses_and_no_mail()
    {
        var known = await Describe(await RequestCode());
        var unknown = await Describe(await RequestCode("nobody@example.com"));

        Assert.Equal(known, unknown);
        Assert.Single(Outbox.Messages);

        var code = Outbox.Messages.Single().Code;
        var wrongCode = await Describe(await Reset(WrongCodeFor(code)));
        var noAccount = await Describe(await Reset(code, "nobody@example.com"));
        Assert.StartsWith("400 ", noAccount);
        Assert.Equal(wrongCode, noAccount);
    }

    [Fact]
    public async Task Code_goes_to_the_stored_address_and_is_checked_against_it()
    {
        var code = await RequestAndReadCode(" USER@Example.COM ");

        Assert.Equal(Email, Outbox.Messages.Single().Email);
        Assert.Equal(HttpStatusCode.OK, (await Reset(code, "User@EXAMPLE.com ")).StatusCode);
        Assert.True(PasswordIs(NewPassword));
    }

    [Fact]
    public async Task Stored_address_is_used_even_when_EmailOtp_keeps_the_casing()
    {
        // With lower-casing off, EmailOtp treats "USER@example.com" and "user@example.com" as different addresses.
        // The reset still works only because the app sends and verifies with the stored address.
        using var test = new RecoveryFlowTests(s =>
            s.Configure<EmailOtpOptions>(o => o.NormalizeEmailToLowerInvariant = false));
        var code = await test.RequestAndReadCode("USER@Example.com");

        Assert.Equal(Email, test.Outbox.Messages.Single().Email);
        Assert.Equal(HttpStatusCode.OK, (await test.Reset(code, "User@EXAMPLE.COM")).StatusCode);
        Assert.True(test.PasswordIs(NewPassword));
    }

    [Fact]
    public async Task Code_for_one_account_does_not_reset_another()
    {
        AddAccount("other@example.com", OldPassword);
        var code = await RequestAndReadCode();

        Assert.Equal(HttpStatusCode.BadRequest, (await Reset(code, "other@example.com")).StatusCode);
        Assert.True(PasswordIs(OldPassword, "other@example.com"));
        Assert.True(PasswordIs(OldPassword));
    }

    [Fact]
    public async Task Sign_in_code_does_not_reset_the_password()
    {
        using (var scope = _app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IEmailOtpService>().RequestAsync(Email, EmailOtpPurposes.Login);
        var loginCode = Outbox.Messages.Single().Code;

        Assert.Equal(HttpStatusCode.BadRequest, (await Reset(loginCode)).StatusCode);
        Assert.True(PasswordIs(OldPassword));
    }

    [Fact]
    public async Task Correct_code_is_rejected_after_five_wrong_ones()
    {
        var code = await RequestAndReadCode();

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await Reset(WrongCodeFor(code))).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await Reset(code)).StatusCode);
        Assert.True(PasswordIs(OldPassword));
    }

    [Fact]
    public async Task Two_resets_with_the_same_code_at_once_succeed_exactly_once()
    {
        var code = await RequestAndReadCode();

        var results = await Task.WhenAll(Reset(code, newPassword: "first password 111"), Reset(code, newPassword: "second password 22"));

        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.BadRequest));
        Assert.True(PasswordIs("first password 111") ^ PasswordIs("second password 22"));
    }

    [Fact]
    public async Task Short_password_is_refused_before_the_code_is_used()
    {
        var code = await RequestAndReadCode();

        Assert.Equal(HttpStatusCode.BadRequest, (await Reset(code, newPassword: "short")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Reset(code)).StatusCode);
    }

    [Fact]
    public async Task Requesting_too_many_codes_for_one_address_returns_429()
    {
        for (var i = 0; i < OtpRateLimits.CodesPerEmailPer10Minutes; i++)
            Assert.Equal(HttpStatusCode.OK, (await RequestCode()).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await RequestCode(" USER@example.com")).StatusCode);
        Assert.Equal(OtpRateLimits.CodesPerEmailPer10Minutes, Outbox.Messages.Count);
    }

    [Fact]
    public async Task Unknown_address_reaches_the_limit_with_the_same_responses()
    {
        var clock = new ManualClock();   // so both Retry-After values are taken at the same time
        using var test = new RecoveryFlowTests(s => s.AddSingleton<TimeProvider>(clock));
        var known = new List<string>();
        var unknown = new List<string>();
        for (var i = 0; i <= OtpRateLimits.CodesPerEmailPer10Minutes; i++)
        {
            known.Add(await Describe(await test.RequestCode()));
            unknown.Add(await Describe(await test.RequestCode("nobody@example.com")));
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal(known, unknown);
        Assert.StartsWith("429 ", known[^1]);
        Assert.Contains("Retry-After=420", known[^1]);   // 10 minutes after the first request, 3 minutes ago
        Assert.Equal(OtpRateLimits.CodesPerEmailPer10Minutes, test.Outbox.Messages.Count);   // all to the known address
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public async Task An_address_the_normalizer_rejects_gets_400_whether_or_not_the_account_exists()
    {
        using var test = new RecoveryFlowTests(s => s.AddSingleton<IEmailOtpEmailNormalizer, RejectingNormalizer>());
        test.AddAccount("reject@example.com", OldPassword);

        var known = await Describe(await test.RequestCode("reject@example.com"));
        var unknown = await Describe(await test.RequestCode("reject-nobody@example.com"));

        Assert.StartsWith("400 ", known);
        Assert.Equal(known, unknown);
        Assert.Empty(test.Outbox.Messages);
    }

    private sealed class RejectingNormalizer : IEmailOtpEmailNormalizer
    {
        public string Normalize(string email) =>
            email.StartsWith("reject", StringComparison.Ordinal)
                ? throw new ArgumentException("Rejected by the normalizer.", nameof(email))
                : email.Trim().ToLowerInvariant();
    }

    [Fact]
    public async Task Too_many_code_requests_from_one_client_return_429()
    {
        for (var i = 0; i < OtpRateLimits.PerClientPerMinute; i++)
            Assert.Equal(HttpStatusCode.OK, (await RequestCode($"person{i}@example.com")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await RequestCode("one-more@example.com")).StatusCode);
    }

    [Fact]
    public async Task Too_many_reset_attempts_from_one_client_return_429()
    {
        for (var i = 0; i < OtpRateLimits.PerClientPerMinute; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await Reset("000000", $"person{i}@example.com")).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await Reset("000000")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RequestCode()).StatusCode);   // the other endpoint has its own limit
    }

    [Fact]
    public async Task Reset_ends_sessions_signed_in_before_it()
    {
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync("/account/sign-in", new { email = Email, password = OldPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/account/me")).StatusCode);
        var stampBefore = Stamp();

        Assert.Equal(HttpStatusCode.OK, (await Reset(await RequestAndReadCode())).StatusCode);

        Assert.NotEqual(stampBefore, Stamp());
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/account/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.PostAsJsonAsync("/account/sign-in", new { email = Email, password = NewPassword })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/account/me")).StatusCode);
    }

    private string Stamp()
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<AppDbContext>().Accounts.Single(a => a.Email == Email).SecurityStamp;
    }

    [Fact]
    public async Task Failed_password_change_keeps_the_password_and_asks_for_a_new_code()
    {
        using var test = new RecoveryFlowTests(s =>
            s.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(new FailAccountSaves())));
        var code = await test.RequestAndReadCode();

        var failed = await test.Reset(code);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        var body = await failed.Content.ReadAsStringAsync();
        Assert.Contains("Request a new code", body);
        Assert.DoesNotContain("Simulated failure", body);
        Assert.DoesNotContain(nameof(InvalidOperationException), body);
        Assert.True(test.PasswordIs(OldPassword));
        Assert.Equal(HttpStatusCode.BadRequest, (await test.Reset(code)).StatusCode);
    }

    [Fact]
    public async Task Logs_contain_no_code_password_or_address()
    {
        AddAccount("other@example.com", OldPassword);
        var code = await RequestAndReadCode();
        await RequestCode("nobody@example.com");
        await Reset(WrongCodeFor(code));
        await Reset(code, "other@example.com");
        await Reset(code);
        await _client.PostAsJsonAsync("/account/sign-in", new { email = Email, password = NewPassword });

        using var failing = new RecoveryFlowTests(s =>
            s.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(new FailAccountSaves())));
        var failingCode = await failing.RequestAndReadCode();
        await failing.Reset(failingCode);

        var lines = _logs.Lines.Concat(failing._logs.Lines).ToList();
        Assert.NotEmpty(lines);
        var limits = _app.Services.GetRequiredService<OtpRateLimits>();
        var keys = new[] { Email, "other@example.com", "nobody@example.com" }.Select(e => limits.AddressKey(e, Purposes.PasswordReset));
        foreach (var secret in new[] { code, WrongCodeFor(code), failingCode, NewPassword, OldPassword, Email, "other@example.com", "nobody@example.com" }.Concat(keys))
            Assert.DoesNotContain(lines, line => line.Contains(secret, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Codes_are_not_exposed_outside_development() =>
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/dev/outbox")).StatusCode);

    /// <summary>Stands for any failure after the code was verified, such as a lost connection.</summary>
    private sealed class FailAccountSaves : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            eventData.Context!.ChangeTracker.Entries<Account>().Any(e => e.State == EntityState.Modified)
                ? throw new InvalidOperationException("Simulated failure while changing the password.")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}
