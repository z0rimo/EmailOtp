# Extending

[Documentation index](INDEX.md) | [한국어](ko/extending.md)

Everything is an interface with a sensible built-in default. The default implementations are internal and
registered for you by `AddEmailOtp()` / `UseEntityFramework()`; to swap one, register your own implementation
of the interface (a later registration wins).

| Interface                   | Built-in default                          | Swap for… |
|-----------------------------|-------------------------------------------|-----------|
| `IEmailOtpStore`            | EF Core (`UseEntityFramework<TContext>`)  | Dapper, Redis, … |
| `IEmailOtpSender`           | *(you provide)*                           | SMTP, SES, SMS, console |
| `IEmailOtpCodeGenerator`    | numeric code                              | alphanumeric, custom length |
| `IEmailOtpHasher`           | HMAC-SHA256 + pepper                       | custom KDF |
| `IEmailOtpEmailNormalizer`  | trim + lower-invariant                    | custom normalization |

`IEmailOtpStore` also exposes `PurgeExpiredAsync(now)` for periodic cleanup of expired rows. If you write your own
store, `VerifyAsync` must compare email and purpose exactly, and `CreatePendingAsync` must throw if it cannot store
them exactly as given.
`IEmailOtpIssuer` uses the same store methods as `RequestAsync`, so a store needs nothing new for it.

A custom `IEmailOtpEmailNormalizer` is used as written: EmailOtp does not trim or change its result. From 0.3.0 a
result that starts or ends with white space is rejected with `ArgumentException`, for requests and verifications,
before the store is called. White space is what `char.IsWhiteSpace` accepts, the same characters `string.Trim()`
removes, so results of the default normalizer always pass. Characters that are not white space, such as a zero-width
space (U+200B), are kept as they are.
