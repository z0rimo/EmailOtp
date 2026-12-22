# EmailOtp

**English** | [한국어](README.ko.md)

**Email magic code (one-time password) for passwordless login in ASP.NET Core.**

[Documentation index](https://github.com/z0rimo/EmailOtp/blob/main/docs/INDEX.md)

> ⚠️ This is **not** TOTP/HOTP (e.g. `Otp.NET`, Google Authenticator). There is no shared
> secret and no time-window algorithm. Instead, the server **generates a short-lived code,
> delivers it (email/SMS/your choice), and manages its full lifecycle** in your database —
> the "we emailed you a 6-digit code" pattern used by Slack, Notion, etc.

## Why

ASP.NET Core Identity can email a short code through its email token provider, but that code is computed
from the clock and the user's security stamp: nothing records that it was issued or used, and it needs an
Identity user. If you already use Identity and that is enough, use it. Rolling your own stored code usually
misses the parts that matter: **atomic single-use consumption**, **brute-force attempt caps
under concurrency**, and **safe hashing of a tiny code space**. EmailOtp packages exactly
that, and nothing else — it does **not** create users or issue tokens. Verifying a code only
proves the person controls the inbox; what you do next (look up/create a user, issue a JWT or
cookie) stays your application's job.

## Model

EmailOtp keeps **one active challenge per `(email, purpose)` slot**. A new code is stored as
`PendingDelivery` and only **activated after it has been delivered**, superseding the previous code — so a
slot never has two live codes and an undelivered code is never verifiable. A challenge moves through a
small lifecycle — `PendingDelivery → Active → (Verified | Superseded | Expired | Locked)`, or
`PendingDelivery → DeliveryFailed` — and a filtered unique index plus an optimistic-concurrency token keep
the single-active invariant under concurrent requests.

Email and purpose are compared **exactly**. The email is normalized first (trimmed and, by default, lower-cased);
the purpose is used as given, so `"Login"` and `"login"` are different. A code verifies only for the email and
purpose it was issued for, even if the database collation treats another value as equal.

## Security

- Codes are stored as **HMAC-SHA256 with a server-side pepper**, never as plaintext or a bare
  SHA-256. A 6-digit code has only 1,000,000 possibilities — a keyless hash is trivially
  reversible from a database dump. The pepper (kept **outside** the database, e.g. an env var)
  blocks that.
- **Single-use**: a verified code is consumed atomically (optimistic concurrency), so it can't
  be replayed or double-spent under a race.
- **Attempt cap**: wrong guesses are counted with a compare-and-set; reaching the cap immediately
  **locks** the challenge, so the cap holds even under concurrent submissions.
- **Crash-safe issuance / no code left behind**: a new code is stored as `PendingDelivery` and isn't
  verifiable until delivery succeeds, at which point it's atomically activated. A crash or delivery failure
  before activation leaves the previous code intact and never activates an undelivered one; abandoned
  pending rows expire and are removed by `PurgeExpiredAsync`. If delivery is so slow that the pending code's
  delivery deadline has passed, activation is rejected (the pending expires) rather than superseding a newer,
  still-valid active code.
- Don't echo `FailureReason` **or** `RemainingAttempts` to end users — keep responses generic (see
  below). Treat both as logging / metrics / internal-handling only.
- **Compare exactly in your own code too.** If you look up the account by the verified email, a database collation
  may return an account with a different address. Check that the stored address equals the verified one before you
  sign the user in.
- **Treat EF Core logs as personal data.** On SQL Server, when two first requests for the same address run at the
  same time, EF Core logs the conflict before EmailOtp retries it, and that message can contain the email address.

> **Rate limiting is your responsibility.** The per-challenge attempt cap stops guessing a *single* code; it
> does **not** stop request spam, repeated challenge replacement, distributed abuse, or endpoint flooding.
> Add application-level throttling on both the request and verify endpoints, keyed by email, IP, and any
> broader abuse signals, before exposing this publicly.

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

### Exceptions to handle

`VerifyAsync` reports a wrong, expired or used code in its result. These cases throw instead:

