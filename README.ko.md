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
| `EmailOtpConcurrencyException` | 둘 다 | 내장 재시도 뒤에도 충돌이 남았거나, 코드의 deadline이 지난 뒤 발송이 끝남 |
| sender가 던진 예외 | `RequestAsync` | 발송 실패. 새 코드는 활성화되지 않음 |

`RequestAsync` 전에 계정을 조회한다면, 계정이 있든 없든 응답이 같도록 이 예외들을 처리하세요.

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
  시도 제한, 병렬 요청과 병렬 검증을 확인합니다. 이 저장소의 코드를 시험하는 것이며, nuget.org에 이미 게시된 패키지를
  시험하는 것은 아닙니다. **다른 DB와 버전은 시험하지 않았습니다.** 동작할 수는 있으나 확인된 것은 아닙니다.
- **0.2.0은 재시도 실행 전략을 지원하지 않습니다.** `EnableRetryOnFailure`(SQL Server, Azure SQL) 같은 재시도 전략을
  켜면 `RequestAsync`가 메일을 보낸 *뒤에* `InvalidOperationException`을 던지고, 그 코드는 동작하지 않습니다.
  `RequestAsync` 호출을 `CreateExecutionStrategy().ExecuteAsync(...)`로 감싸지 마세요. 재시도할 때마다 메일이 다시
  나갑니다. 대신 재시도 전략이 없는 전용 컨텍스트를 EmailOtp에 주세요:
  ```csharp
  builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlServer(cs, sql => sql.EnableRetryOnFailure()));
  builder.Services.AddDbContext<OtpDbContext>(o => o.UseSqlServer(cs));   // modelBuilder.AddEmailOtp() 호출
  // ...
      .UseEntityFramework<OtpDbContext>()
  ```
- **동시 발급:** activation은 기존 코드 supersede + 새 코드 promote를 **한 트랜잭션 안에서 원자적으로** 수행합니다
  (실패 시 rollback이 기존 active를 복원 → 교체 실패가 슬롯을 코드 없는 상태로 남기지 않음). SQLite에서는
  트랜잭션이 **`BEGIN IMMEDIATE`** 라서 BEGIN 시점에 write 소유권을 잡고, 같은 슬롯에 대한 두 activation이
  겹쳐도 거기서 직렬화되어 shared→exclusive 락 업그레이드 deadlock을 피하며, **delivery deadline 검사도 write
  소유권 확보 후 평가**됩니다. SQLite에서 겹치는 activation과 rollback을 테스트했습니다.
  다른 provider는 일반 트랜잭션을 씁니다. SQL Server와 PostgreSQL에서 같은 주소의 병렬 요청을 시험하지만, 락을
  기다리는 동안에도 deadline 검사가 유지되는지는 **자동 테스트로 확인하지 않았습니다**. 인식된
  transient-lock/concurrency 충돌은 bounded retry(jitter 포함), 지속적 충돌은 transient `EmailOtpConcurrencyException`으로 표면화됩니다(요청 재시도).
- **단일 active 슬롯**은 `(Email, Purpose) WHERE [Status] = 0` **filtered unique index**로 보장됩니다.
  partial/filtered unique index를 지원하는 provider가 필요합니다 — SQLite·SQL Server는 작성한 그대로
  생성됩니다. PostgreSQL은 partial index는 되지만 식별자 quoting이 달라, provider에 맞는 필터를 넘기세요:
  ```csharp
  modelBuilder.AddEmailOtp(activeIndexFilter: "\"Status\" = 0"); // 예: PostgreSQL
  ```
- **동시성 토큰:** `RowVersion`은 **application-managed** 토큰으로, store가 매 write마다 회전시킵니다.
  SQL Server의 auto-update `rowversion`에 **의존하지 않으므로**, 그것이 없는 provider(SQLite 등)에서도
  낙관적 동시성이 동일하게 동작합니다.
- **`PurgeExpiredAsync(now)`** 는 **감사 로그 보존용이 아니라 maintenance cleanup**입니다. status와 무관하게
  `ExpiresAt <= now`인 모든 challenge를 삭제합니다(만료된 active 행 포함). 만료되지 않은 행은 유지됩니다.
  백그라운드 작업에서 주기적으로 호출하고, 이력이 필요하면 별도로 감사 로그를 남기세요.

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

`IEmailOtpStore`에는 만료 row 정기 정리를 위한 `PurgeExpiredAsync(now)`도 있습니다.

## 기여하기

[기여 안내(영어)](https://github.com/z0rimo/EmailOtp/blob/main/CONTRIBUTING.md)를 참고하세요.

## 라이선스

MIT
