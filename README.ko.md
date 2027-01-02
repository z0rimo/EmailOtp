# EmailOtp

[![NuGet](https://img.shields.io/nuget/v/Zolab.EmailOtp)](https://www.nuget.org/packages/Zolab.EmailOtp)

[English](README.md) | **한국어**

**ASP.NET Core용 이메일 매직코드(일회용 비밀번호) 기반 패스워드리스 로그인.**

EmailOtp는 수명이 짧은 코드를 만들어 이메일 발송 코드에 넘기고, 한 번만 검증합니다. "이메일로 6자리 코드를 보냈습니다"
방식입니다.

- **1회 사용**: 요청이 동시에 들어와도 코드는 원자적으로 한 번만 소비됩니다.
- **시도 제한**: 기본 설정에서 5번 틀리면 코드가 잠깁니다.
- **해시 저장**: 코드는 평문이 아니라 서버 측 비밀값을 쓴 HMAC-SHA256으로 저장됩니다.
- **EF Core 저장소**: SQL Server, PostgreSQL, SQLite에서 시험합니다. PostgreSQL은 15~18을 지원합니다.
  [DB 호환성(영어)](https://github.com/z0rimo/EmailOtp/blob/main/docs/INDEX.md#database-compatibility)을 보세요.
- **발송 방식 선택**: `RequestAsync`가 메일을 보내 주거나, [코드를 발급해 작업자에서 보낼](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/usage.md#발급과-발송-나누기) 수 있습니다.

TOTP/HOTP(`Otp.NET`, Google Authenticator)가 **아니며**, 사용자 생성이나 토큰 발급은 하지 않습니다. 이미 ASP.NET Core
Identity를 쓰고 있다면 그 이메일 토큰 제공자로 충분할 수 있습니다. [차이점](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/design.md)을 참고하세요.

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

테스트가 있는 실행 예제(영어): 요청 제한을 갖춘 [최소 API](https://github.com/z0rimo/EmailOtp/tree/main/samples/MinimalApi)와
계정 존재를 드러내지 않는 [비밀번호 재설정](https://github.com/z0rimo/EmailOtp/tree/main/samples/AccountRecovery).

## 운영에 쓰기 전에

- **요청 제한을 추가하세요.** 두 엔드포인트 모두에 이메일, IP 등 여러 기준으로 겁니다. 시도 제한은 코드 하나만 보호할 뿐,
  요청 스팸은 막지 못합니다. [요청 제한](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/rate-limits.md)을 보세요.
- **EmailOtp는 직접 연 트랜잭션 밖에서 호출하세요.** 롤백하면 이미 쓴 코드가 다시 동작하고 오답 기록이 사라집니다.
  0.3.0부터 그런 호출은 거부됩니다. PostgreSQL에서는 EF Core 없이 연 트랜잭션을 감지하지 못합니다.
  [트랜잭션](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/usage.md#트랜잭션)을 참고하세요.
- **응답에 구체적인 이유를 담지 마세요.** `FailureReason`과 `RemainingAttempts`를 사용자에게 보여 주지 말고,
  [예외를 처리](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/usage.md#처리해야-할-예외)하세요.
- **계정을 조회할 때 이메일을 정확히 비교하세요.** DB 콜레이션 때문에 주소가 다른 계정이 나올 수 있습니다.
- **`DbContext`를 확인하세요.** 충돌을 숨기거나 저장을 건너뛰는 `SaveChanges` 재정의나 인터셉터가 있으면 1회 사용과 시도
  제한이 깨질 수 있습니다. [Provider 참고](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/providers.md)를 보세요.
- **0.2.2 이하를 PostgreSQL에서 쓴다면** 인덱스 필터를 넘기세요: `modelBuilder.AddEmailOtp(activeIndexFilter: "\"Status\" = 0")`.
  0.3.0부터는 PostgreSQL용 필터를 알아서 고릅니다. 넘겨도 그대로 동작합니다.
- **PostgreSQL에서는 `Email`과 `Purpose`를 평범하게 두세요.** `citext`와 비결정 콜레이션을 쓰지 마세요. 0.3.0부터 그런 표는
  요청을 멈춥니다. [스키마 확인](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/providers.md#postgresql의-스키마-확인)을 보세요.
- **`IEmailOtpStore`의 `PurgeExpiredAsync`를** 주기적으로 호출해 만료된 코드를 지우세요.

이유는 [보안 설명](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/design.md#보안)에 있습니다.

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
| `HashFormat`                      | `V1`         | 새 코드의 형식. [해시 형식과 비밀 교체](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/usage.md#해시-형식과-비밀-교체) 참고. |
| `SecretKeyId`                     | `1`          | `Secret`의 ID. 1~255. |
| `PreviousSecrets`                 | *(비어 있음)* | 이전 코드를 계속 검증하는 비밀. 최대 8개. |

잘못된 설정(예: pepper 누락/길이 부족)은 `ValidateOnStart`로 startup에서 즉시 실패합니다.

## Purpose (다용도)

`RequestAsync`/`VerifyAsync`는 `purpose`(기본값 `"login"`)를 받습니다. 같은 이메일이라도 용도별로
독립적인 코드를 보유할 수 있습니다 — `"login"`, `"email-change"`, `"password-reset"` 등. purpose는 대소문자를 구분합니다.

## 문서

- [설계와 보안](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/design.md): 코드의 수명주기와 보호 범위
- [예외와 트랜잭션](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/usage.md)
- [Provider 및 저장소 참고](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/providers.md): 시험한 DB, 재시도, 인덱스, 열 형식
- [확장하기](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/extending.md): store, sender, hasher, 코드 생성기, 정규화 교체
- [문제 해결](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/troubleshooting.md): 자주 만나는 오류와 해결 방법
- [전체 목차(영어)](https://github.com/z0rimo/EmailOtp/blob/main/docs/INDEX.md)

## 업그레이드

- **0.2.2에서:** SQL Server에서는 0.3.0에 마이그레이션이 필요합니다. `Email`과 `Purpose`가 이진 콜레이션을 씁니다. 먼저
  올리고 마이그레이션은 나중에 하려면 `DatabaseCollation`을 고르세요. 마이그레이션이 필요 없지만 보호 범위가 더 좁습니다.
- **0.2.1에서:** 0.2.2는 버그를 고칩니다. 마이그레이션은 필요 없고 API는 그대로입니다.
- **0.2.0 이하에서:** 0.2.1이 보안 문제를 고쳤습니다. **모든 인스턴스를 업데이트하고, 이전 버전으로 롤백하지 마세요.**
  마이그레이션은 필요 없습니다.

[업그레이드 안내](https://github.com/z0rimo/EmailOtp/blob/main/docs/ko/upgrading.md)를 참고하세요.

## 기여하기

[기여 안내(영어)](https://github.com/z0rimo/EmailOtp/blob/main/CONTRIBUTING.md)를 참고하세요.

## 라이선스

MIT
