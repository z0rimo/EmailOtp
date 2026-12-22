# Security Policy

## Reporting a vulnerability

Please do not open a public issue, pull request or discussion for a security problem.

Report it privately through GitHub: open the repository's **Security** tab and choose **Report a vulnerability**, or go straight to
<https://github.com/z0rimo/EmailOtp/security/advisories/new>.

A useful report includes:

- the package and version (`Zolab.EmailOtp`, `Zolab.EmailOtp.EntityFramework`)
- the .NET version, EF Core version and database provider
- what an attacker can do, and under which configuration
- the smallest steps or code that reproduce it

Please leave out real email addresses, codes, connection strings and the value of `EmailOtpOptions.Secret`.

## Supported versions

Only the latest published version gets security fixes. They are released as a new package version; published packages are never changed in place. Fixes are not backported to earlier versions.

## Scope

The two NuGet packages built from this repository. Problems in EF Core, a database provider, the .NET runtime or your email provider should go to their maintainers. If you are not sure where a problem belongs, report it here.
