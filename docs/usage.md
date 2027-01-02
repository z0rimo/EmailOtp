# Exceptions and transactions

[Documentation index](INDEX.md) | [한국어](ko/usage.md)

## Exceptions to handle

`VerifyAsync` reports a wrong, expired or used code in its result. These cases throw instead:

| Exception | From | When |
|-----------|------|------|
| `ArgumentException` | both | The email or purpose is empty, too long, or the email has no `@`. The email returned by a custom normalizer starts or ends with white space. |
| `ArgumentException` | `RequestAsync` | The email or purpose comes back from the database changed; see [column types](providers.md). No mail is sent. |
| `InvalidOperationException` | both | Your `DbContext` did not write the change, or the new row could not be read back because reads go to a [replica that lags behind](providers.md). Fix the configuration; retrying does not help. |
| `EmailOtpSchemaException` | `RequestAsync` | On SQL Server, the table does not have the structure the mapping expects, for example a migration was not applied. On PostgreSQL, the table could treat two different addresses as the same, for example with `citext` or a nondeterministic collation. No code is saved and no mail is sent. `Problem` says why; only `TransientError` may work when retried. See schema check on [SQL Server](providers.md#schema-check-on-sql-server) and [PostgreSQL](providers.md#schema-check-on-postgresql). It derives from `InvalidOperationException`. |
| `EmailOtpActivationException` | `RequestAsync` | The mail was sent but the code was not activated: delivery finished after the code's deadline, or a code requested later is already active. It derives from `EmailOtpConcurrencyException`. |
| `EmailOtpConcurrencyException` | both | A conflict persisted after the built-in retries. |
| Whatever your sender throws | `RequestAsync` | Delivery failed. The new code is not activated. |
| `InvalidOperationException` | `RequestAsync`, `VerifyAsync`, `IEmailOtpIssuer.IssueAsync` | `HashFormat = V2` or `PreviousSecrets` is set with a custom hasher, or with a custom store that does not implement `IEmailOtpHashMatchingStore`. Nothing is stored. Every request and verification fails until the configuration is fixed. See [hash format and secret rotation](#hash-format-and-secret-rotation). |
| `ArgumentException` | `IEmailOtpIssuer` | The ticket was not issued by this service provider, or the provider was disposed. See [issuing and delivering separately](#issuing-and-delivering-separately). |
| `InvalidOperationException` | `IEmailOtpIssuer` | Another confirmation or report with the same ticket is still running. Nothing is changed by this call. |

If you look up an account before calling `RequestAsync`, handle these so that the response stays the same whether
or not the account exists.

## Transactions

**Call EmailOtp outside your own transactions.** EmailOtp writes through your `DbContext`, so a rollback of your
transaction would also undo the attempt count and the use of the code: wrong guesses would stop counting, and a used
code would work again. From 0.3.0, EmailOtp checks for such a transaction before anything is stored or sent:

| Database | Calls refused with `InvalidOperationException` |
|---|---|
| SQL Server, SQLite | Inside a transaction opened through EF Core or a `TransactionScope`, and inside one opened without EF Core, for example on the connection or in SQL. Some of these fail with an error from the database client instead; either way nothing is stored. |
| PostgreSQL | Inside a transaction opened through EF Core or a `TransactionScope`. **EmailOtp cannot see a transaction opened without EF Core**, for example on the Npgsql connection or in SQL: a verification there can be undone by a rollback, and a request there can fail after the mail was sent. Never call EmailOtp inside one, and don't share the connection of its `DbContext` with code that opens such transactions. See [On PostgreSQL](upgrading.md#on-postgresql). |

Distributed transactions were not tested. There is no option to turn the check off. Verify first, then start your
transaction:

```csharp
var result = await otp.VerifyAsync(email, code, "password-reset", ct);
if (!result.Succeeded) return Results.BadRequest();

await using var tx = await db.Database.BeginTransactionAsync(ct);
// change the password, then commit
await tx.CommitAsync(ct);
```

If the later work fails, the code stays used and the user requests a new one. With a retrying execution strategy, EF
Core makes you wrap your own transaction in `CreateExecutionStrategy().ExecuteAsync(...)`; keep EmailOtp calls
outside that block.

The same applies to `RequestAsync`, `IssueAsync`, `ConfirmDeliveredAsync` and `ReportDeliveryFailedAsync`: call them
before or after your transaction. To send a code as part of a transaction, see
[Calls inside your own transaction](upgrading.md#calls-inside-your-own-transaction).

## Issuing and delivering separately

`RequestAsync` sends the mail while the request waits. To send it elsewhere, for example from a background worker in
the same process, use `IEmailOtpIssuer`, which `AddEmailOtp` registers. It needs no `IEmailOtpSender`.

```csharp
public sealed record OtpMail(EmailOtpIssuedCode Issued);

// In the request: issue the code and hand it to a worker in the same process.
var issued = await issuer.IssueAsync(email, "login", ct);
await channel.Writer.WriteAsync(new OtpMail(issued), ct);

// In the worker: send the mail, then tell EmailOtp how it went.
await foreach (var item in channel.Reader.ReadAllAsync(ct))
{
    try
    {
        await mail.SendAsync(item.Issued.Email, item.Issued.RevealCode(), ct);
        var outcome = await issuer.ConfirmDeliveredAsync(item.Issued.Ticket, ct);
        // outcome.Status is NotActivated if the deadline passed or a code issued later is active.
    }
    catch (MailException)
    {
        await issuer.ReportDeliveryFailedAsync(item.Issued.Ticket, ct);
    }
}
```

- **`IssueAsync`** stores the code without activating it. The code that is active stays valid. Send the mail to
  `Issued.Email`, the normalized address. The code is returned by `RevealCode()`, a method, so serializers and
  `ToString()` leave it out. Don't log it.
- **`ConfirmDeliveredAsync`** activates the code and replaces the one that was active, as `RequestAsync` does after
  sending. If `DeliveryDeadline` has passed or a code issued later is already active, the result is `NotActivated`
  and the active code stays. `Activated` means the confirmation was accepted. Calling it again with the same ticket
  returns the same result, even if the code was used, locked or replaced in between.
- **`ReportDeliveryFailedAsync`** ends the code; the code that was active stays valid. After a successful
  confirmation it does nothing, so a confirmed code is never turned off by a late report.
- **After an exception** (a cancellation or a database error), the call may or may not have been committed. Calling
  it again with the same ticket is safe. A retried confirmation can return `NotActivated` if the code was used or
  replaced in between. A report after a confirmation that threw ends the code even if that confirmation was
  committed; the user then requests a new one.
- **A code that is never confirmed** cannot be verified. It ends at its `DeliveryDeadline` (issue time plus `Expiry`) and
  `PurgeExpiredAsync` deletes it.
- Two calls with the same ticket at the same time: the second throws `InvalidOperationException`.

The ticket only works in the process that issued it, with the same root `IServiceProvider`: you can pass it between
scopes, for example from the request to the worker, but another service provider, another process, another instance
of your application or a restart rejects it with `ArgumentException`. It has no public data and cannot be serialized.
It is a contract between your code and EmailOtp, not a protection against other code in the same process. The methods
of `IEmailOtpStore` that activate or end a code are for store implementations; use `IEmailOtpIssuer`.

Not supported:

- Passing a ticket to another process, another instance or a later run of your application. A queue that outlives the
  process should hold what to send (the address and the purpose), not the code: when the worker picks the item up, it
  calls `IssueAsync` and sends the new code.
- Automatic resending, and delivering exactly once. The library sends nothing here; how often a code is mailed is up
  to you. A code can be mailed more than once before it is confirmed.
- Storing the code in plain text. EmailOtp stores only its hash.

## Hash format and secret rotation

EmailOtp stores a code only as an HMAC-SHA256 hash keyed with `Secret`. Two settings, both off by default, let you
change how new codes are hashed and replace the secret without breaking codes in progress.

```csharp
builder.Services.AddEmailOtp(o =>
{
    o.Secret = builder.Configuration["EmailOtp:Secret"]!;   // the secret new codes use
    o.SecretKeyId = 2;                                     // its id, 1–255; never reuse an id
    o.HashFormat = EmailOtpHashFormat.V2;
    o.PreviousSecrets.Add(new EmailOtpPreviousSecret(1, builder.Configuration["EmailOtp:PreviousSecret"]!));
});
```

In `appsettings.json` the previous secrets are an array of `{ "KeyId": 1, "Secret": "..." }`.

- **`HashFormat`**: `V1`, the default, is the format of 0.2.x. `V2` also binds the hash to a random value made for
  each code, to the email and to the purpose, and records the key id. Verification accepts both formats whatever this
  is set to, so you can switch back to `V1` at any time; codes in progress keep working.
- **`PreviousSecrets`**: secrets that still verify the codes made with them, but are not used for new codes. At most 8.
  Each follows the same rule as `Secret` (at least 16 bytes). Their key ids must differ from each other and from
  `SecretKeyId`.

Both need the built-in hasher and a store that implements `IEmailOtpHashMatchingStore`, which the Entity Framework
Core store does. With a custom `IEmailOtpHasher`, or a custom store that does not implement it, `RequestAsync`,
`VerifyAsync` and `IssueAsync` throw `InvalidOperationException` and nothing is stored: sign-in stops until the
configuration is fixed. With the defaults, custom hashers and stores work as before.

### Turning it on

1. Update **every** instance of the application to this version, keeping the defaults. Earlier versions treat a `V2`
   code as wrong, use up an attempt and know only `Secret`.
2. Set `HashFormat = V2`. New codes use it; existing codes keep working.
3. Rotate secrets whenever you need to, as below. This does not depend on step 2.

### Rotating a secret

| | Planned rotation | A secret leaked or may have leaked |
|---|---|---|
| What to do | Put the new secret in `Secret` with a new `SecretKeyId`. Move the old one to `PreviousSecrets` with its old id. | Remove the leaked secret from `Secret` and `PreviousSecrets` at once. Use a new secret with a new id. |
| Codes in progress | Keep working. | Codes made with the leaked secret become wrong guesses; users request a new code. |
| When to remove the old secret | Twice `Expiry` (20 minutes by default) after every instance uses the new configuration. Not later: an old secret kept longer is exposed longer. If you changed `Expiry`, count with the larger value. | — |

A code made with an unknown key id, a removed secret or a hash that cannot be read is a wrong guess: it counts as an
attempt, and nothing else tells it apart. Don't give a new secret an id you used before.

### Rolling back

- Switching from `V2` to `V1` is safe.
- If you go back to 0.2.x, codes made with `V2` or with a secret 0.2.x does not have become wrong guesses. To avoid
  that, set `HashFormat = V1` and keep the secret 0.2.x will use in `Secret`, wait twice `Expiry`, then roll back.
