# EmailOtp

[English](README.md) | **한국어**

**ASP.NET Core용 이메일 매직코드(일회용 비밀번호) 기반 패스워드리스 로그인.**

[문서 목차(영어)](https://github.com/z0rimo/EmailOtp/blob/main/docs/INDEX.md)

> ⚠️ 이것은 TOTP/HOTP(`Otp.NET`, Google Authenticator 등)가 **아닙니다**. 공유 비밀키도,
> 시간 윈도우 알고리즘도 없습니다. 대신 서버가 **짧은 수명의 코드를 생성·전달(이메일/SMS 등)하고,
> 그 코드의 전체 수명주기를 데이터베이스에서 관리**합니다 — Slack, Notion 등이 쓰는
> "이메일로 6자리 코드를 보냈습니다" 패턴입니다.

## 왜 필요한가

ASP.NET Core Identity의 이메일 토큰 제공자로도 짧은 코드를 메일로 보낼 수 있습니다. 다만 그 코드는 시각과
사용자의 security stamp로 계산한 값이라 발급·사용 기록이 남지 않고, Identity 사용자가 있어야 합니다. 이미
Identity를 쓰고 있고 그것으로 충분하다면 그 기능을 쓰세요. 저장형 코드를 직접 구현하면 보통 정작 중요한 부분을
놓칩니다: **원자적 일회성 소비**, **동시성 환경에서의 무차별 대입 시도 제한**,
**작은 코드 공간의 안전한 해싱**. EmailOtp는 딱 그 부분만 패키지화했고, 그 이상은 하지 않습니다 —
사용자 생성이나 토큰 발급은 **하지 않습니다**. 코드 검증은 그 사람이 해당 받은편지함을 통제한다는
사실만 증명할 뿐이며, 그다음(사용자 조회/생성, JWT·쿠키 발급)은 애플리케이션의 몫으로 남습니다.

## 모델

EmailOtp는 **`(email, purpose)` 슬롯당 active challenge를 1개만** 유지합니다. 새 코드는 먼저
`PendingDelivery`로 저장되고 **발송이 성공한 뒤에야 active로 승격**되며 이전 코드를 supersede합니다 —
그래서 한 슬롯에 살아있는 코드가 둘이 되지 않고, 전달되지 않은 코드는 검증 자체가 불가능합니다.
challenge 수명주기: `PendingDelivery → Active → (Verified | Superseded | Expired | Locked)`,
또는 `PendingDelivery → DeliveryFailed`. filtered unique index와 낙관적 동시성 토큰이 동시 요청
환경에서도 single-active 불변식을 보장합니다.

이메일과 purpose는 **정확히 같은지** 비교합니다. 이메일은 먼저 정규화합니다(앞뒤 공백 제거, 기본 설정에서는 소문자
변환). purpose는 받은 그대로 쓰므로 `"Login"`과 `"login"`은 서로 다릅니다. DB 콜레이션이 다른 값을 같다고 보더라도,
코드는 발급받은 이메일과 purpose로만 검증됩니다.

## 보안

- 코드는 평문이나 단순 SHA-256이 아니라 **HMAC-SHA256 + 서버 측 pepper**로 저장됩니다.
  6자리 코드는 경우의 수가 100만개뿐이라, 키 없는 해시는 DB 유출 시 손쉽게 역산됩니다.
  pepper(DB **밖**에, 예를 들어 환경변수로 보관)가 이를 차단합니다.
- **일회성**: 검증된 코드는 원자적으로(낙관적 동시성) 소비되어, race 상황에서도 재사용·이중소비가
  불가능합니다.
- **시도 제한**: 오답은 compare-and-set으로 카운트되며, 상한 도달 즉시 challenge가 **Locked** 됩니다.
  동시 제출 환경에서도 상한이 유지됩니다.
- **crash-safe 발급 / 코드 미잔존**: 새 코드는 `PendingDelivery`로 저장되어 발송 성공 전까지 검증
  불가능하며, 성공 시에만 atomic하게 active로 승격됩니다. 활성화 전 크래시나 발송 실패는 이전 코드를
  그대로 두고 미전달 코드를 절대 활성화하지 않습니다. 버려진 pending 행은 만료되어 `PurgeExpiredAsync`로
  제거됩니다. 발송이 너무 느려 pending 코드의 전달 deadline이 지났다면, 활성화는 거부되어(pending이 만료)
  더 새롭고 유효한 active 코드를 supersede하지 않습니다.
- `FailureReason`**뿐 아니라 `RemainingAttempts`도** 사용자에게 그대로 노출하지 마세요 — 응답은 generic하게
  유지합니다(아래 참고). 둘 다 logging / metrics / 내부 처리 용도로만 사용하세요.
- **애플리케이션 코드에서도 정확히 비교하세요.** 검증된 이메일로 계정을 조회하면 DB 콜레이션 때문에 주소가 다른
  계정이 나올 수 있습니다. 로그인시키기 전에 저장된 주소가 검증된 주소와 정확히 같은지 확인하세요.
- **EF Core 로그를 개인정보로 다루세요.** SQL Server에서 같은 주소의 첫 요청 두 개가 동시에 들어오면, EmailOtp가
  재시도하기 전에 EF Core가 충돌을 로그에 남기며 그 문구에 이메일 주소가 들어갈 수 있습니다.

> **레이트 리미팅은 소비자 책임입니다.** challenge별 시도 제한은 *하나의* 코드 추측만 막을 뿐, 요청 스팸,
> 반복적인 challenge 교체, 분산 남용, 엔드포인트 플러딩은 막지 못합니다. 공개 전에 request·verify 양쪽
> 엔드포인트에 email·IP 및 광범위한 남용 신호 기준의 애플리케이션 레벨 throttling을 추가하세요.

## 설치

```bash
dotnet add package Zolab.EmailOtp                 # 저장소 독립 코어
dotnet add package Zolab.EmailOtp.EntityFramework # EF Core 저장소 어댑터
```

패키지 ID는 `Zolab.`으로 시작하지만 네임스페이스는 그렇지 않습니다:

| 패키지 ID                        | 네임스페이스               |
|----------------------------------|----------------------------|
| `Zolab.EmailOtp`                 | `EmailOtp`                 |
| `Zolab.EmailOtp.EntityFramework` | `EmailOtp.EntityFramework` |

대상 프레임워크: **net8.0, net9.0, net10.0**.

EF Core 데이터베이스 provider도 필요합니다. 대상 프레임워크와 같은 메이저 버전을 쓰세요. `--version`을 생략하면
NuGet이 최신 버전을 고르는데, 그 버전이 대상 프레임워크를 지원하지 않을 수 있습니다:

```bash
dotnet add package Microsoft.EntityFrameworkCore.Sqlite --version "10.*" # net10.0용. net9.0은 "9.*", net8.0은 "8.*"
```

## 빠른 시작 (ASP.NET Core + EF Core)

아래 세 파일이 완전한 앱입니다. `dotnet new web -f net10.0`과 위 패키지에서 시작하세요.

**1. `AppDbContext.cs` — DbContext에 엔티티를 매핑합니다:**

```csharp
using EmailOtp.EntityFramework;
using Microsoft.EntityFrameworkCore;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.AddEmailOtp();   // EmailOtpChallenges 테이블 추가
}
```

**2. `SmtpOtpSender.cs` — 전달을 구현합니다:**

```csharp
using EmailOtp;

public sealed class SmtpOtpSender : IEmailOtpSender
{
    public Task SendAsync(string email, string code, string purpose, CancellationToken cancellationToken = default)
    {
        // 원하는 방식으로 `code`를 `email`로 전송. 로그에는 남기지 마세요
        return Task.CompletedTask;
    }
}
```

**3. `Program.cs` — 등록하고 사용합니다:**

```csharp
using EmailOtp;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite("Data Source=app.db"));

builder.Services
    .AddEmailOtp(o => o.Secret = builder.Configuration["EMAILOTP_PEPPER"]!)
    .UseEntityFramework<AppDbContext>()
    .AddSender<SmtpOtpSender>();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();   // 개발용. 운영에서는 마이그레이션을 쓰세요

app.MapPost("/auth/request-code", async (RequestCode body, IEmailOtpService otp, CancellationToken ct) =>
{
    await otp.RequestAsync(body.Email, cancellationToken: ct);
    return Results.Ok();   // 주소 존재 여부를 노출하지 않습니다
});

app.MapPost("/auth/verify-code", async (VerifyCode body, IEmailOtpService otp, CancellationToken ct) =>
{
    var result = await otp.VerifyAsync(body.Email, body.Code, cancellationToken: ct);
    if (!result.Succeeded)
        return Results.BadRequest("Invalid or expired code.");   // generic하게 유지

    // ↓ 여기부터는 애플리케이션의 몫 — EmailOtp는 여기서 멈춥니다
    // var user = await users.GetOrCreateAsync(result.Email);
    // var jwt  = tokens.Issue(user);
    return Results.Ok();
});

app.Run();

// 쿼리 문자열이 아니라 JSON 본문으로 받습니다. URL은 접근 로그에 남습니다.
public sealed record RequestCode(string Email);
public sealed record VerifyCode(string Email, string Code);
```

**4. 16바이트 이상의 pepper로 실행합니다** (DB가 아니라 환경변수나 시크릿 저장소에서):

```bash
EMAILOTP_PEPPER="$(openssl rand -base64 32)" dotnet run
```

재시작하거나 인스턴스가 여러 개여도 같은 값을 유지하세요. 다른 pepper로 발급한 코드는 검증되지 않습니다.

### 처리해야 할 예외

틀렸거나 만료됐거나 이미 쓴 코드는 `VerifyAsync`의 결과로 알려 줍니다. 다음 경우에는 예외가 발생합니다:

| 예외 | 발생 위치 | 경우 |
|------|-----------|------|
| `ArgumentException` | 둘 다 | 이메일이나 purpose가 비었거나 너무 길거나, 이메일에 `@`가 없음 |
| `ArgumentException` | `RequestAsync` | 이메일이나 purpose가 DB에서 다른 값으로 돌아옴([열 형식](#provider-및-저장소-참고) 참고). 메일은 나가지 않음 |
| `InvalidOperationException` | 둘 다 | `DbContext`가 변경을 저장하지 않았거나, 조회가 [지연된 복제본](#provider-및-저장소-참고)으로 가서 새 행을 다시 읽지 못함. 설정을 고쳐야 하며 재시도로는 해결되지 않음 |
| `EmailOtpConcurrencyException` | 둘 다 | 내장 재시도 뒤에도 충돌이 남았거나, 코드의 deadline이 지난 뒤 발송이 끝남 |
| sender가 던진 예외 | `RequestAsync` | 발송 실패. 새 코드는 활성화되지 않음 |

`RequestAsync` 전에 계정을 조회한다면, 계정이 있든 없든 응답이 같도록 이 예외들을 처리하세요.

### 트랜잭션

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

## 설정 (`EmailOtpOptions`)

| 옵션                              | 기본값       | 비고 |
|-----------------------------------|--------------|------|
| `Secret`                          | *(필수)*     | HMAC pepper. 16바이트 이상. DB 밖에 보관. |
| `CodeLength`                      | `6`          | 4~12 자리. |
| `Expiry`                          | `10분`       | 코드 수명. |
| `MaxAttempts`                     | `5`          | challenge가 잠기기 전까지 허용 오답 횟수. |
| `NormalizeEmailToLowerInvariant`  | `true`       | 정규화 시 이메일 소문자 변환. |
| `MaxEmailLength`                  | `320`        | 더 긴 이메일은 거부. 3~320. |
| `MaxPurposeLength`                | `64`         | 더 긴 purpose는 거부. 1~64. |

잘못된 설정(예: pepper 누락/길이 부족)은 `ValidateOnStart`로 startup에서 즉시 실패합니다.

## Purpose (다용도)

`RequestAsync`/`VerifyAsync`는 `purpose`(기본값 `"login"`)를 받습니다. 같은 이메일이라도 용도별로
독립적인 코드를 보유할 수 있습니다 — `"login"`, `"email-change"`, `"password-reset"` 등.

## Provider 및 저장소 참고

- **시험한 DB:** `main` 브랜치의 CI가 net8.0, net9.0, net10.0에서 **SQL Server 2022**(`READ_COMMITTED_SNAPSHOT`
  끔·켬), **PostgreSQL 17**(아래의 인덱스 필터 사용), **SQLite**로 통합 테스트를 실행합니다. 1회 사용, 새 코드로 교체,
  시도 제한, 병렬 요청과 병렬 검증을 확인합니다. 이 시험을 통과한 커밋에서만 릴리스를 게시할 수 있습니다.
  **다른 DB와 버전은 시험하지 않았습니다.** 동작할 수는 있으나 확인된 것은 아닙니다.
- **재시도 실행 전략**(`EnableRetryOnFailure` 등)을 쓸 수 있습니다(SQL Server와 PostgreSQL에서 시험). 일시적인 오류가
  나면 메일을 보낸 뒤의 DB 단계만 반복하므로 메일이 다시 나가지 않습니다. `RequestAsync`를 직접
  `CreateExecutionStrategy().ExecuteAsync(...)`로 감싸지는 마세요. 메일 발송을 포함한 호출 전체가 반복됩니다. 0.2.0
  때문에 EmailOtp에 재시도 없는 전용 컨텍스트를 주었다면 그대로 동작하지만, 더는 필요하지 않습니다.
  알려진 제한: `VerifyAsync`가 저장하는 중에 연결이 끊기면, 재시도 전략 때문에 맞는 코드가 소모되고도 `NotFound`가
  반환되거나 오답 1회가 2회로 집계될 수 있습니다. 이때 사용자는 새 코드를 요청하면 됩니다.
  알려진 제한: `VerifyAsync`는 저장하기 전에 만료를 확인합니다. 그 저장이 락을 기다려야 하면, 맞는 코드가 만료된
  뒤에도 저장이 기다린 시간만큼 받아들여질 수 있습니다.
- **동시 발급:** activation은 기존 코드 supersede + 새 코드 promote를 **한 트랜잭션 안에서 원자적으로** 수행합니다
  (실패 시 rollback이 기존 active를 복원 → 교체 실패가 슬롯을 코드 없는 상태로 남기지 않음). SQLite에서는
  트랜잭션이 **`BEGIN IMMEDIATE`** 라서 BEGIN 시점에 write 소유권을 잡고, 같은 슬롯에 대한 두 activation이
  겹쳐도 거기서 직렬화되어 shared→exclusive 락 업그레이드 deadlock을 피하며, **delivery deadline 검사도 write
  소유권 확보 후 평가**됩니다. SQLite에서 겹치는 activation과 rollback을 테스트했습니다.
  다른 provider는 일반 트랜잭션을 씁니다. SQL Server와 PostgreSQL에서 같은 주소의 병렬 요청을 시험합니다. 커밋
  직전에 deadline을 다시 확인하므로, 락을 기다리다 deadline을 넘긴 activation은 롤백되고 기존 코드가 유지됩니다.
  이 동작은 SQL Server와 PostgreSQL에서 시험합니다. 인식된
  transient-lock/concurrency 충돌은 bounded retry(jitter 포함), 지속적 충돌은 transient `EmailOtpConcurrencyException`으로 표면화됩니다(요청 재시도).
- **단일 active 슬롯**은 `(Email, Purpose) WHERE [Status] = 0` **filtered unique index**로 보장됩니다.
  partial/filtered unique index를 지원하는 provider가 필요합니다 — SQLite·SQL Server는 작성한 그대로
  생성됩니다. PostgreSQL은 partial index는 되지만 식별자 quoting이 달라, provider에 맞는 필터를 넘기세요:
  ```csharp
  modelBuilder.AddEmailOtp(activeIndexFilter: "\"Status\" = 0"); // 예: PostgreSQL
  ```
  이 인덱스는 DB 콜레이션을 따릅니다. 콜레이션이 서로 다른 두 주소를 같다고 보면 두 주소가 한 슬롯을 함께 씁니다. 한
  주소로 코드를 요청하면 다른 주소의 active 코드가 교체되지만, 어느 코드도 상대 주소로는 검증되지 않습니다. 요청 제한의
  기준을 이메일 문자열 하나로 두지 말고 클라이언트 IP 같은 다른 기준도 함께 쓰세요.
- **열 형식:** DB는 이메일과 purpose를 저장한 그대로 돌려줘야 합니다. 기본 매핑은 이 조건을 만족합니다. 매핑을 바꿔 값이
  다르게 돌아오면 `RequestAsync`가 메일을 보내기 전에 `ArgumentException`을 던집니다. 주소의 모든 문자를 담지 못하는
  유니코드 아닌 열(SQL Server의 `varchar`), 값을 공백으로 채우는 고정 길이 열, 대소문자를 바꾸는 값 변환기가 그
  예입니다.
- **주 DB를 읽게 하세요.** `RequestAsync`는 메일을 보내기 전에 새 행을 다시 읽습니다. 애플리케이션이 조회를 지연된 읽기
  복제본으로 보내면 `RequestAsync`가 `InvalidOperationException`을 던지고 메일을 보내지 않을 수 있습니다. 이때 오류 문구는
  `SaveChanges` 재정의를 가리키지만 원인은 그것이 아닙니다.
- **동시성 토큰:** `RowVersion`은 **application-managed** 토큰으로, store가 매 write마다 회전시킵니다.
  SQL Server의 auto-update `rowversion`에 **의존하지 않으므로**, 그것이 없는 provider(SQLite 등)에서도
  낙관적 동시성이 동일하게 동작합니다.
- **`SaveChanges` 재정의와 인터셉터:** 1회 사용과 시도 제한은 EF Core가 실제 저장 결과를 알려 준다는 전제로 동작합니다.
  `DbContext`나 인터셉터가 다음과 같이 동작하면 **보장되지 않습니다**.
  - 동시성 예외를 억제함(예: `ThrowingConcurrencyExceptionAsync`)
  - 저장을 건너뛰거나 롤백하고도 성공으로 알림
  - 충돌이 난 행을 자기 값으로 덮어씀("client wins")
  - 저장이 시작된 뒤 인터셉터 안에서 EmailOtp 행을 다시 읽음
  - `RowVersion`에 카운터처럼 예측할 수 있는 값을 넣으면서, 저장을 건너뛰거나 롤백하기도 함

  `SaveChangesAsync` 재정의에서 충돌을 잡아 행을 다시 읽고 다시 저장하는 것은 괜찮습니다. 다만 위처럼 예측할 수 있는
  값을 쓰는 경우는 예외입니다. 해당하는 것이 있으면, 그런 처리가 없는 `DbContext`를 EmailOtp 전용으로 쓰세요.
- **`PurgeExpiredAsync(now)`** 는 **감사 로그 보존용이 아니라 maintenance cleanup**입니다. status와 무관하게
  `ExpiresAt <= now`인 모든 challenge를 삭제합니다(만료된 active 행 포함). 만료되지 않은 행은 유지됩니다.
  백그라운드 작업에서 주기적으로 호출하고, 이력이 필요하면 별도로 감사 로그를 남기세요.

## 0.2.0 이하에서 업그레이드

0.2.1은 보안 문제를 고칩니다. 내용은 [변경 기록(영어)](https://github.com/z0rimo/EmailOtp/blob/main/CHANGELOG.md)에
있습니다. 마이그레이션은 필요 없습니다.

**모든 인스턴스를 업데이트하세요.** 모두 0.2.1로 바뀌고, 그 전에 발급한 코드가 만료된 뒤부터(기본 10분) 완전히 보호됩니다.
그때까지는 이전 버전 인스턴스가 검증하는 코드는 보호되지 않고, 그 인스턴스에서 이미 쓴 코드가 0.2.1에서 한 번 더
통할 수 있습니다. 이전 버전으로 롤백하지 마세요.

기다리지 않으려면 마지막 이전 버전 인스턴스를 내린 뒤 active 코드(`EmailOtpChallenges`에서 `Status = 0`인 행)를
지우세요. 이때 아직 코드를 쓰지 않은 사용자는 모두 새 코드를 요청해야 합니다. 자세한 내용은 변경 기록에 연결된 보안
권고에 있습니다.

대소문자를 구분하지 않는 DB에서 전에는 검증되던 다음 경우가 이제 `NotFound`를 반환합니다.

- 이메일의 대소문자가 코드를 요청할 때와 다르고, `NormalizeEmailToLowerInvariant`가 `false`이거나 직접 만든 정규화가
  대소문자를 유지하는 경우
- 발급과 검증에 쓴 purpose의 대소문자가 다른 경우(예: `"Login"`과 `"login"`)

기본 정규화를 그대로 쓰고, purpose는 상수로 한 번만 정의하세요.

## 확장성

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
던져야 합니다.

## 기여하기

[기여 안내(영어)](https://github.com/z0rimo/EmailOtp/blob/main/CONTRIBUTING.md)를 참고하세요.

## 라이선스

MIT
