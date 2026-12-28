# Account recovery sample

A password reset by emailed code, as a minimal API with SQLite. It shows how to use EmailOtp in a recovery flow
without telling callers which addresses have an account.

**This is a sample.** The account model, password rules and cookie sessions are kept small so that the flow is easy
to read. It is not a complete account system: it has no registration, email confirmation, lockout, multi-factor
authentication or ASP.NET Core Identity integration. Use it as a reference for the order of the steps, not as code
to copy into production unchanged.

## Run it

Requires the .NET 10 SDK.

```bash
cd samples/AccountRecovery
export EMAILOTP_PEPPER="$(openssl rand -base64 32)"
ASPNETCORE_ENVIRONMENT=Development dotnet run --urls http://localhost:5081
```

In development the sample creates one account, `you@example.com`. The sample's sender does not send mail: it puts
each message in an in-memory outbox, and `/dev/outbox` shows it. The outbox is part of the sample, not of EmailOtp;
in your application, implement `IEmailOtpSender` with your mail service. In another terminal:

```bash
curl -i http://localhost:5081/recovery/request-code -H "Content-Type: application/json" -d '{"email":"you@example.com"}'
curl http://localhost:5081/dev/outbox   # development only: shows the code instead of mailing it
curl -i http://localhost:5081/recovery/reset-password -H "Content-Type: application/json" \
  -d '{"email":"you@example.com","code":"<code>","newPassword":"<at least 12 characters>"}'
```

Run the tests with `dotnet test samples/Samples.slnx`.

## What the sample does

1. **Request.** The app looks up the account. If there is one, it requests a code for the **address stored on the
   account**, not the string the caller typed. Either way it answers `200` with the same body and headers.
2. **Reset.** The app checks the new password, looks up the account again and verifies the code against the stored
   address. The code works only for the account it was sent to. Every failure gets the same `400`.
3. **Change.** After the code is verified, the app changes the password hash and the account's security stamp in a
   transaction. Sessions signed in with the old stamp are rejected on their next request.

Codes use the purpose `"password-reset"`, so a sign-in code cannot reset a password.

`/account/sign-in` (email and password) and `/account/me` exist only so that the tests can show older sessions
ending. They have no lockout, no attempt limit per account and no multi-factor step; those are out of scope here.

## Who does what

| EmailOtp | The application |
|---|---|
| Issues the code and hands it to your sender | Looks up the account and decides whether to request a code |
| Stores only a hash of the code | Gives the same answer whether or not the account exists |
| Verifies it once, within its lifetime | Limits code requests per address, and requests and attempts per client |
| Limits wrong guesses for one code | Hashes the password (`PasswordHasher<T>` here) |
| | Ends older sessions (the security stamp here) |
| | Keeps codes, passwords and addresses out of its logs |

## Limits of this sample

**Verifying the code and changing the password are not one transaction.** A successful `VerifyAsync` uses up the
code before the password changes. If the change then fails, the password stays as it was and the code cannot be
used again: the sample answers `500` and asks the user to request a new code. Do not verify inside the transaction
that changes the password; a rollback would also undo the use of the code and the count of wrong guesses. See
[Transactions](../../docs/usage.md#transactions).

**Response times can differ.** The sample sends mail only when the account exists, inside the request, so a caller
who measures response times may be able to tell the two cases apart. The sample makes the status, body and headers
the same; it does not make the timing the same, and the timing was not measured. To close this gap, hand the work to
a background queue: answer at once, and look up the account and request the code in a separate job. EmailOtp does
not provide such a queue; it is part of your application.

**Rate limits live in memory.** With several instances, use a shared store or a limit in front of the application.
Behind a proxy, configure forwarded headers first, or every client shares the proxy's address. The per-address limit
also counts unknown addresses, so its `429` does not show whether an account exists. How the keys are made and the
setting `OTP_RATE_LIMIT_SECRET` are described in [Rate limits](../README.md#rate-limits).

**Sessions.** The stamp check reads the database on every authenticated request. ASP.NET Core Identity does the
same job with a configurable interval.
