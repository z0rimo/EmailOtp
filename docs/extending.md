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
