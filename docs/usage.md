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
| `ArgumentException` | `IEmailOtpIssuer` | The ticket was not issued by this service provider, or the provider was disposed. See [issuing and delivering separately](#issuing-and-delivering-separately). |
| `InvalidOperationException` | `IEmailOtpIssuer` | Another confirmation or report with the same ticket is still running. Nothing is changed by this call. |

If you look up an account before calling `RequestAsync`, handle these so that the response stays the same whether
or not the account exists.

## Transactions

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
