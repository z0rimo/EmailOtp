# Changelog

Changes to the `Zolab.EmailOtp` and `Zolab.EmailOtp.EntityFramework` packages. Both packages share one version number.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

### Added

- [Security policy](SECURITY.md) with a private way to report vulnerabilities. ([#2](https://github.com/z0rimo/EmailOtp/pull/2))
- [Minimal API sample](samples/README.md) with tests. ([#4](https://github.com/z0rimo/EmailOtp/pull/4))
- Tests for each target framework on its own runtime, on Linux and Windows, and integration tests on SQL Server, PostgreSQL and SQLite. ([#5](https://github.com/z0rimo/EmailOtp/pull/5))
- [Contributing guide](CONTRIBUTING.md) and a pull request template. ([#15](https://github.com/z0rimo/EmailOtp/pull/15))

### Changed

- Source Link now comes from the .NET SDK instead of a package. Package dependencies are unchanged. ([#1](https://github.com/z0rimo/EmailOtp/pull/1))

### Fixed

- The README install commands use the real package IDs, `Zolab.EmailOtp` and `Zolab.EmailOtp.EntityFramework`. The README inside the 0.2.0 packages still shows the wrong ones. ([#3](https://github.com/z0rimo/EmailOtp/pull/3))
- A clean clone restores and builds again; a build-time dependency with a known vulnerability had made restore fail. ([#1](https://github.com/z0rimo/EmailOtp/pull/1))
- Concurrent requests for the same address no longer fail with a raw database error on SQL Server sessions in languages other than English, and a verification chosen as a deadlock victim is retried and counted once. ([#13](https://github.com/z0rimo/EmailOtp/pull/13))
- `RequestAsync` works with retrying execution strategies such as `EnableRetryOnFailure`: a transient fault repeats the activation, not the mail. A lost response to the activation commit no longer makes a working code look failed. ([#14](https://github.com/z0rimo/EmailOtp/pull/14))

## [0.2.0] - 2026-06-24

### Added

- `net9.0` and `net10.0` builds, next to `net8.0`.

## [0.1.0] - 2026-06-24

First published version, for `net8.0`: emailed one-time codes with a storage-agnostic core and an EF Core store.

[Unreleased]: https://github.com/z0rimo/EmailOtp/compare/v0.2.0...main
[0.2.0]: https://www.nuget.org/packages/Zolab.EmailOtp/0.2.0
[0.1.0]: https://www.nuget.org/packages/Zolab.EmailOtp/0.1.0
