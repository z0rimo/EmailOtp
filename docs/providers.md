# Providers and storage notes

[Documentation index](INDEX.md) | [한국어](ko/providers.md)

- **Tested databases:** CI on the `main` branch runs integration tests on net8.0, net9.0 and net10.0 against
  **SQL Server 2022** (with `READ_COMMITTED_SNAPSHOT` off and on), **PostgreSQL 17** (with the index filter shown
  below, passed explicitly) and **SQLite**. They cover one-time use, replacement by a newer code, the attempt limit, and parallel
  requests and verifications. A release can only be published from a commit that passed them.
  The compatibility workflow also tests PostgreSQL 13 to 18; PostgreSQL 15 to 18 are
  [supported](INDEX.md#database-compatibility). **Other databases and versions are untested**: they may work, but that
  is unverified.
- **Retrying execution strategies** such as `EnableRetryOnFailure` work (tested on SQL Server and PostgreSQL). After
  a transient fault only the database step that follows the mail is repeated, so the mail is not sent again. Don't
  wrap `RequestAsync` in your own `CreateExecutionStrategy().ExecuteAsync(...)`: that repeats the whole call,
  including the mail. If you gave EmailOtp a separate context without retries because of 0.2.0, it keeps working but
  is no longer needed.
  Known limitation: if the connection drops while `VerifyAsync` is saving, a retrying strategy can use up a correct
  code and still return `NotFound`, or count one wrong guess as two. The user can request a new code.
  Known limitation: `VerifyAsync` checks the expiry before it saves. If that save has to wait for a lock, a correct
  code can still be accepted after it expired, by as long as the save waited.
- **Calls inside your own transaction** are refused from 0.3.0 (see [Upgrading](upgrading.md#calls-inside-your-own-transaction)).
  SQL Server and SQLite also refuse them inside a transaction opened without EF Core, for example on the connection
  or in SQL. PostgreSQL cannot detect such a transaction. The details are in [On PostgreSQL](upgrading.md#on-postgresql)
  and advisory [GHSA-55w7-8pjp-6mh8](https://github.com/z0rimo/EmailOtp/security/advisories/GHSA-55w7-8pjp-6mh8).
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
- **Schema check on SQL Server:** before each code is issued, EmailOtp checks the table; see
  [below](#schema-check-on-sql-server).
- **Column types:** the database must return the email and purpose exactly as they were saved. The default mapping
  does. If you changed it so that a value comes back different, `RequestAsync` throws `ArgumentException` before the
  mail is sent. Examples are a non-Unicode column (`varchar` on SQL Server) that cannot hold every character of the
  address, a fixed-length column that pads the value, and a value converter that changes its casing. On SQL Server,
  the [schema check](#schema-check-on-sql-server) stops requests on a column that is not `nvarchar` before that.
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

## Schema check on SQL Server

From 0.3.0, before each code is issued on SQL Server, EmailOtp reads the structure of its table with your
application's database user and compares it with the mapping. If they differ, `RequestAsync` throws
`EmailOtpSchemaException` before anything is saved or mailed. Codes issued earlier still verify. The check runs on
every request and nothing is cached, so a migration takes effect with the next request. It cannot be turned off.

It checks that `Email` and `Purpose` are `nvarchar` of the mapped length with the collation of the chosen
[comparison](#comparison-modes), and that the table has the filtered unique index on `(Email, Purpose)` with the mapped
filter, and that the index is enabled. A filter you mapped in another form, such as `[Status] IN (0)`, is also
accepted when SQL Server stores it as `[Status] = 0`. Without a schema in the mapping, the table is looked up as SQL Server looks up
EF Core's commands: in the database user's default schema, then in `dbo`. The check runs inside the context's execution
strategy, so `EnableRetryOnFailure` also retries it.

| `Problem` | Cause | What to do |
|---|---|---|
| `MigrationMissing` | The columns still have the database collation, as 0.2.x created them. | Apply your application's migrations; see [Upgrading](upgrading.md#from-022). |
| `UnsupportedConfiguration` | Anything else that differs: another collation, the two columns differ, another column type, the index is missing, different or disabled, the table is a view or synonym, or the mapping was changed after `AddEmailOtp`. The message says which. | Make the table match the mapping, or choose the comparison that matches the table. |
| `PermissionDenied` | The structure could not be read: the database user cannot see the table or one of the two columns, or the table does not exist. | Create the table, or let the user see it; see below. |
| `TransientError` | The check failed this time, for example after a timeout, also after the retries of a retrying execution strategy. `IsTransient` is `true` only here. | Retry the request. |

**Permissions.** The check needs nothing beyond the permissions to use the table. A user with `SELECT`, `INSERT`,
`UPDATE` and `DELETE` on the table or its schema, or in `db_datareader` and `db_datawriter`, can read the columns,
their collations and the index. Such a user cannot read the text of the index filter, so the check then does not
compare it; it still checks that the index is unique, filtered and on `(Email, Purpose)`. Grant `VIEW DEFINITION` on
the table if you want the filter compared too. If the columns or their collations cannot be read, for example because
`VIEW DEFINITION` on the table is denied, requests stop with `PermissionDenied`.

A schema change made between the check and the insert of the same request is not seen by that request.

Azure SQL Database is recognized like SQL Server, but it is not tested.

### Comparison modes

Choose with `EmailOtpModelOptions.SqlServerComparison`. Other providers ignore it.

- **`Binary`** (default): `Email` and `Purpose` use `Latin1_General_100_BIN2`, so the database compares them exactly.
- **`DatabaseCollation`** protects less. The columns keep the database collation, as in 0.2.x, so you can update the
  packages before you apply the migration. When someone requests a code for an address that the database collation
  treats as equal to another user's address, that user's code in progress can become invalid, and they have to request
  a new one. It does not let anyone sign in as that user: a code still verifies only for the address and purpose it
  was sent to, and only once. `Binary` does not have this limit. Move to `Binary` when you can.
  ```csharp
  modelBuilder.AddEmailOtp(o => o.SqlServerComparison = EmailOtpSqlServerComparison.DatabaseCollation);
  ```
  The choice is stored in the model as the entity annotation `EmailOtp:SqlServerComparison`, which the check reads, so
  your next migration snapshot includes it. Choose the mode with the option. Don't set the annotation or a collation on
  these columns yourself: the check reports a mapping changed that way as `UnsupportedConfiguration`.

**Switching modes** changes the columns, so add a migration and apply it. Until it is applied, requests stop:
`MigrationMissing` after switching to `Binary`, `UnsupportedConfiguration` after switching to `DatabaseCollation`.

**If the database collation changes** while you use `DatabaseCollation` (SQL Server only allows that after the index
`IX_EmailOtpChallenges_Email_Purpose` is dropped), the columns keep the old collation and
requests stop with `UnsupportedConfiguration`. Either change both columns to the new database collation (drop the
index `IX_EmailOtpChallenges_Email_Purpose`, change each column with `COLLATE DATABASE_DEFAULT`, and create the index
again with the same filter), or move to `Binary` with a migration. After the database collation changes, restart
the application or clear its connection pools: SQL Server cannot reset connections opened before the change.

## Schema check on PostgreSQL

From 0.3.0, before each code is issued on PostgreSQL, EmailOtp reads how its table compares `Email` and `Purpose`,
with your application's database user. If the database could treat two different addresses as the same,
`RequestAsync` throws `EmailOtpSchemaException` before anything is saved or mailed. Codes issued earlier still verify,
only for the address and purpose they were sent to. The check runs on every request, nothing is cached, and it cannot
be turned off. PostgreSQL needs no migration for 0.3.0; a table created by EmailOtp passes.

The table passes when:

- `Email` and `Purpose` are `varchar` or `text`, also through a domain, and a `varchar` is at least as long as the
  mapping (320 and 64 by default);
- their collations, and the collation of a domain they use, are deterministic (the database default is);
- the unique index on `(Email, Purpose)` with the mapped filter is a valid B-tree index on these two key columns
  (`INCLUDE` columns are allowed), with deterministic key collations and the default operator class or
  `text_pattern_ops`, `varchar_pattern_ops` or `bpchar_pattern_ops`. On a partitioned table this is the index of the
  parent table, which is valid only once every partition has its index. A filter you mapped in another form, such as
  `"Status" IN (0)`, is also accepted when PostgreSQL stores it as `"Status" = 0`.

Without a schema in the mapping, the table is the one EF Core uses: the first of that name in the user's `search_path`.
The check runs inside the context's execution strategy, so `EnableRetryOnFailure` also retries it.

| `Problem` | Cause | What to do |
|---|---|---|
| `UnsupportedConfiguration` | A column is `citext` or another type, or shorter than the mapping; a column, domain or index key has a nondeterministic collation; the index is missing, not unique, not valid (for example after a failed `CREATE INDEX CONCURRENTLY`), not B-tree, on an expression, on other columns, with another filter or another operator class; the table is a view, materialized view or foreign table; or the mapping was changed after `AddEmailOtp`. The message says which. | Change the table as below. |
| `PermissionDenied` | The table could not be found or read: it does not exist, or the user lacks `USAGE` on its schema or may not read the system catalogs. | Create the table, or grant `USAGE` on its schema. |
| `TransientError` | The check failed this time, for example after a timeout, also after the retries of a retrying execution strategy. `IsTransient` is `true` only here. | Retry the request. |

`MigrationMissing` does not occur on PostgreSQL.

**Permissions.** `USAGE` on the table's schema is enough to read everything the check needs; the privileges on the
table are what EF Core needs anyway.

**Fixing a table.** If you used `citext` or a nondeterministic collation to ignore case, you do not need it: the default
normalizer already lowercases the address. For example:

```sql
DROP INDEX "IX_EmailOtpChallenges_Email_Purpose";
ALTER TABLE "EmailOtpChallenges"
    ALTER COLUMN "Email" TYPE character varying(320) COLLATE "default",
    ALTER COLUMN "Purpose" TYPE character varying(64) COLLATE "default";
CREATE UNIQUE INDEX "IX_EmailOtpChallenges_Email_Purpose"
    ON "EmailOtpChallenges" ("Email", "Purpose") WHERE "Status" = 0;
```

Creating the index fails if two active rows have addresses that are now different only in case or in a way the old
collation ignored; delete or expire the older one first. An index left not valid by a failed
`CREATE INDEX CONCURRENTLY` must be dropped and created again.

A schema change made between the check and the insert of the same request is not seen by that request.

Supported on PostgreSQL 15 to 18; tested on PostgreSQL 13 to 18 with Npgsql.EntityFrameworkCore.PostgreSQL 8, 9 and
10. See [PostgreSQL support](INDEX.md#database-compatibility): 13 and 14 pass the tests but are not supported.
