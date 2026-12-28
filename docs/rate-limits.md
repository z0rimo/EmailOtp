# Rate limits

[Documentation index](INDEX.md) | [한국어](ko/rate-limits.md)

EmailOtp limits wrong guesses for one code: by default, five wrong guesses lock it. It does not limit how often codes
are requested or checked; your application does that. This guide shows the approach the
[samples](../samples/README.md#rate-limits) use and test, with ASP.NET Core and the EmailOtp packages.

## What to limit

| Limit | Key | Stops | In the samples |
|---|---|---|---|
| Codes per address | a keyed hash of the purpose and the normalized address | mail flooding one inbox, and replacing a user's code again and again | 3 in 10 minutes |
| Calls per client | the client IP or another client signal | one client trying many addresses or many codes | 20 or 10 per minute |
| Codes for the whole service | one key | mail cost and harm to your sender reputation | not included |

The sample numbers are not recommendations; size the limits for your application. A limit per address alone lets
an attacker spread requests over many addresses; a limit per client alone lets many clients target one address. Limit
the checks (`VerifyAsync`) per client too: wrong guesses lock a code, so someone who can guess freely can keep
locking the code of another user.

## Count the address the way EmailOtp stores it

Two inputs that EmailOtp treats as one address must share one counter. Take `IEmailOtpEmailNormalizer` from
dependency injection, the one EmailOtp uses, instead of writing your own rules. If you replace the normalizer, the
limit follows. If the normalizer throws `ArgumentException`, answer `400` before you count anything.

Some databases also treat different strings as equal; see [Providers and storage notes](providers.md).

## Don't use the address as the key

Counters end up in memory, shared stores, metrics and logs. Use a keyed hash (HMAC) of the address, not the address
and not a plain SHA-256: addresses are easy to guess, so a plain hash can be reversed with a list. From the samples:

```csharp
public string AddressKey(string email, string purpose)
{
    var normalized = _normalizer.Normalize(email);
    var input = Encoding.UTF8.GetBytes($"v1\n{purpose}\n{normalized}");
    return Convert.ToHexString(HMACSHA256.HashData(_secret, input), 0, 16);
}
```

- **The secret** is only for these keys, not the EmailOtp pepper, so you can change it on its own schedule. The
  samples read it from the setting `OTP_RATE_LIMIT_SECRET` and make a random one at startup if it is not set. That
  works only while the counters are in memory and start again on restart anyway; with a shared store, every instance
  needs the same secret. Don't put it in `appsettings*.json`.
- **The purpose** is part of the input, so sign-in and password reset have separate counters. Leave it out for one
  limit across all flows.
- **Don't log** the address, the secret or the key.

## Wire it into ASP.NET Core

- **Per client:** a rate limiting policy on the endpoints (`AddRateLimiter`, `RequireRateLimiting`). Behind a proxy,
  configure forwarded headers first, or every client shares the proxy's address.
- **Per address:** the address is in the JSON body, which a policy cannot read before the endpoint runs. Count it in
  the endpoint, before `RequestAsync`:

  ```csharp
  string key;
  try
  {
      key = limits.AddressKey(body.Email, EmailOtpPurposes.Login);
  }
  catch (ArgumentException)
  {
      return Results.BadRequest("Enter a valid email address.");
  }

  if (limits.TryRequestCode(key) is { } retryAfter)
      return OtpRateLimits.TooManyRequests(http, retryAfter);
  ```

- **Answer `429` with `Retry-After`,** the time left in the window of that address. The built-in
  `FixedWindowRateLimiter` reports the length of the window when it refuses, not the time left, so the samples count
  addresses with a small fixed-window counter of their own (`OtpRateLimits`).
- **Don't show whether an account exists.** In a password reset, count before you look up the account, so unknown
  addresses reach the limit the same way and get the same `429`. The
  [password reset sample](../samples/AccountRecovery/README.md) does this.

## Keep the counters bounded

Someone can send many random addresses. The counter in the samples:

- checks and counts under one lock, so parallel requests for one address cannot pass the limit;
- removes ended windows at most once a minute, not on every call;
- counts at most 100,000 addresses at once. Above that, a new address gets `429` until a cleanup makes room, and
  `Retry-After` is the time until that cleanup. Addresses already counted are not affected.

This is the cost of failing closed: once the cap is reached, new addresses are refused until windows end and a cleanup
removes them, so an attack that sends many addresses can briefly block new requests from real users. The limit per
client reduces this.

## More than one instance

The samples keep counts in memory, per instance. With several instances, an address gets up to the limit times the
number of instances. Use a shared store for the limits per address and for the whole service, or a limit in front of
the application. A shared store needs the same bound: cap the keys or let them expire with the window, and decide
what happens when the cap is reached; failing closed has the cost described above. Also decide what happens when the
store is down: failing open keeps sign-in working but removes the limit; failing closed blocks sign-in.

## Changing the secret

A new secret gives every address a new key, so counts start again. Change it at a quiet time. The `v1` in the key
input lets you change the format later in the same way.

## What the samples test

- Variants of one address, such as different casing and surrounding spaces, share one counter.
- A refused request gets `429` with `Retry-After` equal to the time left in the window, checked with a fake clock.
- An address the normalizer rejects gets `400` and is not counted.
- Keys differ by secret and purpose, do not contain the address, and differ between starts without a configured
  secret.
- In the password reset sample, known and unknown addresses get the same responses up to the limit, and the logs
  contain no address and no key.
- Parallel requests for one address never pass the limit, ended windows are removed only at the cleanup interval,
  and a full counter refuses new addresses.
