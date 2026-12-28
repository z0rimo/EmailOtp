using System.Security.Claims;
using System.Threading.RateLimiting;
using AccountRecovery;
using EmailOtp;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("App") ?? "Data Source=recovery.db"));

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

builder.Services.AddSingleton<IPasswordHasher<Account>, PasswordHasher<Account>>();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        // Checked on every request, so a password reset ends the sessions issued before it.
        o.Events.OnValidatePrincipal = Sessions.RejectIfStampChanged;
    });
builder.Services.AddAuthorization();

builder.Services.AddSingleton<OtpRateLimits>();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Behind a proxy, configure forwarded headers first. Otherwise every client shares the proxy's address.
    foreach (var policy in new[] { OtpRateLimits.RequestPerClient, OtpRateLimits.ResetPerClient, OtpRateLimits.SignInPerClient })
        o.AddPolicy(policy, http => RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = OtpRateLimits.PerClientPerMinute,
                Window = TimeSpan.FromMinutes(1),
            }));
});

var app = builder.Build();

// Fine for a sample. In production, create the tables with a migration.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();

    // One account to try the sample with. Development only.
    if (app.Environment.IsDevelopment() && !db.Accounts.Any())
    {
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<Account>>();
        var account = new Account { Email = "you@example.com", NormalizedEmail = "you@example.com", PasswordHash = "" };
        account.PasswordHash = hasher.HashPassword(account, "old password, development only");
        db.Accounts.Add(account);
        db.SaveChanges();
    }
}

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// The same answer whether or not the account exists, and whatever goes wrong after the lookup.
app.MapPost("/recovery/request-code", async (
    RequestCode body, AppDbContext db, IEmailOtpService otp, OtpRateLimits limits,
    ILogger<RequestCode> log, HttpContext http, CancellationToken ct) =>
{
    // Counted before the lookup and for unknown addresses too, so the answer does not show whether the account
    // exists. An address the normalizer rejects gets 400, whether or not an account has it.
    string key;
    try
    {
        key = limits.AddressKey(body.Email, Purposes.PasswordReset);
    }
    catch (ArgumentException)
    {
        return Results.BadRequest("Enter a valid email address.");
    }

    if (limits.TryRequestCode(key) is { } retryAfter)
        return OtpRateLimits.TooManyRequests(http, retryAfter);

    var account = await Accounts.Find(db, body.Email, ct);
    if (account is null)
        return Results.Ok();

    try
    {
        // The stored address, not the string the caller typed.
        await otp.RequestAsync(account.Email, Purposes.PasswordReset, ct);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        log.LogWarning("Recovery code for account {AccountId} was not sent: {Error}", account.Id, e.GetType().Name);
    }

    return Results.Ok();
}).RequireRateLimiting(OtpRateLimits.RequestPerClient);

app.MapPost("/recovery/reset-password", async (
    ResetPassword body, AppDbContext db, IEmailOtpService otp, IPasswordHasher<Account> hasher,
    ILogger<ResetPassword> log, CancellationToken ct) =>
{
    // Checking the new password first reveals nothing about the account.
    if (body.NewPassword.Length < 12)
        return Results.BadRequest("Use at least 12 characters.");

    var account = await Accounts.Find(db, body.Email, ct);
    if (account is null || !await CodeIsValid(otp, account, body.Code, log, ct))
        return Results.BadRequest("Invalid or expired code.");   // one answer for every failure

    // The code is used up now. Verifying and changing the password are not one transaction: if the change
    // fails, the user requests a new code.
    try
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        account.PasswordHash = hasher.HashPassword(account, body.NewPassword);
        account.SecurityStamp = Guid.NewGuid().ToString("N");   // ends the account's other sessions
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        log.LogError("Password of account {AccountId} was not changed: {Error}", account.Id, e.GetType().Name);
        return Results.Problem("Your password was not changed. Request a new code.",
            statusCode: StatusCodes.Status500InternalServerError);
    }

    return Results.Ok();
}).RequireRateLimiting(OtpRateLimits.ResetPerClient);

// Password sign-in, so the sample can show that a reset ends older sessions.
app.MapPost("/account/sign-in", async (
    SignIn body, AppDbContext db, IPasswordHasher<Account> hasher, HttpContext http, CancellationToken ct) =>
{
    var account = await Accounts.Find(db, body.Email, ct);
    if (account is null
        || hasher.VerifyHashedPassword(account, account.PasswordHash, body.Password) == PasswordVerificationResult.Failed)
        return Results.BadRequest("Wrong email or password.");

    await http.SignInAsync(Sessions.Create(account));
    return Results.Ok();
}).RequireRateLimiting(OtpRateLimits.SignInPerClient);

app.MapGet("/account/me", (ClaimsPrincipal user) => Results.Ok(user.FindFirstValue(ClaimTypes.NameIdentifier)))
    .RequireAuthorization();

// Shows the "mail" while you try the sample. Never expose codes outside development.
if (app.Environment.IsDevelopment())
    app.MapGet("/dev/outbox", (Outbox outbox) => outbox.Messages);

app.Run();

static async Task<bool> CodeIsValid(
    IEmailOtpService otp, Account account, string code, ILogger log, CancellationToken ct)
{
    try
    {
        // The stored address again, so the code only works for the account it was sent to.
        var result = await otp.VerifyAsync(account.Email, code, Purposes.PasswordReset, ct);
        return result.Succeeded;
    }
    catch (EmailOtpConcurrencyException)
    {
        // Transient. Answer like a wrong code: a different answer would show that the account exists.
        log.LogWarning("Recovery code for account {AccountId} could not be checked: conflict", account.Id);
        return false;
    }
}

public static class Purposes
{
    // Separate from "login": a sign-in code cannot reset a password, and the other way round.
    public const string PasswordReset = "password-reset";
}

// JSON bodies, not query strings: URLs end up in access logs.
public sealed record RequestCode(string Email);
public sealed record ResetPassword(string Email, string Code, string NewPassword);
public sealed record SignIn(string Email, string Password);

public partial class Program;
