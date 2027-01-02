# 예외와 트랜잭션

[문서 목차(영어)](../INDEX.md) | [English](../usage.md)

## 처리해야 할 예외

틀렸거나 만료됐거나 이미 쓴 코드는 `VerifyAsync`의 결과로 알려 줍니다. 다음 경우에는 예외가 발생합니다:

| 예외 | 발생 위치 | 경우 |
|------|-----------|------|
| `ArgumentException` | 둘 다 | 이메일이나 purpose가 비었거나 너무 길거나, 이메일에 `@`가 없음. 직접 만든 정규화기가 돌려준 이메일의 앞이나 뒤에 공백이 있음 |
| `ArgumentException` | `RequestAsync` | 이메일이나 purpose가 DB에서 다른 값으로 돌아옴([열 형식](providers.md) 참고). 메일은 나가지 않음 |
| `InvalidOperationException` | 둘 다 | `DbContext`가 변경을 저장하지 않았거나, 조회가 [지연된 복제본](providers.md)으로 가서 새 행을 다시 읽지 못함. 설정을 고쳐야 하며 재시도로는 해결되지 않음 |
| `EmailOtpSchemaException` | `RequestAsync` | SQL Server에서 표 구조가 매핑이 기대하는 것과 다름(예: 마이그레이션 미적용). PostgreSQL에서 표가 서로 다른 두 주소를 같다고 볼 수 있음(예: `citext`, 비결정 콜레이션). 코드를 저장하지 않고 메일도 보내지 않음. 이유는 `Problem`에 있으며, `TransientError`일 때만 재시도로 풀릴 수 있음. [SQL Server](providers.md#sql-server의-스키마-확인)와 [PostgreSQL](providers.md#postgresql의-스키마-확인)의 스키마 확인 참고. `InvalidOperationException`을 상속함 |
| `EmailOtpActivationException` | `RequestAsync` | 메일은 나갔지만 코드가 활성화되지 않음: 코드의 deadline이 지난 뒤 발송이 끝났거나, 나중에 요청한 코드가 이미 활성임. `EmailOtpConcurrencyException`을 상속함 |
| `EmailOtpConcurrencyException` | 둘 다 | 내장 재시도 뒤에도 충돌이 남음 |
| sender가 던진 예외 | `RequestAsync` | 발송 실패. 새 코드는 활성화되지 않음 |
| `InvalidOperationException` | `RequestAsync`, `VerifyAsync`, `IEmailOtpIssuer.IssueAsync` | `HashFormat = V2`나 `PreviousSecrets`를 직접 만든 hasher, 또는 `IEmailOtpHashMatchingStore`를 구현하지 않은 직접 만든 store와 함께 설정함. 아무것도 저장하지 않음. 설정을 고칠 때까지 모든 요청과 검증이 실패함. [해시 형식과 비밀 교체](#해시-형식과-비밀-교체) 참고 |
| `ArgumentException` | `IEmailOtpIssuer` | 이 service provider가 발급하지 않은 ticket이거나 provider가 dispose됨. [발급과 발송 나누기](#발급과-발송-나누기) 참고 |
| `InvalidOperationException` | `IEmailOtpIssuer` | 같은 ticket의 다른 확인이나 보고가 아직 실행 중임. 이 호출은 아무것도 바꾸지 않음 |

`RequestAsync` 전에 계정을 조회한다면, 계정이 있든 없든 응답이 같도록 이 예외들을 처리하세요.

## 트랜잭션

**EmailOtp는 직접 연 트랜잭션 밖에서 호출하세요.** EmailOtp는 애플리케이션의 `DbContext`로 기록하므로, 그 트랜잭션을
롤백하면 시도 횟수와 코드 사용 기록도 함께 되돌아갑니다. 오답이 집계되지 않고, 이미 쓴 코드가 다시 동작하게 됩니다.
0.3.0부터 EmailOtp는 무엇을 저장하거나 보내기 전에 이런 트랜잭션이 있는지 확인합니다:

| DB | `InvalidOperationException`으로 거부하는 호출 |
|---|---|
| SQL Server, SQLite | EF Core나 `TransactionScope`로 연 트랜잭션 안, 그리고 EF Core 없이, 예를 들어 연결에서 직접 또는 SQL로 연 트랜잭션 안. 일부는 DB 클라이언트의 오류로 끝나며, 어느 쪽이든 아무것도 저장되지 않습니다. |
| PostgreSQL | EF Core나 `TransactionScope`로 연 트랜잭션 안. **EF Core 없이 연 트랜잭션은 EmailOtp가 보지 못합니다.** 예를 들어 Npgsql 연결에서 직접 또는 SQL로 연 것입니다. 그 안에서 한 검증은 롤백으로 되돌아갈 수 있고, 요청은 메일을 보낸 뒤 실패할 수 있습니다. 그 안에서 EmailOtp를 부르지 말고, EmailOtp의 `DbContext` 연결을 그런 트랜잭션을 여는 코드와 함께 쓰지 마세요. [PostgreSQL에서](upgrading.md#postgresql에서)를 보세요. |

분산 트랜잭션은 시험하지 않았습니다. 이 확인을 끄는 옵션은 없습니다. 먼저 검증한 뒤 트랜잭션을 시작하세요:

```csharp
var result = await otp.VerifyAsync(email, code, "password-reset", ct);
if (!result.Succeeded) return Results.BadRequest();

await using var tx = await db.Database.BeginTransactionAsync(ct);
// 비밀번호를 바꾼 뒤 커밋
await tx.CommitAsync(ct);
```

이후 작업이 실패해도 코드는 사용된 상태로 남으며, 사용자는 새 코드를 요청하면 됩니다. 재시도 실행 전략을 켜면 EF
Core는 직접 여는 트랜잭션을 `CreateExecutionStrategy().ExecuteAsync(...)`로 감싸라고 요구합니다. 이때 EmailOtp 호출은
그 블록 밖에 두세요.

`RequestAsync`, `IssueAsync`, `ConfirmDeliveredAsync`, `ReportDeliveryFailedAsync`도 같습니다. 트랜잭션 전이나 뒤에
부르세요. 트랜잭션의 일부로 코드를 보내려면 [직접 연 트랜잭션 안의 호출](upgrading.md#직접-연-트랜잭션-안의-호출)을 보세요.

## 발급과 발송 나누기

`RequestAsync`는 요청이 기다리는 동안 메일을 보냅니다. 메일을 다른 곳에서 보내려면(예: 같은 프로세스의 백그라운드 작업자)
`AddEmailOtp`가 등록하는 `IEmailOtpIssuer`를 쓰세요. `IEmailOtpSender`가 없어도 됩니다.

```csharp
public sealed record OtpMail(EmailOtpIssuedCode Issued);

// 요청에서: 코드를 발급하고 같은 프로세스의 작업자에게 넘깁니다.
var issued = await issuer.IssueAsync(email, "login", ct);
await channel.Writer.WriteAsync(new OtpMail(issued), ct);

// 작업자에서: 메일을 보낸 뒤 결과를 EmailOtp에 알립니다.
await foreach (var item in channel.Reader.ReadAllAsync(ct))
{
    try
    {
        await mail.SendAsync(item.Issued.Email, item.Issued.RevealCode(), ct);
        var outcome = await issuer.ConfirmDeliveredAsync(item.Issued.Ticket, ct);
        // deadline이 지났거나 나중에 발급한 코드가 활성이면 outcome.Status는 NotActivated입니다.
    }
    catch (MailException)
    {
        await issuer.ReportDeliveryFailedAsync(item.Issued.Ticket, ct);
    }
}
```

- **`IssueAsync`**는 코드를 활성화하지 않고 저장합니다. 지금 활성인 코드는 그대로 유효합니다. 메일은 정규화된 주소인
  `Issued.Email`로 보내세요. 코드는 메서드인 `RevealCode()`가 돌려주므로 직렬화기와 `ToString()`에는 나오지 않습니다. 로그에
  남기지 마세요.
- **`ConfirmDeliveredAsync`**는 코드를 활성화하고, 활성이던 코드를 대체합니다. `RequestAsync`가 발송 뒤에 하는 일과 같습니다.
  `DeliveryDeadline`이 지났거나 나중에 발급한 코드가 이미 활성이면 결과는 `NotActivated`이고, 활성 코드는 그대로입니다.
  `Activated`는 발송 확인이 받아들여졌다는 뜻입니다. 같은 ticket으로 다시 부르면 그 사이 코드가 사용, 잠김, 교체됐더라도
  같은 결과를 돌려줍니다.
- **`ReportDeliveryFailedAsync`**는 코드를 끝냅니다. 활성이던 코드는 그대로 유효합니다. 확인이 성공한 뒤에는 아무 일도 하지
  않으므로, 늦게 온 실패 보고가 확인된 코드를 끄지 않습니다.
- **예외가 난 뒤에는**(취소나 DB 오류) 그 호출이 커밋됐는지 알 수 없습니다. 같은 ticket으로 다시 불러도 안전합니다. 다시
  부른 확인은 그 사이 코드가 사용됐거나 교체됐으면 `NotActivated`를 돌려줄 수 있습니다. 예외로 끝난 확인 뒤의 실패 보고는,
  그 확인이 커밋됐더라도 코드를 끝냅니다. 이때 사용자는 새 코드를 요청하면 됩니다.
- **확인하지 않은 코드**는 검증되지 않습니다. `DeliveryDeadline`(발급 시각 + `Expiry`)에 끝나고 `PurgeExpiredAsync`가 지웁니다.
- 같은 ticket으로 두 호출이 동시에 들어오면 두 번째는 `InvalidOperationException`을 던집니다.

ticket은 그것을 발급한 프로세스의 같은 루트 `IServiceProvider` 안에서만 동작합니다. scope 사이에는 넘길 수 있지만(예: 요청에서
작업자로), 다른 service provider, 다른 프로세스, 애플리케이션의 다른 인스턴스, 재시작 뒤에는 `ArgumentException`으로
거부됩니다. ticket에는 공개 데이터가 없고 직렬화할 수 없습니다. 애플리케이션 코드와 EmailOtp 사이의 계약이며, 같은 프로세스의
다른 코드를 막는 보호 장치가 아닙니다. 코드를 활성화하거나 끝내는 `IEmailOtpStore`의 메서드는 store 구현용입니다.
`IEmailOtpIssuer`를 쓰세요.

지원하지 않는 것:

- ticket을 다른 프로세스, 다른 인스턴스, 애플리케이션의 다음 실행으로 넘기기. 프로세스보다 오래 남는 큐에는 코드가 아니라
  보낼 내용(주소와 purpose)을 넣으세요. 작업자가 항목을 꺼낼 때 `IssueAsync`를 불러 새 코드를 보내면 됩니다.
- 자동 재발송과 정확히 한 번 발송. 여기서 라이브러리는 아무것도 보내지 않으며, 메일을 몇 번 보낼지는 애플리케이션이
  정합니다. 확인 전에 같은 코드를 여러 번 보낼 수 있습니다.
- 코드를 평문으로 저장하기. EmailOtp는 해시만 저장합니다.

## 해시 형식과 비밀 교체

EmailOtp는 코드를 `Secret`으로 만든 HMAC-SHA256 해시로만 저장합니다. 기본값으로는 꺼져 있는 두 설정을 쓰면 새 코드의 해시
방식을 바꾸거나, 진행 중인 코드를 깨지 않고 비밀을 교체할 수 있습니다.

```csharp
builder.Services.AddEmailOtp(o =>
{
    o.Secret = builder.Configuration["EmailOtp:Secret"]!;   // 새 코드에 쓰는 비밀
    o.SecretKeyId = 2;                                     // 그 ID, 1~255. ID는 다시 쓰지 마세요
    o.HashFormat = EmailOtpHashFormat.V2;
    o.PreviousSecrets.Add(new EmailOtpPreviousSecret(1, builder.Configuration["EmailOtp:PreviousSecret"]!));
});
```

`appsettings.json`에서는 이전 비밀을 `{ "KeyId": 1, "Secret": "..." }`의 배열로 씁니다.

- **`HashFormat`**: 기본값 `V1`은 0.2.x와 같은 형식입니다. `V2`는 코드마다 만든 무작위 값, 이메일, purpose까지 해시에
  묶고 키 ID를 기록합니다. 검증은 이 값과 상관없이 두 형식을 모두 받으므로 언제든 `V1`로 되돌릴 수 있고, 진행 중인 코드도
  계속 동작합니다.
- **`PreviousSecrets`**: 새 코드에는 쓰지 않지만 그 비밀로 만든 코드는 계속 검증하는 비밀입니다. 최대 8개입니다. 각각
  `Secret`과 같은 규칙(16바이트 이상)을 따르고, 키 ID는 서로 다르며 `SecretKeyId`와도 달라야 합니다.

둘 다 내장 hasher와 `IEmailOtpHashMatchingStore`를 구현한 store가 필요합니다. Entity Framework Core store는 이를
구현합니다. 직접 만든 `IEmailOtpHasher`나, 이를 구현하지 않은 직접 만든 store와 함께 쓰면 `RequestAsync`, `VerifyAsync`,
`IssueAsync`가 `InvalidOperationException`을 던지고 아무것도 저장하지 않습니다. 설정을 고칠 때까지 로그인이 멈춥니다.
기본값이면 직접 만든 hasher와 store는 지금처럼 동작합니다.

### 켜는 순서

1. 애플리케이션의 **모든** 인스턴스를 기본값 그대로 이 버전으로 올립니다. 이전 버전은 `V2` 코드를 오답으로 보고 시도를
   깎으며, `Secret`만 압니다.
2. `HashFormat = V2`로 바꿉니다. 새 코드는 이 형식을 쓰고, 기존 코드는 계속 동작합니다.
3. 비밀 교체는 필요할 때 아래처럼 합니다. 2와는 상관없습니다.

### 비밀 교체

| | 계획된 교체 | 비밀이 유출됐거나 그럴 가능성이 있을 때 |
|---|---|---|
| 할 일 | 새 비밀을 새 `SecretKeyId`와 함께 `Secret`에 넣고, 이전 비밀은 이전 ID로 `PreviousSecrets`에 옮깁니다. | 유출된 비밀을 `Secret`과 `PreviousSecrets`에서 바로 뺍니다. 새 ID와 새 비밀을 씁니다. |
| 진행 중인 코드 | 계속 동작합니다. | 유출된 비밀로 만든 코드는 오답이 됩니다. 사용자는 새 코드를 요청합니다. |
| 이전 비밀을 뺄 때 | 모든 인스턴스가 새 설정을 쓰게 된 뒤 `Expiry`의 두 배(기본 20분)가 지나면 뺍니다. 더 오래 두지 마세요. 오래 둘수록 노출 기간이 길어집니다. `Expiry`를 바꿨다면 큰 값으로 셉니다. | — |

모르는 키 ID, 뺀 비밀, 읽을 수 없는 해시로 만든 코드는 오답입니다. 시도 1회로 세며, 다른 방법으로 구분해 알려 주지
않습니다. 새 비밀에 예전에 쓴 ID를 주지 마세요.

### 되돌리기

- `V2`에서 `V1`로 바꾸는 것은 안전합니다.
- 0.2.x로 되돌리면 `V2`로 만든 코드와 0.2.x가 모르는 비밀로 만든 코드는 오답이 됩니다. 이를 피하려면 `HashFormat = V1`로
  바꾸고 0.2.x가 쓸 비밀을 `Secret`에 둔 채 `Expiry`의 두 배만큼 기다린 뒤 되돌리세요.
