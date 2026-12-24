# 문제 해결

[문서 목차(영어)](../INDEX.md) | [English](../troubleshooting.md)

EmailOtp를 앱에 넣을 때 자주 만나는 오류와 그때 보이는 메시지, 해결 방법입니다. 앱이 실행되는 동안
`RequestAsync`와 `VerifyAsync`가 던지는 예외는 [처리해야 할 예외](usage.md#처리해야-할-예외)를 보세요.

## 설치와 빌드

### `There are no versions available for the package 'EmailOtp'`

```text
error: There are no versions available for the package 'EmailOtp'.
```

패키지 ID는 `Zolab.`으로 시작합니다. 다음을 설치하세요:

```bash
dotnet add package Zolab.EmailOtp
dotnet add package Zolab.EmailOtp.EntityFramework
```

0.2.0 패키지 안의 README를 비롯한 예전 README에는 접두사가 없는 ID가 적혀 있습니다.

### `The type or namespace name 'Zolab' could not be found` (CS0246)

```text
error CS0246: The type or namespace name 'Zolab' could not be found (are you missing a using directive or an assembly reference?)
```

네임스페이스에는 접두사가 없습니다. `using EmailOtp;`와 `using EmailOtp.EntityFramework;`를 쓰세요.

### `does not have a parameter named 'ct'` (CS1739)

```text
error CS1739: The best overload for 'RequestAsync' does not have a parameter named 'ct'
```

`RequestAsync`와 `VerifyAsync` 모두 매개변수 이름이 `cancellationToken`입니다:

```csharp
await otp.RequestAsync(body.Email, cancellationToken: ct);
```

## 처음 실행할 때

### `EmailOtpOptions.Secret (pepper) must be at least 16 bytes`

```text
Microsoft.Extensions.Options.OptionsValidationException: EmailOtpOptions.Secret (pepper) must be at least 16 bytes. Inject a sufficiently long random value, e.g. via an environment variable.
```

secret이 없거나 너무 짧아서 앱이 시작할 때 멈춥니다. (콘솔 앱이나 테스트처럼 호스트가 없으면 EmailOtp를 처음 쓸 때
같은 예외가 납니다.) [빠른 시작](../../README.ko.md#빠른-시작-aspnet-core--ef-core)대로라면 앱을 실행하기 전에 환경 변수를 설정하세요:

```bash
EMAILOTP_PEPPER="$(openssl rand -base64 32)" dotnet run
```

이 값은 DB 밖에 두고, 모든 인스턴스와 재시작 뒤에도 같게 유지하세요. 다른 값으로 발급한 코드는 검증되지 않습니다.

### `no such table: EmailOtpChallenges`

```text
Microsoft.EntityFrameworkCore.DbUpdateException: An error occurred while saving the entity changes. See the inner exception for details.
Microsoft.Data.Sqlite.SqliteException: SQLite Error 1: 'no such table: EmailOtpChallenges'.
```

SQLite의 메시지이며, 다른 DB는 문구가 다릅니다. 테이블이 아직 없습니다. `DbContext`의 `OnModelCreating`에서
`modelBuilder.AddEmailOtp()`를 호출하는지 확인한 뒤 테이블을 만드세요:

- 운영 환경에서는 migration을 추가(`dotnet ef migrations add AddEmailOtp`)하고 적용합니다.
- 개발 환경에서만, 빠른 시작처럼 빈 DB에 `Database.EnsureCreated()`를 쓸 수 있습니다.

## 정리

### .NET 8 + EF Core 9에서 `PurgeExpiredAsync`가 `MissingMethodException`을 던짐

```text
System.MissingMethodException: Method not found: 'System.Threading.Tasks.Task`1<Int32> Microsoft.EntityFrameworkCore.RelationalQueryableExtensions.ExecuteDeleteAsync(System.Linq.IQueryable`1<!!0>, System.Threading.CancellationToken)'.
```

0.2.0~0.2.2에서 `net8.0`을 대상으로 하는 앱이 EF Core 9를 쓸 때 생깁니다. EF Core 9에서 `PurgeExpiredAsync`가
호출하는 메서드의 위치가 바뀌었기 때문입니다. 코드 요청과 검증은 영향을 받지 않습니다. 수정은 병합됐지만 아직
릴리스되지 않았습니다([변경 이력](../../CHANGELOG.md) 참고). 그때까지는 `net8.0`에서 EF Core 8을 쓰거나
`PurgeExpiredAsync`를 호출하지 마세요.

## 사용자 로그인

EmailOtp는 코드 검증에서 끝나고, 사용자를 로그인시키는 일은 앱이 합니다. 이 단계에서 자주 보이는 실수입니다:

### `'HttpContext' does not contain a definition for 'SignInAsync'` (CS1061)

```text
error CS1061: 'HttpContext' does not contain a definition for 'SignInAsync' and no accessible extension method 'SignInAsync' accepting a first argument of type 'HttpContext' could be found (are you missing a using directive or an assembly reference?)
```

`SignInAsync`는 ASP.NET Core의 확장 메서드입니다. `using Microsoft.AspNetCore.Authentication;`을 추가하세요.

## 그래도 안 되면

- [Provider 및 저장소 참고](providers.md): 인덱스 필터, 재시도 실행 전략, 열 형식, 읽기 복제본
- 메시지와 .NET·EF Core·DB 버전을 적어 [이슈를 여세요](https://github.com/z0rimo/EmailOtp/issues/new/choose).
  보안 문제는 [보안 정책](../../SECURITY.md)에 따라 비공개로 알려 주세요.
