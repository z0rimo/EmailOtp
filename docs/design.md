# Design and security

[Documentation index](INDEX.md) | [한국어](ko/design.md)

## Why not ASP.NET Core Identity or your own code?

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
`PendingDelivery → (DeliveryFailed | Expired | Superseded)` — and a filtered unique index plus an optimistic-concurrency token keep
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
  still-valid active code. Likewise, if a code requested later is already active, that code stays and the
  late one is not activated. Requests are ordered by the issuing instance's clock, so keep instance clocks in sync.
- Don't echo `FailureReason` **or** `RemainingAttempts` to end users — keep responses generic (see the
  [Quickstart](../README.md#quickstart-aspnet-core--ef-core)). Treat both as logging / metrics / internal-handling only.
- **Compare exactly in your own code too.** If you look up the account by the verified email, a database collation
  may return an account with a different address. Check that the stored address equals the verified one before you
  sign the user in.
- **Treat EF Core logs as personal data.** On SQL Server, when two first requests for the same address run at the
  same time, EF Core logs the conflict before EmailOtp retries it, and that message can contain the email address.

> **Rate limiting is your responsibility.** The per-challenge attempt cap stops guessing a *single* code; it
> does **not** stop request spam, repeated challenge replacement, distributed abuse, or endpoint flooding.
> Add application-level throttling on both the request and verify endpoints, keyed by email, IP, and any
> broader abuse signals, before exposing this publicly. See [Rate limits](rate-limits.md).
