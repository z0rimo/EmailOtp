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
