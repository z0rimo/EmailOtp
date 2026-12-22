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

## Test

```bash
dotnet test samples/Samples.slnx
```

To run against another build of the packages, add `-p:EmailOtpVersion=<version>` and, for a local folder,
`--source <folder> --source https://api.nuget.org/v3/index.json` to `dotnet restore`.
