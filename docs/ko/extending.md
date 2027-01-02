# 확장하기

[문서 목차(영어)](../INDEX.md) | [English](../extending.md)

모든 것이 합리적인 기본 구현을 가진 인터페이스입니다. 기본 구현 클래스는 internal이며 `AddEmailOtp()` /
`UseEntityFramework()`가 대신 등록합니다. 교체하려면 해당 인터페이스의 사용자 구현을 등록하세요(나중 등록이 우선).

| 인터페이스                  | 내장 기본 구현                            | 교체 예시 |
|-----------------------------|-------------------------------------------|-----------|
| `IEmailOtpStore`            | EF Core (`UseEntityFramework<TContext>`)  | Dapper, Redis, … |
| `IEmailOtpSender`           | *(직접 제공)*                             | SMTP, SES, SMS, 콘솔 |
| `IEmailOtpCodeGenerator`    | 숫자 코드                                 | 영숫자, 사용자 지정 길이 |
| `IEmailOtpHasher`           | HMAC-SHA256 + pepper                       | 사용자 지정 KDF |
| `IEmailOtpEmailNormalizer`  | trim + lower-invariant                    | 사용자 지정 정규화 |

`IEmailOtpStore`에는 만료 row 정기 정리를 위한 `PurgeExpiredAsync(now)`도 있습니다. store를 직접 만든다면
`VerifyAsync`는 이메일과 purpose를 정확히 비교해야 하고, `CreatePendingAsync`는 받은 그대로 저장할 수 없으면 예외를
던져야 합니다. `IEmailOtpIssuer`는 `RequestAsync`와 같은 store 메서드를 쓰므로 store에 새로 필요한 것은 없습니다.
기본 EF Core store는 호출자의 트랜잭션 안에서 부르면 거부합니다. 사용자 정의 store도 그 안에서 실행되면 안 되며,
EmailOtp가 이것을 대신 확인하지 않습니다.

`HashFormat = V2`와 `PreviousSecrets`를 지원하려면 store가 `IEmailOtpHashMatchingStore`도 구현합니다. 그 `VerifyAsync`는
`IEmailOtpStore.VerifyAsync`의 규칙을 따르되, 주어진 해시와 비교하는 대신 `matcher.Matches(storedHash)`를 부릅니다:

- 이메일과 purpose가 정확히 같은 활성 challenge 하나에, 시도마다 한 번만 부르고 다른 행에는 부르지 마세요. 여러 행에
  부르면 요청 하나로 추측 하나를 여러 코드에 시험할 수 있게 됩니다.
- 결과는 한 번만 기록하세요. 맞으면 challenge를 소비하고, 아니면 실패 1회를 세며 `maxAttempts`에서 잠급니다. 저장이
  충돌해 아무것도 쓰이지 않았다면 행을 다시 읽고 반복하되, 두 번 세지 마세요.
- 트랜잭션과 동시성 규칙은 `IEmailOtpStore.VerifyAsync`와 같습니다.

이를 구현하지 않은 store도 기본값에서는 그대로 동작합니다.

직접 만든 `IEmailOtpEmailNormalizer`의 결과는 그대로 씁니다. EmailOtp가 Trim하거나 바꾸지 않습니다. 0.3.0부터는 결과의
앞이나 뒤에 공백이 있으면 요청과 검증 모두 store를 부르기 전에 `ArgumentException`으로 거부합니다. 공백은
`char.IsWhiteSpace`가 인정하는 문자이고, `string.Trim()`이 지우는 문자와 같습니다. 그래서 기본 정규화기의 결과는 늘
통과합니다. 폭 없는 공백(U+200B)처럼 공백이 아닌 문자는 그대로 둡니다.
