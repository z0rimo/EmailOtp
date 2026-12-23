# Upgrading

[Documentation index](INDEX.md) | [한국어](ko/upgrading.md)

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
