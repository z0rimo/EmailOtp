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
