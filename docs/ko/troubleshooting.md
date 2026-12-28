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

## 0.3.0으로 올린 뒤

0.3.0부터 EmailOtp는 코드를 발급하기 전마다 SQL Server와 PostgreSQL에서 표를 확인합니다. 확인이 요청을 멈추면
`RequestAsync`가 `EmailOtpSchemaException`을 던지고, 아무것도 저장하거나 보내지 않습니다. 앞서 발급한 코드는 계속
검증됩니다. 예외의 `Problem`이 이유를 알려 줍니다. 아래 메시지는 표 이름이 `EmailOtpChallenges`일 때이고, 실제
메시지에는 여러분의 표 이름이 나옵니다.

### SQL Server: `still have the database collation, as in 0.2.x`

```text
No code was issued: the Email and Purpose columns of table EmailOtpChallenges still have the database collation, as in 0.2.x. Apply your application's migrations, which change them to Latin1_General_100_BIN2. See https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-sql-server.
```

`Problem`은 `MigrationMissing`입니다. 0.3.0은 SQL Server에서 마이그레이션이 필요합니다. EF Core 도구로 마이그레이션을
추가하고 적용하세요. 순서는 [업그레이드](upgrading.md#022에서)에 있습니다. 패키지를 먼저 올리고 마이그레이션을 나중에
하려면 [`DatabaseCollation` 비교 방식](providers.md#비교-방식)을 고르세요. 보호가 약해집니다.

### SQL Server: `does not have the structure the mapping expects`

```text
No code was issued: table EmailOtpChallenges does not have the structure the mapping expects: the Email and Purpose columns already use Latin1_General_100_BIN2, but the mapping expects the database collation. Set EmailOtpModelOptions.SqlServerComparison to Binary. See https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-sql-server.
```

`Problem`은 `UnsupportedConfiguration`입니다. 콜론 뒤의 글이 무엇이 다른지 알려 줍니다. 이 예에서는 마이그레이션은
적용됐는데 앱이 아직 `DatabaseCollation`을 고르고 있습니다. 그 옵션을 지우세요. 자주 보이는 다른 경우:

```text
No code was issued: table EmailOtpChallenges does not have the structure the mapping expects: the Email and Purpose columns use a collation other than the database collation (for example after the database collation was changed). See https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-sql-server.
```

앱이 `DatabaseCollation`을 쓰는 동안 DB 콜레이션이 바뀌었습니다.
[DB 콜레이션이 바뀌면](providers.md#비교-방식)을 보세요. 그 밖의 경우에는 표를 매핑에 맞추거나, 표에 맞는
비교 방식을 고르세요. [SQL Server의 스키마 확인](providers.md#sql-server의-스키마-확인)를 보세요.

### SQL Server: `could not be read`

```text
No code was issued: the structure of table EmailOtpChallenges could not be read. The database user may lack permission to see it, or the table does not exist. See https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-sql-server.
```

`Problem`은 `PermissionDenied`입니다. 먼저 앱이 연결하는 DB에 표가 있는지 확인하세요. 그다음 앱의
데이터베이스 사용자 권한을 확인하세요. 표를 쓰는 권한이면 충분합니다.
[SQL Server의 스키마 확인](providers.md#sql-server의-스키마-확인)를 보세요.

### PostgreSQL: `does not compare Email and Purpose as plain strings`

```text
No code was issued: table EmailOtpChallenges does not compare Email and Purpose as plain strings: the column Email is not varchar or text (for example citext). See https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-postgresql.
```

`Problem`은 `UnsupportedConfiguration`입니다. 열이 `citext`이거나, 열·도메인·인덱스 키에 비결정적(nondeterministic)
콜레이션이 있거나, 인덱스가 EmailOtp가 매핑한 것과 다릅니다. 콜론 뒤의 글이 어느 쪽인지 알려 줍니다. 대소문자를
무시하려고 `citext`를 쓸 필요는 없습니다. 기본 정규화기가 이미 주소를 소문자로 바꿉니다. 표를 바꾸는 방법은
[PostgreSQL의 스키마 확인](providers.md#postgresql의-스키마-확인)에 있습니다.

### PostgreSQL: `could not be found or read`

```text
No code was issued: the structure of table EmailOtpChallenges could not be found or read. The table may not exist, or the database user may lack permission to see it (USAGE on its schema). See https://github.com/z0rimo/EmailOtp/blob/main/docs/providers.md#schema-check-on-postgresql.
```

`Problem`은 `PermissionDenied`입니다. 표를 만들거나, 앱의 DB 사용자에게 그 스키마의 `USAGE`를 주세요.

### `could not be checked this time`

```text
No code was issued: the structure of table EmailOtpChallenges could not be checked this time. Retry the request.
```

SQL Server와 PostgreSQL 모두에서, `Problem`은 `TransientError`이고 `IsTransient`는 `true`입니다. 시간 초과 같은
일시적인 이유로 확인이 실패했습니다. 요청을 다시 시도하세요. DB의 오류는 `InnerException`에 있고, EF Core가
한 번 감싸 둔 경우도 있습니다.

### `The normalized email must not start or end with white space`

```text
System.ArgumentException: The normalized email must not start or end with white space. (Parameter 'email')
```

직접 만든 `IEmailOtpEmailNormalizer`가 앞이나 뒤에 공백이 있는 주소를 돌려줬습니다. EmailOtp는 그 결과를
다듬지 않습니다. 0.3.0부터는 요청과 검증 모두에서 무엇을 저장하거나 보내기 전에 그 결과를 거부합니다. 정규화기에서 공백을
제거하세요. [업그레이드](upgrading.md#022에서)를 보세요.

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
