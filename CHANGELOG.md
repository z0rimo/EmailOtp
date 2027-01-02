# Changelog

Changes to the `Zolab.EmailOtp` and `Zolab.EmailOtp.EntityFramework` packages. Both packages share one version number.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

## [0.3.0] - 2027-01-02

### Security

- Calls inside a database transaction that your application opened are now refused with `InvalidOperationException`, before anything is stored or sent. A rollback of such a transaction could undo counted wrong guesses and the use of a code. This applies on every database to transactions opened through EF Core or a `TransactionScope`, and on SQL Server and SQLite also to transactions opened without EF Core, for example on the connection or in SQL. There is no option to turn the check off. On SQL Server, each call makes one more round trip to the database (two for `RequestAsync`). Versions 0.1.0 to 0.2.2 are affected. See [calls inside your own transaction](docs/upgrading.md#calls-inside-your-own-transaction) and advisory [GHSA-93m3-74qr-pqvm](https://github.com/z0rimo/EmailOtp/security/advisories/GHSA-93m3-74qr-pqvm).
- **PostgreSQL: not fully fixed.** EmailOtp cannot see a transaction opened without EF Core, for example on the Npgsql connection or in SQL. Don't call EmailOtp inside one. Versions 0.1.0 and later, including 0.3.0, are affected, and there is no fixed version yet. Both advisories are for the package, so tools can show the PostgreSQL advisory on SQL Server and SQLite too. See [on PostgreSQL](docs/upgrading.md#on-postgresql) and advisory [GHSA-55w7-8pjp-6mh8](https://github.com/z0rimo/EmailOtp/security/advisories/GHSA-55w7-8pjp-6mh8).

### Added

- On SQL Server, a check of the table before each code is issued. If the table does not have the structure the mapping expects, for example after a migration was not applied, `RequestAsync` throws `EmailOtpSchemaException` and saves and sends nothing. Its `Problem` says why (`MigrationMissing`, `PermissionDenied`, `UnsupportedConfiguration` or `TransientError`), and `IsTransient` says whether retrying may work. It derives from `InvalidOperationException`, so a broad `catch (InvalidOperationException)` also catches it. See [schema check](docs/providers.md#schema-check-on-sql-server).
- On PostgreSQL, a check of the table before each code is issued. If `Email` or `Purpose` uses `citext` or a nondeterministic collation, or the unique index on them is not a valid B-tree index with deterministic key collations and a built-in operator class, `RequestAsync` throws `EmailOtpSchemaException` (`UnsupportedConfiguration`) and saves and sends nothing. No migration is needed. See [schema check](docs/providers.md#schema-check-on-postgresql).
- `IEmailOtpIssuer`, to send the mail yourself, for example from a background worker in the same process: `IssueAsync` stores a code without sending or activating it, `ConfirmDeliveredAsync` activates it after the mail was sent, and `ReportDeliveryFailedAsync` ends it. The ticket that proves the delivery works only in the service provider that issued it. `RequestAsync` is unchanged, and stores need nothing new. See [issuing and delivering separately](docs/usage.md#issuing-and-delivering-separately).
- `EmailOtpOptions.HashFormat`, `SecretKeyId` and `PreviousSecrets`, to hash new codes in a format that also binds a random value, the email and the purpose and records a key id (`V2`), and to replace the secret without breaking codes in progress. Both are off by default, so stored hashes stay as in 0.2.x. They need the built-in hasher and a store that implements the new `IEmailOtpHashMatchingStore`, as the EF Core store does; otherwise `RequestAsync` and `VerifyAsync` throw `InvalidOperationException`. Turn on `V2` only after every instance runs this version. See [hash format and secret rotation](docs/usage.md#hash-format-and-secret-rotation).
- `EmailOtpModelOptions.SqlServerComparison`. `DatabaseCollation` keeps the database collation of 0.2.x and needs no migration, but protects less than the default `Binary`. See [comparison modes](docs/providers.md#comparison-modes).
- `EmailOtpActivationException`, for a newly issued code that could not be made the active code. It derives from `EmailOtpConcurrencyException`, so existing handlers still catch it.
- `ModelBuilder.AddEmailOtp(Action<EmailOtpModelOptions>)` sets the table name and the index filter as options. A `null` action means the defaults, so `AddEmailOtp(null)` keeps its meaning when you recompile.

### Changed

- `EmailOtpConcurrencyException` is no longer sealed.
- `EmailOtpOptions.ToString()` lists the settings without `Secret` or the previous secrets, which are shown by key id, so logging the options object no longer prints the secret. The debugger shows the same text. Serializing the options, for example with `System.Text.Json`, is unchanged and still includes the secrets.
- SQL Server: `Email` and `Purpose` use a binary collation (`Latin1_General_100_BIN2`); a migration is required. See [Upgrading](docs/upgrading.md#from-022).
- On PostgreSQL, the index filter `"Status" = 0` is chosen automatically. A filter you pass is still used as given, and a schema made with the filter passed explicitly needs no migration. Other providers keep `[Status] = 0`.
- When two requests for the same email and purpose overlap and the earlier one finishes sending last, its code is no longer activated: the code requested later stays active, and `RequestAsync` throws `EmailOtpActivationException` for the earlier request. The order is the time each request started, by the clock of the instance that handled it, so keep the clocks of your instances in sync. With the same time, the code activated last stays, as before.
- An email returned by a custom `IEmailOtpEmailNormalizer` that starts or ends with white space (`char.IsWhiteSpace`) is rejected with `ArgumentException` by `RequestAsync` and `VerifyAsync`, before anything is stored or sent. The result is not trimmed. The default normalizer is not affected. See [Upgrading](docs/upgrading.md#from-022).
- Challenge ids are made from `RandomNumberGenerator` instead of `Guid.NewGuid()`, and are never `Guid.Empty`. The EF Core store throws `ArgumentException` for a pending challenge with an empty id, before anything is saved. No migration is needed.
- `RequestAsync` throws `EmailOtpActivationException` instead of `EmailOtpConcurrencyException` when delivery finished after the code's delivery deadline (also when that is found only after a rolled-back commit), or when the new code was ended, for example revoked, before its activation committed. A handler for `EmailOtpConcurrencyException` still catches it; code that compares the exact exception type (`ex.GetType() == typeof(EmailOtpConcurrencyException)`) does not.

### Fixed

- `PurgeExpiredAsync` no longer fails with `MissingMethodException` when an application on .NET 8 uses EF Core 9. EF Core 9 moved the method it calls, and the `net8.0` build of `Zolab.EmailOtp.EntityFramework` was compiled against EF Core 8. It still deletes with one statement and applies your query filters. Trimming and Native AOT are not tested.

## [0.2.2] - 2026-12-23

### Fixed

- If sending the code fails and marking it as undelivered fails as well, `RequestAsync` now throws the sending error instead of the database error. The code is never activated either way.
- An activation that had to wait for a database lock until after the code's delivery deadline is now rolled back: `RequestAsync` throws `EmailOtpConcurrencyException`, as it does when the deadline has already passed, and the current code stays active.
- EmailOtp no longer stops tracking `EmailOtpChallenge` rows that your own code loaded into the same `DbContext` when it replaces an active code. It only stops tracking the rows it loaded itself.

## [0.2.1] - 2026-12-22

**Update every instance.** You are fully protected once all of them run 0.2.1 and the codes issued before that have expired (10 minutes by default). Until then, a code that was already used on an older instance may work once more. No migration is needed. To avoid the wait, see [Upgrading](docs/upgrading.md#from-020-or-earlier).

### Security

Both problems affect `Zolab.EmailOtp.EntityFramework` 0.1.0 and 0.2.0.

- A code could be accepted for a different email address or purpose if the database treats the two as equal, as common case-insensitive SQL Server collations do for some characters, or if a non-Unicode column changed the address when it was saved. Email and purpose are now compared exactly, and no code is issued if the database stored either of them differently. ([GHSA-hgm5-gp5g-69qq](https://github.com/z0rimo/EmailOtp/security/advisories/GHSA-hgm5-gp5g-69qq))
- The attempt limit and single use were not enforced if the `DbContext` verifying a code did not track changes: `NoTracking`, `NoTrackingWithIdentityResolution`, or `AutoDetectChangesEnabled = false`. The same could happen with the default settings, when requests for the same code ran at the same time, if a `SaveChangesAsync` override handled concurrency conflicts itself by reloading the rows and saving again, or by swallowing the exception. ([GHSA-q6h6-3x48-gv29](https://github.com/z0rimo/EmailOtp/security/advisories/GHSA-q6h6-3x48-gv29))

### Added

- [Security policy](SECURITY.md) with a private way to report vulnerabilities. ([#2](https://github.com/z0rimo/EmailOtp/pull/2))
- [Minimal API sample](samples/README.md) with tests. ([#4](https://github.com/z0rimo/EmailOtp/pull/4))
- Tests for each target framework on its own runtime, on Linux and Windows, and integration tests on SQL Server, PostgreSQL and SQLite. ([#5](https://github.com/z0rimo/EmailOtp/pull/5))
- [Contributing guide](CONTRIBUTING.md) and a pull request template. ([#15](https://github.com/z0rimo/EmailOtp/pull/15))

### Changed

- On a case-insensitive database, verification now returns `NotFound` if the casing of the purpose differs from the request, or if the casing of the email differs and it is not lower-cased during normalization (`NormalizeEmailToLowerInvariant` set to `false`, or your own normalizer).
- `RequestAsync` throws `ArgumentException`, before sending the mail, if the email or purpose comes back from the database changed. This affects non-Unicode columns such as `varchar`, fixed-length columns, and value converters that change the value.
- `RequestAsync` reads the new row back before sending the mail: one more query than before, or two more when it replaces an active code. EmailOtp must read from the primary database; with a read replica that lags behind, `RequestAsync` can throw `InvalidOperationException` and send no mail.
- `RequestAsync` and `VerifyAsync` throw `InvalidOperationException` if they find that the `DbContext` did not write their change, instead of reporting success.
- If you implement `IEmailOtpStore` yourself: `VerifyAsync` must compare email and purpose exactly, and `CreatePendingAsync` must throw if it cannot store them exactly as given.
- Source Link now comes from the .NET SDK instead of a package. Package dependencies are unchanged. ([#1](https://github.com/z0rimo/EmailOtp/pull/1))

### Fixed

- Codes work if the `DbContext` does not track changes. Before, they were mailed but never activated.
- The README install commands use the real package IDs, `Zolab.EmailOtp` and `Zolab.EmailOtp.EntityFramework`. The README inside the 0.2.0 packages still shows the wrong ones. ([#3](https://github.com/z0rimo/EmailOtp/pull/3))
- A clean clone restores and builds again; a build-time dependency with a known vulnerability had made restore fail. ([#1](https://github.com/z0rimo/EmailOtp/pull/1))
- Concurrent requests for the same address no longer fail with a raw database error on SQL Server sessions in languages other than English, and a verification chosen as a deadlock victim is retried and counted once. ([#13](https://github.com/z0rimo/EmailOtp/pull/13))
- `RequestAsync` works with retrying execution strategies such as `EnableRetryOnFailure`: a transient fault repeats the activation, not the mail. A lost response to the activation commit no longer makes a working code look failed. ([#14](https://github.com/z0rimo/EmailOtp/pull/14))

## [0.2.0] - 2026-06-24

### Added

- `net9.0` and `net10.0` builds, next to `net8.0`.

## [0.1.0] - 2026-06-24

First published version, for `net8.0`: emailed one-time codes with a storage-agnostic core and an EF Core store.

[Unreleased]: https://github.com/z0rimo/EmailOtp/compare/v0.3.0...main
[0.3.0]: https://www.nuget.org/packages/Zolab.EmailOtp/0.3.0
[0.2.2]: https://www.nuget.org/packages/Zolab.EmailOtp/0.2.2
[0.2.1]: https://www.nuget.org/packages/Zolab.EmailOtp/0.2.1
[0.2.0]: https://www.nuget.org/packages/Zolab.EmailOtp/0.2.0
[0.1.0]: https://www.nuget.org/packages/Zolab.EmailOtp/0.1.0
