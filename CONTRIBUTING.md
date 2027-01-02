# Contributing

Bug reports, fixes and documentation improvements are welcome. For a new feature, please open an [issue](https://github.com/z0rimo/EmailOtp/issues) before writing the code.

**Found a security problem?** Do not open a public issue or pull request. Follow the [security policy](SECURITY.md).

## Build and test

You need a .NET 10 SDK, version 10.0.400 or later ([global.json](global.json) selects it even when a newer major version is installed), plus the .NET 8 and 9 runtimes: every target framework is tested on its own runtime. Run these from the repository root:

```bash
dotnet build
dotnet test tests/EmailOtp.Tests
dotnet test tests/EmailOtp.IntegrationTests --filter "Database=SQLite|FullyQualifiedName~SchemaBaselineTests"
```

None of them needs a database server. If you changed something under `samples/` or the public API, also run:

```bash
dotnet test samples/Samples.slnx
```

[CI](.github/workflows/ci.yml) runs the unit tests on Linux and Windows, the integration tests on SQL Server, PostgreSQL and SQLite, the sample tests, and the API compatibility check. You do not need to set up SQL Server or PostgreSQL yourself. CI does not run on a draft pull request: mark it ready for review to run it.

## Compatibility with 0.3.0

Applications already use the published packages, so CI compares each change with version 0.3.0:

- **Public API**: `dotnet pack -c Release -o artifacts` fails if a change breaks it. `PublicApiTests` also fails if a change adds to it: after an intended change, record the list again with `EMAILOTP_RECORD_PUBLIC_API=1 dotnet test tests/EmailOtp.Tests` and include the diff of `tests/EmailOtp.Tests/PublicApi/` in the pull request.
- **Database schema**: `SchemaBaselineTests` fails if a change would make applications add a migration. Do not re-record the `schema-*.txt` files to make it pass.

If your change needs to break either one, open an issue first so we can agree on it before you write the code.

The recorded files are in `tests/EmailOtp.IntegrationTests/Compatibility/`. On SQLite and PostgreSQL the schema has not changed since 0.2.0, so those schema tests still compare with `Baseline-0.2.0/`, as do the recorded SQLite commands and the SQL Server 0.2 schema that the migration test starts from. The SQL Server schema, the SQL Server migration and the recorded commands of SQL Server and PostgreSQL compare with `Baseline-0.3.0/`. Before 0.3.0, CI compared with 0.2.2; the 0.2.0 files are kept, and the integration tests still run against a 0.2.2 or earlier package with `-p:TestPublishedVersion=<version> -p:TestPackageBaseline=true`.

## Update the documentation in the same pull request

- **[docs/INDEX.md](docs/INDEX.md)**: update it when you add, change or remove a document, a sample, a public feature, or a database or framework that the tests cover. If it needs no update, say so in the pull request.
- **[CHANGELOG.md](CHANGELOG.md)**: add one line under `Unreleased` for a change that users should know about.
- **README and guides**: `README.md` and `README.ko.md` have the same content, and so do the guides in `docs/` and `docs/ko/`. Keep the README short and put details in the guides. If you cannot write Korean, update the English one and mention it in the pull request.
- **Install commands and links**: [Docs CI](.github/workflows/docs.yml) fails if a Markdown file names a package ID that does not exist, pins a version newer than the one in `Directory.Build.props`, or has a relative link or anchor that does not resolve. Run it locally with `python3 .github/scripts/check-docs.py`.
