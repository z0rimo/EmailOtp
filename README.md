# EmailOtp

[![NuGet](https://img.shields.io/nuget/v/Zolab.EmailOtp)](https://www.nuget.org/packages/Zolab.EmailOtp)

**English** | [한국어](https://github.com/z0rimo/EmailOtp/blob/main/README.ko.md)

**Email magic code (one-time password) for passwordless login in ASP.NET Core.**

EmailOtp generates a short-lived code, hands it to your email sender, and verifies it once: the "we emailed you a
6-digit code" pattern.

- **Single use**: a code is consumed atomically, even when requests run in parallel.
- **Attempt limit**: a code is locked after 5 wrong guesses by default.
- **Hashed storage**: codes are stored as HMAC-SHA256 with a server-side secret, never as plaintext.
- **EF Core storage**: tested on SQL Server, PostgreSQL and SQLite. PostgreSQL 15 to 18 are supported; see
  [database compatibility](https://github.com/z0rimo/EmailOtp/blob/main/docs/INDEX.md#database-compatibility).
- **Send it your way**: `RequestAsync` sends the mail for you, or [issue the code and send it from a worker](https://github.com/z0rimo/EmailOtp/blob/main/docs/usage.md#issuing-and-delivering-separately).

It is **not** TOTP/HOTP (`Otp.NET`, Google Authenticator), and it does not create users or issue tokens. If you already
use ASP.NET Core Identity, its email token provider may be enough; see [how they differ](https://github.com/z0rimo/EmailOtp/blob/main/docs/design.md).

## Install

```bash
dotnet add package Zolab.EmailOtp                 # storage-agnostic core
dotnet add package Zolab.EmailOtp.EntityFramework # EF Core storage adapter
```

The package IDs start with `Zolab.`, but the namespaces do not:

| Package ID                       | Namespace                  |
|----------------------------------|----------------------------|
| `Zolab.EmailOtp`                 | `EmailOtp`                 |
| `Zolab.EmailOtp.EntityFramework` | `EmailOtp.EntityFramework` |

Target frameworks: **net8.0, net9.0, net10.0**.

You also need an EF Core database provider. Use the major version that matches your target framework; without
`--version`, NuGet picks the newest one, which may not support it:

```bash
dotnet add package Microsoft.EntityFrameworkCore.Sqlite --version "10.*" # net10.0; "9.*" for net9.0, "8.*" for net8.0
```

## Quickstart (ASP.NET Core + EF Core)

These three files are a complete app. Start from `dotnet new web -f net10.0` and the packages above.

**1. `AppDbContext.cs` — map the entity on your DbContext:**

```csharp
using EmailOtp.EntityFramework;
using Microsoft.EntityFrameworkCore;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.AddEmailOtp();   // adds the EmailOtpChallenges table
}
```

**2. `SmtpOtpSender.cs` — implement delivery:**

```csharp
using EmailOtp;

public sealed class SmtpOtpSender : IEmailOtpSender
{
    public Task SendAsync(string email, string code, string purpose, CancellationToken cancellationToken = default)
    {
        // send `code` to `email` however you like; don't log it
        return Task.CompletedTask;
    }
}
```

**3. `Program.cs` — register and use it:**

```csharp
using EmailOtp;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite("Data Source=app.db"));

builder.Services
    .AddEmailOtp(o => o.Secret = builder.Configuration["EMAILOTP_PEPPER"]!)
    .UseEntityFramework<AppDbContext>()
    .AddSender<SmtpOtpSender>();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();   // development only; use a migration in production

app.MapPost("/auth/request-code", async (RequestCode body, IEmailOtpService otp, CancellationToken ct) =>
{
    await otp.RequestAsync(body.Email, cancellationToken: ct);
    return Results.Ok();   // don't reveal whether the address exists
});

app.MapPost("/auth/verify-code", async (VerifyCode body, IEmailOtpService otp, CancellationToken ct) =>
{
    var result = await otp.VerifyAsync(body.Email, body.Code, cancellationToken: ct);
    if (!result.Succeeded)
        return Results.BadRequest("Invalid or expired code.");   // keep it generic

    // ↓ your application's job — EmailOtp stops here
    // var user = await users.GetOrCreateAsync(result.Email);
    // var jwt  = tokens.Issue(user);
    return Results.Ok();
});

app.Run();

// In the JSON body, not the query string: URLs end up in access logs.
public sealed record RequestCode(string Email);
public sealed record VerifyCode(string Email, string Code);
```

**4. Run it with a pepper of at least 16 bytes** (from an env var or secret store, never the DB):

```bash
EMAILOTP_PEPPER="$(openssl rand -base64 32)" dotnet run
```

Keep the same value across restarts and instances; codes issued under another pepper don't verify.

Runnable samples with tests: a [minimal API](https://github.com/z0rimo/EmailOtp/tree/main/samples/MinimalApi) with rate limits, and a
[password reset](https://github.com/z0rimo/EmailOtp/tree/main/samples/AccountRecovery) that keeps accounts private.

## Before you go to production

- **Add rate limiting** to both endpoints, by email, IP and other abuse signals. The attempt limit protects a single
  code; it does not stop request spam. See [Rate limits](https://github.com/z0rimo/EmailOtp/blob/main/docs/rate-limits.md).
- **Call EmailOtp outside your own transactions.** A rollback would make a used code work again and forget wrong
  guesses. From 0.3.0 such calls are refused; on PostgreSQL, a transaction opened without EF Core is not detected.
  See [transactions](https://github.com/z0rimo/EmailOtp/blob/main/docs/usage.md#transactions).
- **Keep responses generic.** Don't show `FailureReason` or `RemainingAttempts` to users, and
  [handle the exceptions](https://github.com/z0rimo/EmailOtp/blob/main/docs/usage.md#exceptions-to-handle).
- **Compare the email exactly** when you look up the account: a database collation may return a different address.
- **Check your `DbContext`.** `SaveChanges` overrides or interceptors that hide conflicts or skip saves can break single
  use and the attempt limit. See [provider notes](https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md).
- **On PostgreSQL with 0.2.2 or earlier**, pass an index filter: `modelBuilder.AddEmailOtp(activeIndexFilter: "\"Status\" = 0")`.
  From 0.3.0 it is chosen for PostgreSQL; passing it still works.
- **On PostgreSQL, keep `Email` and `Purpose` plain**: no `citext` and no nondeterministic collation. From 0.3.0 such a
  table stops requests. See the [schema check](https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-postgresql).
- **Call `PurgeExpiredAsync`** on `IEmailOtpStore` from a periodic job to delete expired codes.

The [security notes](https://github.com/z0rimo/EmailOtp/blob/main/docs/design.md#security) explain the reasons.

## Configuration (`EmailOtpOptions`)

| Option                            | Default      | Notes |
|-----------------------------------|--------------|-------|
| `Secret`                          | *(required)* | HMAC pepper. ≥16 bytes. Keep out of the database. |
| `CodeLength`                      | `6`          | 4–12 digits. |
| `Expiry`                          | `10 min`     | Code lifetime. |
| `MaxAttempts`                     | `5`          | Wrong guesses before the challenge is locked. |
| `NormalizeEmailToLowerInvariant`  | `true`       | Lower-case the email during normalization. |
| `MaxEmailLength`                  | `320`        | Rejects longer emails. 3–320. |
| `MaxPurposeLength`                | `64`         | Rejects longer purposes. 1–64. |
| `HashFormat`                      | `V1`         | Format of new codes. See [hash format and secret rotation](https://github.com/z0rimo/EmailOtp/blob/main/docs/usage.md#hash-format-and-secret-rotation). |
| `SecretKeyId`                     | `1`          | Id of `Secret`, 1–255. |
| `PreviousSecrets`                 | *(empty)*    | Secrets that still verify older codes. At most 8. |

Invalid configuration (e.g. a missing/short pepper) fails fast at startup via `ValidateOnStart`.

## Purpose (multi-use)

`RequestAsync`/`VerifyAsync` take a `purpose` (default `"login"`). The same email can hold
independent codes per purpose — `"login"`, `"email-change"`, `"password-reset"`, etc. Purposes are case-sensitive.

## Documentation

- [Design and security](https://github.com/z0rimo/EmailOtp/blob/main/docs/design.md): the life of a code, and what is protected
- [Exceptions and transactions](https://github.com/z0rimo/EmailOtp/blob/main/docs/usage.md)
- [Providers and storage notes](https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md): tested databases, retries, indexes, column types
- [Extending](https://github.com/z0rimo/EmailOtp/blob/main/docs/extending.md): replace the store, sender, hasher, code generator or normalizer
- [Troubleshooting](https://github.com/z0rimo/EmailOtp/blob/main/docs/troubleshooting.md): common errors and their fixes
- [Full index](https://github.com/z0rimo/EmailOtp/blob/main/docs/INDEX.md)

## Upgrading

- **From 0.2.2:** on SQL Server, 0.3.0 needs a migration: `Email` and `Purpose` use a binary collation. To update
  first and migrate later, choose `DatabaseCollation`: it needs no migration but protects less.
- **From 0.2.1:** 0.2.2 fixes bugs. No migration is needed and the API is unchanged.
- **From 0.2.0 or earlier:** 0.2.1 fixed security problems. **Update every instance and don't roll back**; no
  migration is needed.

See the [upgrade notes](https://github.com/z0rimo/EmailOtp/blob/main/docs/upgrading.md).

## Contributing

See the [contributing guide](https://github.com/z0rimo/EmailOtp/blob/main/CONTRIBUTING.md).

## License

MIT
