# Samples

These projects use the **published** packages from nuget.org, the way your application would.

| Sample | Shows |
|--------|-------|
| [`MinimalApi`](MinimalApi) | Emailed sign-in codes in a minimal API with SQLite: registration, generic failure responses, rate limits per address and per client, and 503 for transient conflicts |
| [`AccountRecovery`](AccountRecovery) | Password reset by emailed code: the same answer whether or not the account exists, codes sent to and checked against the stored address, a separate purpose, and older sessions ended after the reset. See its [README](AccountRecovery/README.md) |

## Run `MinimalApi`

Requires the .NET 10 SDK.

```bash
cd samples/MinimalApi
export EMAILOTP_PEPPER="$(openssl rand -base64 32)"
ASPNETCORE_ENVIRONMENT=Development dotnet run --urls http://localhost:5080
```

In another terminal:

```bash
curl -i http://localhost:5080/auth/request-code -H "Content-Type: application/json" -d '{"email":"you@example.com"}'
curl http://localhost:5080/dev/outbox   # development only: shows the code instead of mailing it
curl -i http://localhost:5080/auth/verify-code -H "Content-Type: application/json" -d '{"email":"you@example.com","code":"<code>"}'
```

The sample stops after the code is verified. Looking up the user and signing them in is your application's job.

## Rate limits

Both samples limit code requests per address (3 in 10 minutes) and calls per client address (per minute). These
numbers are for the samples, not recommendations; size them for your application.

- **Per address,** the counter is keyed by an HMAC-SHA256 of the purpose and the address as EmailOtp normalizes it
  (`IEmailOtpEmailNormalizer` from DI). Variants of one address, such as `USER@example.com` and ` user@example.com`,
  share a counter, and the address itself is not kept. An address the normalizer rejects gets `400` before
  anything is counted.
- **The HMAC secret** comes from the setting `OTP_RATE_LIMIT_SECRET`. It is separate from the EmailOtp pepper. If it
  is not set, a random secret is made at startup. That is enough here, because the counters are in memory and start
  again on every restart anyway. Don't put the secret in `appsettings*.json`.
- **A refused request** gets `429` with `Retry-After`: the seconds until the window of that address ends, rounded
  up. A window starts with the first code for the address. The per-client limit answers `429` without
  `Retry-After`.
- **The counters are bounded.** The check and the count happen under one lock, so parallel requests for one address
  cannot pass the limit. Ended windows are removed at most once a minute. At most 100,000 addresses are counted at
  once; above that, a new address gets `429` until the next cleanup makes room (fail closed), so a flood of random
  addresses cannot grow the memory without bound. `Retry-After` is then the time until that cleanup. Addresses
  already counted are not affected. This is the cost of failing closed: once the cap is reached, new addresses are
  refused until windows end and a cleanup removes them, so an attack that sends many addresses can briefly block new
  requests from real users. The per-client limit reduces this.
- **The counters live in memory, per instance.** With several instances, use a shared store or a limit in front of
  the application. Behind a proxy, configure forwarded headers first, or every client shares the proxy's address.

## Test

```bash
dotnet test samples/Samples.slnx
```

To run against another build of the packages, add `-p:EmailOtpVersion=<version>` and, for a local folder,
`--source <folder> --source https://api.nuget.org/v3/index.json` to `dotnet restore`.
