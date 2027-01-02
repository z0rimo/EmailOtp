# Documentation

EmailOtp issues, stores and verifies one-time codes sent by email, for ASP.NET Core and EF Core. New here? Read [Why](design.md#why-not-aspnet-core-identity-or-your-own-code) to see whether it fits, then follow the [Quickstart](../README.md#quickstart-aspnet-core--ef-core).

The [README](../README.ko.md) and the guides ([design](ko/design.md), [usage](ko/usage.md), [providers](ko/providers.md), [extending](ko/extending.md), [upgrading](ko/upgrading.md), [troubleshooting](ko/troubleshooting.md), [rate limits](ko/rate-limits.md)) are also available in Korean.

## Use the library

| Topic | Where |
|---|---|
| Getting started | [Quickstart](../README.md#quickstart-aspnet-core--ef-core): a complete app in three files |
| Installation | [Install](../README.md#install): package IDs, their namespaces, and the EF Core provider |
| Supported frameworks | .NET 8, 9 and 10. See [Install](../README.md#install) |
| Configuration | [`EmailOtpOptions`](../README.md#configuration-emailotpoptions): defaults and allowed ranges |
| Core features | [Model](design.md#model): the life of a code. [Purpose](../README.md#purpose-multi-use): separate codes for each flow |
| Entity Framework integration | [Quickstart](../README.md#quickstart-aspnet-core--ef-core) for the mapping, [Providers & storage notes](providers.md) for indexes, concurrency and cleanup |
| Transactions | [Transactions](usage.md#transactions): which calls inside your own transaction are refused on each database, and where to call EmailOtp instead |
| Sending the mail yourself | [Issuing and delivering separately](usage.md#issuing-and-delivering-separately): issue a code, send it from a worker, then confirm or report |
| Changing the secret | [Hash format and secret rotation](usage.md#hash-format-and-secret-rotation): opt-in V2 hashes, planned rotation, removing a leaked secret |
| Rate limits | [Rate limits](rate-limits.md): what to limit, keys that hide the address, `Retry-After`, bounded counters, several instances |
| Usage examples | [Samples](../samples/README.md): a minimal API with SQLite and rate limits, and a [password reset](../samples/AccountRecovery/README.md) that keeps accounts private |
| Extending | [Extensibility](extending.md): replace the store, sender, hasher, code generator or normalizer |

## API reference

The packages include XML documentation, so your editor shows it. In the source, start with:

- [`IEmailOtpService`](../src/EmailOtp.Core/IEmailOtpService.cs): request and verify a code
- [`EmailOtpOptions`](../src/EmailOtp.Core/EmailOtpOptions.cs): options and the built-in purpose
- [Result types](../src/EmailOtp.Core/EmailOtpResults.cs): what the two calls return
- [Extension interfaces](../src/EmailOtp.Core/Abstractions): the parts you can replace
- [`AddEmailOtp` for `ModelBuilder`](../src/EmailOtp.EntityFramework/ModelBuilderExtensions.cs): table name and index filter, as arguments or as `EmailOtpModelOptions`

## Database compatibility

CI on the `main` branch runs the [integration tests](../tests/EmailOtp.IntegrationTests) on .NET 8, 9 and 10 against these databases:

| Database | Tested version |
|---|---|
| SQL Server | 2022, with `READ_COMMITTED_SNAPSHOT` off and on |
| PostgreSQL | 17, with the [PostgreSQL index filter](providers.md) passed explicitly |
| SQLite | The version bundled with the test project |

**PostgreSQL support.** EmailOtp supports PostgreSQL 15, 16, 17 and 18. The compatibility workflow also runs the
PostgreSQL tests on PostgreSQL 13 to 18 with Npgsql.EntityFrameworkCore.PostgreSQL 8, 9 and 10. PostgreSQL 13 and 14
pass these tests, but PostgreSQL no longer supports them, so EmailOtp does not support them either; don't use them for
new applications. The supported versions are updated along with the PostgreSQL support policy.

Other databases and versions are not tested. [Retrying execution strategies](providers.md) such as `EnableRetryOnFailure` work from version 0.2.1.

## Security

- [Security model](design.md#security): how codes are stored and limited, and what your application must do, such as rate limiting
- [Security policy](../SECURITY.md): how to report a vulnerability, and which versions get fixes

## Troubleshooting

- [Troubleshooting](troubleshooting.md): install and build errors, a missing secret or table, cleanup on .NET 8 with EF Core 9, and signing the user in
- [Exceptions to handle](usage.md#exceptions-to-handle): what `RequestAsync` and `VerifyAsync` throw, and when
- [Providers & storage notes](providers.md): retrying strategies, column types, read replicas, `SaveChanges` overrides, and index support

## Testing

- [Unit tests](../tests/EmailOtp.Tests) need no database server: `dotnet test tests/EmailOtp.Tests`
- [Integration tests](../tests/EmailOtp.IntegrationTests) need SQL Server and PostgreSQL. Without servers, run only the SQLite part: `dotnet test tests/EmailOtp.IntegrationTests --filter "Database=SQLite"`
- The [CI workflow](../.github/workflows/ci.yml) shows the server versions and the environment variables with the connection strings

## Contributing

- [Contributing guide](../CONTRIBUTING.md): how to build and test, compatibility rules, and which documents to update with a change
- [Open an issue](https://github.com/z0rimo/EmailOtp/issues/new/choose): bug report or feature request. Report security problems privately, as the [security policy](../SECURITY.md) explains

## Release history

- [Upgrading](upgrading.md): what to do when you move from 0.2.1, or from 0.2.0 or earlier
- [Changelog](../CHANGELOG.md): what changed in each version, and what is merged but not released
- [GitHub Releases](https://github.com/z0rimo/EmailOtp/releases)
- [Release check](../.github/workflows/release-check.yml): run by hand after a release; installs the published version from nuget.org on each target framework and checks that the symbol server has its PDBs
