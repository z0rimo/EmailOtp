# Upgrading

[Documentation index](INDEX.md) | [한국어](ko/upgrading.md)

## From 0.2.2

**On SQL Server, a migration is required.** Version 0.3.0 maps `Email` and `Purpose` to the binary collation
`Latin1_General_100_BIN2`, so the database compares them exactly, as EmailOtp does. Other databases need no migration
for this change.

- Until the migration is applied, `RequestAsync` throws `EmailOtpSchemaException` with `MigrationMissing` and sends
  nothing. Codes issued before still verify. See [schema check](providers.md#schema-check-on-sql-server).
- To update the packages first and migrate later, choose `EmailOtpSqlServerComparison.DatabaseCollation`. It needs no
  migration but protects less; see [comparison modes](providers.md#comparison-modes).
- Add a migration with the EF Core tools, for example `dotnet ef migrations add EmailOtpBinaryCollation`, and apply it
  when you deploy 0.3.0. Use the migration the tools generate: it drops the index `IX_EmailOtpChallenges_Email_Purpose`,
  changes the column, and creates the index again, once for each column. A migration written by hand can leave out
  the index and fail.
- The generated migration removes a default value that you added to `Email` or `Purpose` in the database yourself.
  EmailOtp does not set one.
- The index is created twice, and requests wait while the migration runs. On a large table, delete expired codes first
  with `PurgeExpiredAsync` and apply the migration at a quiet time.
- Rolling back the migration can fail if, by then, two active codes differ only in case. The data is kept.
- If you call `Database.Migrate()` at startup, on EF Core 9 and later it throws until you add the migration:

  ```text
  System.InvalidOperationException: An error was generated for warning 'Microsoft.EntityFrameworkCore.Migrations.PendingModelChangesWarning': The model for context 'AppDbContext' has pending changes. Add a new migration before updating the database. See https://aka.ms/efcore-docs-pending-changes. This exception can be suppressed or logged by passing event ID 'RelationalEventId.PendingModelChangesWarning' to the 'ConfigureWarnings' method in 'DbContext.OnConfiguring' or 'AddDbContext'.
  ```

  The message names your context. Add the migration. Don't turn the warning off.

With `DatabaseCollation`, the model does not change, so there is no migration to add.

**On PostgreSQL, no migration is needed** if you passed the index filter `"Status" = 0` to `AddEmailOtp`, as the
0.2.x documentation said. If you did not and fixed the generated migration by hand, the next `dotnet ef migrations add`
drops the index `IX_EmailOtpChallenges_Email_Purpose` and creates it again with the filter that 0.3.0 chooses; apply
it. Until you add it, `Database.Migrate()` stops with the same warning as on SQL Server. Either way, requests now stop with `EmailOtpSchemaException`
(`UnsupportedConfiguration`) if `Email` or `Purpose` uses `citext` or a nondeterministic collation, or if the unique
index is not a plain, valid B-tree index. A table created by EmailOtp passes. See
[schema check on PostgreSQL](providers.md#schema-check-on-postgresql) for what is checked and how to change such a table.

**On SQLite, nothing changes.**

**If you use your own `IEmailOtpEmailNormalizer`:** an email it returns with white space at the start or end is now
rejected with `ArgumentException` for requests and verifications, before anything is stored or sent. Trim in your
normalizer, or handle the exception. A code requested before the upgrade for such an address can no longer be
verified; it expires as usual and `PurgeExpiredAsync` removes it. Stored rows are not changed. With the default
normalizer nothing changes.

**New features that you turn on yourself** need nothing when you upgrade: sending the mail yourself with
[`IEmailOtpIssuer`](usage.md#issuing-and-delivering-separately), and the
[hash format and secret rotation](usage.md#hash-format-and-secret-rotation). If you turn on `HashFormat = V2` or
`PreviousSecrets` with your own `IEmailOtpHasher`, or with your own store that does not implement
`IEmailOtpHashMatchingStore`, `RequestAsync`, `VerifyAsync` and `IssueAsync` throw `InvalidOperationException` from
the first call, and nothing is stored.

## From 0.2.1

Version 0.2.2 fixes bugs; the [changelog](https://github.com/z0rimo/EmailOtp/blob/main/CHANGELOG.md) lists them. No
migration is needed and the API is unchanged. One case now throws: if saving a new code had to wait for a database
lock until after its delivery deadline, `RequestAsync` throws `EmailOtpConcurrencyException` and the current code
stays active. If you already handle that exception as described in [Exceptions to handle](usage.md#exceptions-to-handle),
nothing changes for you.

## From 0.2.0 or earlier

Update straight to the latest version. Version 0.2.1 fixed security problems; the [changelog](https://github.com/z0rimo/EmailOtp/blob/main/CHANGELOG.md)
describes them. No migration is needed.

**Update every instance.** You are fully protected once all of them run 0.2.1 or later and the codes issued before
that have expired (10 minutes by default). Until then, an older instance does not protect the codes it verifies, and
a code that was already used there may work once more on the newer version. Don't roll back.

To avoid the wait, delete the active codes (the rows with `Status = 0` in `EmailOtpChallenges`) after the last older
instance has stopped. Every user with an unused code then has to request a new one. The security advisories linked
from the changelog have the details.

On a case-insensitive database, these used to verify and now return `NotFound`:

- the email is typed with different casing than when the code was requested, and `NormalizeEmailToLowerInvariant` is
  `false` or your own normalizer keeps the casing
- the code is requested with one casing of the purpose and verified with another, such as `"Login"` and `"login"`

Keep the default normalization, and define each purpose once as a constant.
