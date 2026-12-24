# Providers and storage notes

[Documentation index](INDEX.md) | [한국어](ko/providers.md)

- **Tested databases:** CI on the `main` branch runs integration tests on net8.0, net9.0 and net10.0 against
  **SQL Server 2022** (with `READ_COMMITTED_SNAPSHOT` off and on), **PostgreSQL 17** (with the index filter shown
  below, passed explicitly) and **SQLite**. They cover one-time use, replacement by a newer code, the attempt limit, and parallel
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
  written. PostgreSQL supports partial indexes but quotes identifiers differently. From 0.3.0 the filter is chosen
  for PostgreSQL (`"Status" = 0`); 0.2.2 and earlier need it passed explicitly. A filter you pass is always used as
  given, so pass one for any other provider that needs a different syntax:
  ```csharp
  modelBuilder.AddEmailOtp(activeIndexFilter: "\"Status\" = 0"); // 0.2.2 and earlier on PostgreSQL
  modelBuilder.AddEmailOtp(o => o.ActiveIndexFilter = "..."); // from 0.3.0, the same with options
  ```
  On SQL Server, from 0.3.0 `Email` and `Purpose` use the binary collation `Latin1_General_100_BIN2`, so the index
  compares them exactly; a database created with an earlier version needs a migration (see
  [Upgrading](upgrading.md#from-022)). Azure SQL Database is recognized the same way, but it is not tested.
  On other databases the index uses the database collation. If the collation treats two different addresses as
  equal, they share one slot: requesting a code for one replaces the active code of the other, although neither code
  verifies for the other address. Don't key rate limits on the exact email string alone; also use the client IP or
  another signal.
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
  need history. It runs one `DELETE` statement through EF Core (`ExecuteDeleteAsync`), so your global query
  filters apply and rows your `DbContext` tracks are left alone. From 0.3.0 it also works when an application on
  .NET 8 uses EF Core 9: the method is looked up once by reflection. Trimming and Native AOT are not tested.
