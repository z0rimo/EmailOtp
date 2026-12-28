# Troubleshooting

[Documentation index](INDEX.md) | [한국어](ko/troubleshooting.md)

Errors people run into when they add EmailOtp to an app, with the message you see and the fix. For the
exceptions that `RequestAsync` and `VerifyAsync` throw while the app runs, see
[Exceptions to handle](usage.md#exceptions-to-handle).

## Install and build

### `There are no versions available for the package 'EmailOtp'`

```text
error: There are no versions available for the package 'EmailOtp'.
```

The package IDs start with `Zolab.`. Install these:

```bash
dotnet add package Zolab.EmailOtp
dotnet add package Zolab.EmailOtp.EntityFramework
```

Older copies of the README, including the one inside the 0.2.0 packages, show the IDs without the prefix.

### `The type or namespace name 'Zolab' could not be found` (CS0246)

```text
error CS0246: The type or namespace name 'Zolab' could not be found (are you missing a using directive or an assembly reference?)
```

The namespaces do not have the prefix. Use `using EmailOtp;` and `using EmailOtp.EntityFramework;`.

### `does not have a parameter named 'ct'` (CS1739)

```text
error CS1739: The best overload for 'RequestAsync' does not have a parameter named 'ct'
```

The parameter is called `cancellationToken`, in both `RequestAsync` and `VerifyAsync`:

```csharp
await otp.RequestAsync(body.Email, cancellationToken: ct);
```

## First run

### `EmailOtpOptions.Secret (pepper) must be at least 16 bytes`

```text
Microsoft.Extensions.Options.OptionsValidationException: EmailOtpOptions.Secret (pepper) must be at least 16 bytes. Inject a sufficiently long random value, e.g. via an environment variable.
```

The secret is missing or too short, so the app stops when it starts. (Without a host, as in a console app or a
test, the same exception comes when EmailOtp is first used.) With the
[Quickstart](../README.md#quickstart-aspnet-core--ef-core), set the environment variable before you run the app:

```bash
EMAILOTP_PEPPER="$(openssl rand -base64 32)" dotnet run
```

Keep the value outside the database and the same on every instance and across restarts. Codes issued under
another value do not verify.

### `no such table: EmailOtpChallenges`

```text
Microsoft.EntityFrameworkCore.DbUpdateException: An error occurred while saving the entity changes. See the inner exception for details.
Microsoft.Data.Sqlite.SqliteException: SQLite Error 1: 'no such table: EmailOtpChallenges'.
```

This is the SQLite message; other databases word it differently. The table does not exist yet. Check that your
`DbContext` calls `modelBuilder.AddEmailOtp()` in `OnModelCreating`, then create the table:

- in production, add a migration (`dotnet ef migrations add AddEmailOtp`) and apply it;
- in development only, `Database.EnsureCreated()` works on an empty database, as in the Quickstart.

## After upgrading to 0.3.0

From 0.3.0, before each code is issued, EmailOtp checks the table on SQL Server and PostgreSQL. When the check
stops a request, `RequestAsync` throws `EmailOtpSchemaException`, and nothing is saved or mailed. Codes issued
earlier still verify. `Problem` on the exception says why. The messages below are for a table named
`EmailOtpChallenges`; yours names your table.

### SQL Server: `still have the database collation, as in 0.2.x`

```text
No code was issued: the Email and Purpose columns of table EmailOtpChallenges still have the database collation, as in 0.2.x. Apply your application's migrations, which change them to Latin1_General_100_BIN2. See https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-sql-server.
```

`Problem` is `MigrationMissing`. Version 0.3.0 needs a migration on SQL Server. Add one with the EF Core tools and
apply it; [Upgrading](upgrading.md#from-022) has the steps. To update the packages first and migrate later, choose
the [`DatabaseCollation` comparison](providers.md#comparison-modes), which protects less.

### SQL Server: `does not have the structure the mapping expects`

```text
No code was issued: table EmailOtpChallenges does not have the structure the mapping expects: the Email and Purpose columns already use Latin1_General_100_BIN2, but the mapping expects the database collation. Set EmailOtpModelOptions.SqlServerComparison to Binary. See https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-sql-server.
```

`Problem` is `UnsupportedConfiguration`. The text after the colon says what differs. In this example, the
migration was applied, but the app still chooses `DatabaseCollation`; remove that option. Another common one:

```text
No code was issued: table EmailOtpChallenges does not have the structure the mapping expects: the Email and Purpose columns use a collation other than the database collation (for example after the database collation was changed). See https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-sql-server.
```

The database collation was changed while the app uses `DatabaseCollation`. See
[If the database collation changes](providers.md#comparison-modes). For the other cases, make the table match the
mapping, or choose the comparison that matches the table; see [Schema check on SQL Server](providers.md#schema-check-on-sql-server).

### SQL Server: `could not be read`

```text
No code was issued: the structure of table EmailOtpChallenges could not be read. The database user may lack permission to see it, or the table does not exist. See https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-sql-server.
```

`Problem` is `PermissionDenied`. Check first that the table exists in the database the app connects to. Then
check the permissions of the app's database user; the permissions to use the table are enough. See
[Schema check on SQL Server](providers.md#schema-check-on-sql-server).

### PostgreSQL: `does not compare Email and Purpose as plain strings`

```text
No code was issued: table EmailOtpChallenges does not compare Email and Purpose as plain strings: the column Email is not varchar or text (for example citext). See https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-postgresql.
```

`Problem` is `UnsupportedConfiguration`. The column is `citext`, or a column, domain or index key has a
nondeterministic collation, or the index is not the one EmailOtp maps. The text after the colon says which. You do
not need `citext` to ignore case: the default normalizer already lowercases the address.
[Schema check on PostgreSQL](providers.md#schema-check-on-postgresql) shows how to change the table.

### PostgreSQL: `could not be found or read`

```text
No code was issued: the structure of table EmailOtpChallenges could not be found or read. The table may not exist, or the database user may lack permission to see it (USAGE on its schema). See https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-postgresql.
```

`Problem` is `PermissionDenied`. Create the table, or grant the app's database user `USAGE` on its schema.

### `could not be checked this time`

```text
No code was issued: the structure of table EmailOtpChallenges could not be checked this time. Retry the request.
```

`Problem` is `TransientError` and `IsTransient` is `true`, on SQL Server or PostgreSQL. The check failed for a
temporary reason, such as a timeout. Retry the request. The database's error is in `InnerException`, sometimes
wrapped by EF Core.

### `The normalized email must not start or end with white space`

```text
System.ArgumentException: The normalized email must not start or end with white space. (Parameter 'email')
```

Your own `IEmailOtpEmailNormalizer` returned an address with white space at the start or end. EmailOtp does
not trim the result. From 0.3.0 it rejects it, for requests and verifications, before anything is stored or sent. Trim in
your normalizer. See [Upgrading](upgrading.md#from-022).

## Cleanup

### `PurgeExpiredAsync` throws `MissingMethodException` on .NET 8 with EF Core 9

```text
System.MissingMethodException: Method not found: 'System.Threading.Tasks.Task`1<Int32> Microsoft.EntityFrameworkCore.RelationalQueryableExtensions.ExecuteDeleteAsync(System.Linq.IQueryable`1<!!0>, System.Threading.CancellationToken)'.
```

This happens in 0.2.0 to 0.2.2 when an app that targets `net8.0` uses EF Core 9. EF Core 9 moved the method that
`PurgeExpiredAsync` calls. Requesting and verifying codes are not affected. The fix is merged but not released yet
(see the [Changelog](../CHANGELOG.md)). Until then, use EF Core 8 on `net8.0`, or do not call `PurgeExpiredAsync`.

## Signing the user in

EmailOtp stops when the code is verified; signing the user in is your app's job. A mistake seen often at this step:

### `'HttpContext' does not contain a definition for 'SignInAsync'` (CS1061)

```text
error CS1061: 'HttpContext' does not contain a definition for 'SignInAsync' and no accessible extension method 'SignInAsync' accepting a first argument of type 'HttpContext' could be found (are you missing a using directive or an assembly reference?)
```

`SignInAsync` is an extension method of ASP.NET Core. Add `using Microsoft.AspNetCore.Authentication;`.

## Still stuck?

- [Providers and storage notes](providers.md): index filters, retrying execution strategies, column types, read
  replicas
- [Open an issue](https://github.com/z0rimo/EmailOtp/issues/new/choose) with the message and your versions of
  .NET, EF Core and the database. Report security problems privately, as the [security policy](../SECURITY.md)
  explains.
