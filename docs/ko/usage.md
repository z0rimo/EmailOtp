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

`RequestAsync` 전에 계정을 조회한다면, 계정이 있든 없든 응답이 같도록 이 예외들을 처리하세요.

## 트랜잭션

**롤백될 수 있는 트랜잭션 안에서 `VerifyAsync`를 호출하지 마세요.** EmailOtp는 애플리케이션의 `DbContext`로 기록하므로,
롤백하면 시도 횟수와 코드 사용 기록도 함께 되돌아갑니다. 오답이 집계되지 않고, 이미 쓴 코드가 다시 동작합니다. 먼저
검증한 뒤 트랜잭션을 시작하세요:

```csharp
var result = await otp.VerifyAsync(email, code, "password-reset", ct);
if (!result.Succeeded) return Results.BadRequest();

await using var tx = await db.Database.BeginTransactionAsync(ct);
// 비밀번호를 바꾼 뒤 커밋
await tx.CommitAsync(ct);
```

이후 작업이 실패해도 코드는 사용된 상태로 남으며, 사용자는 새 코드를 요청하면 됩니다. 재시도 실행 전략을 켜면 EF
Core는 직접 여는 트랜잭션을 `CreateExecutionStrategy().ExecuteAsync(...)`로 감싸라고 요구합니다. 이때 `VerifyAsync`는
그 블록 밖에 두세요.

`RequestAsync`도 직접 연 트랜잭션 안에서 호출하지 마세요. 내부에서 트랜잭션을 시작하므로 메일을 보낸 뒤에 실패합니다.