| Exception | From | When |
|-----------|------|------|
| `ArgumentException` | both | The email or purpose is empty, too long, or the email has no `@`. |
| `ArgumentException` | `RequestAsync` | The email or purpose comes back from the database changed; see [column types](#providers--storage-notes). No mail is sent. |
| `InvalidOperationException` | both | Your `DbContext` did not write the change, or the new row could not be read back because reads go to a [replica that lags behind](#providers--storage-notes). Fix the configuration; retrying does not help. |
| `EmailOtpConcurrencyException` | both | A conflict persisted after the built-in retries, or delivery finished after the code's deadline. |
| Whatever your sender throws | `RequestAsync` | Delivery failed. The new code is not activated. |

If you look up an account before calling `RequestAsync`, handle these so that the response stays the same whether
or not the account exists.

### Transactions

**Don't call `VerifyAsync` inside a transaction that may roll back.** EmailOtp writes through your `DbContext`, so a
rollback also undoes the attempt count and the use of the code: wrong guesses stop counting, and a used code works
again. Verify first, then start your transaction:

```csharp
var result = await otp.VerifyAsync(email, code, "password-reset", ct);
if (!result.Succeeded) return Results.BadRequest();

await using var tx = await db.Database.BeginTransactionAsync(ct);
// change the password, then commit
await tx.CommitAsync(ct);
```

If the later work fails, the code stays used and the user requests a new one. With a retrying execution strategy, EF
Core makes you wrap your own transaction in `CreateExecutionStrategy().ExecuteAsync(...)`; keep `VerifyAsync`
outside that block.

Don't call `RequestAsync` inside your own transaction either: it starts one itself, and fails after the mail was
sent.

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

Invalid configuration (e.g. a missing/short pepper) fails fast at startup via `ValidateOnStart`.

## Purpose (multi-use)

`RequestAsync`/`VerifyAsync` take a `purpose` (default `"login"`). The same email can hold
independent codes per purpose — `"login"`, `"email-change"`, `"password-reset"`, etc.

## Providers & storage notes

- **Tested databases:** CI on the `main` branch runs integration tests on net8.0, net9.0 and net10.0 against
  **SQL Server 2022** (with `READ_COMMITTED_SNAPSHOT` off and on), **PostgreSQL 17** (with the index filter shown
  below) and **SQLite**. They cover one-time use, replacement by a newer code, the attempt limit, and parallel
  requests and verifications. A release can only be published from a commit that passed them.
  **Other databases and versions are untested**: they may work, but that is unverified.
- **Retrying execution strategies** such as `EnableRetryOnFailure` work (tested on SQL Server and PostgreSQL). After
  a transient fault only the database step that follows the mail is repeated, so the mail is not sent again. Don't
  wrap `RequestAsync` in your own `CreateExecutionStrategy().ExecuteAsync(...)`: that repeats the whole call,
  including the mail. If you gave EmailOtp a separate context without retries because of 0.2.0, it keeps working but
  is no longer needed.
  Known limitation: if the connection drops while `VerifyAsync` is saving, a retrying strategy can use up a correct
  code and still return `NotFound`, or count one wrong guess as two. The user can request a new code.
  Known limitation: `VerifyAsync` checks the expiry before it saves. If that save has to wait for a lock, a correct
  code can still be accepted after it expired, by as long as the save waited.
- **Concurrent issuance:** activation supersedes the old code and promotes the new one **atomically in one
  transaction** (a rollback restores the old active if anything fails, so a failed replacement never leaves the
  slot with no code). On SQLite the transaction is **`BEGIN IMMEDIATE`**, which takes write ownership at BEGIN
  so two overlapping same-slot activations serialize there instead of hitting the shared→exclusive lock-upgrade
  deadlock — and the delivery-deadline check is evaluated after that write ownership is held. Tested on
  SQLite (overlapping activations and rollback). Other providers use a normal transaction. Parallel
  requests for one address are tested on SQL Server and PostgreSQL. The deadline is checked again right before the
  commit, so an activation that waited for a lock past it is rolled back and the current code stays; this is tested
  on SQL Server and PostgreSQL. Recognized transient-lock / concurrency conflicts are
  retried (bounded, with jitter); a persistent conflict surfaces as a transient `EmailOtpConcurrencyException`
  (retry the request).
- **Single-active-slot** is enforced by a **filtered unique index** on `(Email, Purpose) WHERE [Status] = 0`.
  This requires a provider that supports partial/filtered unique indexes — SQLite and SQL Server emit it as
  written. PostgreSQL supports partial indexes but quotes identifiers differently, so pass a
  provider-appropriate filter:
  ```csharp
  modelBuilder.AddEmailOtp(activeIndexFilter: "\"Status\" = 0"); // e.g. PostgreSQL
  ```
  The index uses the database collation. If the collation treats two different addresses as equal, they share one
  slot: requesting a code for one replaces the active code of the other, although neither code verifies for the
  other address. Don't key rate limits on the exact email string alone; also use the client IP or another signal.
- **Column types:** the database must return the email and purpose exactly as they were saved. The default mapping
  does. If you changed it so that a value comes back different, `RequestAsync` throws `ArgumentException` before the
  mail is sent. Examples are a non-Unicode column (`varchar` on SQL Server) that cannot hold every character of the
  address, a fixed-length column that pads the value, and a value converter that changes its casing.
- **Read from the primary database.** `RequestAsync` reads the new row back before sending the mail. If your
  application sends queries to a read replica that lags behind, `RequestAsync` can throw `InvalidOperationException`
  and send no mail. The message then points to `SaveChanges` overrides, which are not the cause in this case.
- **Concurrency token:** `RowVersion` is an **application-managed** token — the store rotates it on every
  write. It deliberately does **not** rely on SQL Server's auto-updating `rowversion`, so optimistic
  concurrency works the same on providers without one (e.g. SQLite).
- **`SaveChanges` overrides and interceptors:** single use and the attempt limit rely on EF Core reporting what was
  really saved. They are **not guaranteed** if your `DbContext` or an interceptor
  - suppresses concurrency exceptions (for example in `ThrowingConcurrencyExceptionAsync`),
  - skips a save or rolls it back, and still reports success,
  - resolves a conflict by overwriting the row with its own values ("client wins"),
  - reloads the EmailOtp row in an interceptor once the save has started, or
  - gives `RowVersion` predictable values, such as a counter, and also skips saves or rolls them back.

  Catching the conflict in a `SaveChangesAsync` override, reloading the rows and saving again is fine, except with
  such predictable values. If one of these applies to your application, give EmailOtp its own `DbContext` without
  that behavior.
- **`PurgeExpiredAsync(now)`** is a **maintenance cleanup, not audit-log retention**. It deletes every
  challenge with `ExpiresAt <= now` regardless of status (including expired-but-active rows); non-expired
  rows are kept. Run it periodically from a background job, and record an audit trail separately if you
  need history.

## Upgrading from 0.2.0 or earlier

Version 0.2.1 fixes security problems; the [changelog](https://github.com/z0rimo/EmailOtp/blob/main/CHANGELOG.md)
describes them. No migration is needed.

**Update every instance.** You are fully protected once all of them run 0.2.1 and the codes issued before
that have expired (10 minutes by default). Until then, an older instance does not protect the codes it verifies, and
a code that was already used there may work once more on 0.2.1. Don't roll back.

To avoid the wait, delete the active codes (the rows with `Status = 0` in `EmailOtpChallenges`) after the last older
instance has stopped. Every user with an unused code then has to request a new one. The security advisories linked
from the changelog have the details.

On a case-insensitive database, these used to verify and now return `NotFound`:

- the email is typed with different casing than when the code was requested, and `NormalizeEmailToLowerInvariant` is
  `false` or your own normalizer keeps the casing
- the code is requested with one casing of the purpose and verified with another, such as `"Login"` and `"login"`

Keep the default normalization, and define each purpose once as a constant.

## Extensibility

Everything is an interface with a sensible built-in default. The default implementations are internal and
registered for you by `AddEmailOtp()` / `UseEntityFramework()`; to swap one, register your own implementation
of the interface (a later registration wins).

| Interface                   | Built-in default                          | Swap for… |
|-----------------------------|-------------------------------------------|-----------|
| `IEmailOtpStore`            | EF Core (`UseEntityFramework<TContext>`)  | Dapper, Redis, … |
| `IEmailOtpSender`           | *(you provide)*                           | SMTP, SES, SMS, console |
| `IEmailOtpCodeGenerator`    | numeric code                              | alphanumeric, custom length |
| `IEmailOtpHasher`           | HMAC-SHA256 + pepper                       | custom KDF |
| `IEmailOtpEmailNormalizer`  | trim + lower-invariant                    | custom normalization |

`IEmailOtpStore` also exposes `PurgeExpiredAsync(now)` for periodic cleanup of expired rows. If you write your own
store, `VerifyAsync` must compare email and purpose exactly, and `CreatePendingAsync` must throw if it cannot store
them exactly as given.

## Contributing

See the [contributing guide](https://github.com/z0rimo/EmailOtp/blob/main/CONTRIBUTING.md).

## License

MIT
