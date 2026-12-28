using System.Threading.RateLimiting;
using EmailOtp;
using Microsoft.EntityFrameworkCore;
using MinimalApi;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("App") ?? "Data Source=app.db"));

// A missing or null field in the body is a 400, not a null that reaches the endpoint.
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.RespectNullableAnnotations = true;
    o.SerializerOptions.RespectRequiredConstructorParameters = true;
});

builder.Services.AddSingleton<Outbox>();
builder.Services
    .AddEmailOtp(o => o.Secret = builder.Configuration["EMAILOTP_PEPPER"] ?? "")   // empty or short: fails at startup
    .UseEntityFramework<AppDbContext>()
    .AddSender<InMemoryOtpSender>();

builder.Services.AddSingleton<OtpRateLimits>();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Behind a proxy, configure forwarded headers first. Otherwise every client shares the proxy's address.
    o.AddPolicy(OtpRateLimits.PerClient, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = OtpRateLimits.PerClientPerMinute,
            Window = TimeSpan.FromMinutes(1),
        }));
});

var app = builder.Build();

// Fine for a sample. In production, create the table with a migration.
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();

app.UseRateLimiter();

var auth = app.MapGroup("/auth").RequireRateLimiting(OtpRateLimits.PerClient);

auth.MapPost("/request-code", async (
    RequestCode body, IEmailOtpService otp, OtpRateLimits limits, HttpContext http, CancellationToken ct) =>
{
    string key;
    try
    {
        key = limits.AddressKey(body.Email, EmailOtpPurposes.Login);
    }
    catch (ArgumentException)
    {
        return Results.BadRequest("Enter a valid email address.");
    }

    if (limits.TryRequestCode(key) is { } retryAfter)
        return OtpRateLimits.TooManyRequests(http, retryAfter);

    try
    {
        await otp.RequestAsync(body.Email, cancellationToken: ct);
    }
    catch (ArgumentException)
    {
        return Results.BadRequest("Enter a valid email address.");
    }
    catch (EmailOtpConcurrencyException)
    {
        return TryAgainLater();
    }

    return Results.Ok();
});

auth.MapPost("/verify-code", async (VerifyCode body, IEmailOtpService otp, CancellationToken ct) =>
{
    try
    {
        var result = await otp.VerifyAsync(body.Email, body.Code, cancellationToken: ct);
        if (result.Succeeded)
        {
            // The caller controls result.Email. Look up or create the user and sign them in here.
            return Results.Ok();
        }
    }
    catch (ArgumentException)
    {
        // Malformed email: same answer as a wrong code.
    }
    catch (EmailOtpConcurrencyException)
    {
        // Transient, not a wrong code: the user can submit the same code again.
        return TryAgainLater();
    }

    // One answer for every failure: don't return FailureReason or RemainingAttempts.
    return Results.BadRequest("Invalid or expired code.");
});

// Shows the "mail" while you try the sample. Never expose codes outside development.
if (app.Environment.IsDevelopment())
    app.MapGet("/dev/outbox", (Outbox outbox) => outbox.Messages);

app.Run();

// Transient: a conflict with concurrent requests persisted after the built-in retries, or the mail took longer than
// the code's lifetime to send. Nothing is wrong with the input, so retrying is the right answer.
static IResult TryAgainLater() => Results.Problem("Try again in a moment.", statusCode: StatusCodes.Status503ServiceUnavailable);

// JSON bodies, not query strings: URLs end up in access logs.
public sealed record RequestCode(string Email);
public sealed record VerifyCode(string Email, string Code);

public partial class Program;
