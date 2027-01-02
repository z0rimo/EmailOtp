# 업그레이드

[문서 목차(영어)](../INDEX.md) | [English](../upgrading.md)

## 0.2.2에서

**SQL Server에서는 마이그레이션이 필요합니다.** 0.3.0은 `Email`과 `Purpose`를 이진 콜레이션 `Latin1_General_100_BIN2`로
매핑하므로, EmailOtp와 마찬가지로 DB도 두 값을 정확히 비교합니다. 다른 DB는 이 변경 때문에 마이그레이션할 필요가 없습니다.

**직접 연 트랜잭션 안의 호출은 이제 거부됩니다.** PostgreSQL의 일부 경우는 예외입니다.
[직접 연 트랜잭션 안의 호출](#직접-연-트랜잭션-안의-호출)을 보세요.

- 마이그레이션을 적용하기 전까지 `RequestAsync`는 `MigrationMissing`인 `EmailOtpSchemaException`을 던지고 아무것도 보내지
  않습니다. 이미 발급한 코드는 계속 검증됩니다. [스키마 확인](providers.md#sql-server의-스키마-확인) 참고.
- 패키지를 먼저 올리고 마이그레이션은 나중에 하려면 `EmailOtpSqlServerComparison.DatabaseCollation`을 고르세요.
  마이그레이션이 필요 없지만 보호 범위가 더 좁습니다. [비교 방식](providers.md#비교-방식) 참고.
- EF Core 도구로 마이그레이션을 추가하고(예: `dotnet ef migrations add EmailOtpBinaryCollation`) 0.3.0을 배포할 때
  적용하세요. 도구가 생성한 마이그레이션을 그대로 쓰세요. 생성된 마이그레이션은 열마다 인덱스
  `IX_EmailOtpChallenges_Email_Purpose`를 지우고, 열을 바꾸고, 인덱스를 다시 만듭니다. 손으로 쓴 마이그레이션은 인덱스를
  빠뜨려 실패할 수 있습니다.
- 생성된 마이그레이션은 `Email`이나 `Purpose`에 DB에서 직접 붙인 기본값을 지웁니다. EmailOtp는 기본값을 두지 않습니다.
- 인덱스를 두 번 만들고, 마이그레이션이 도는 동안 요청은 기다립니다. 표가 크면 먼저 `PurgeExpiredAsync`로 만료된 코드를
  지우고, 사용량이 적은 시간에 적용하세요.
- 그사이 대소문자만 다른 active 코드가 두 개 생겼으면 마이그레이션 되돌리기가 실패할 수 있습니다. 데이터는 보존됩니다.
- 시작할 때 `Database.Migrate()`를 부른다면, EF Core 9 이상은 마이그레이션을 추가할 때까지 이를 멈춥니다:

  ```text
  System.InvalidOperationException: An error was generated for warning 'Microsoft.EntityFrameworkCore.Migrations.PendingModelChangesWarning': The model for context 'AppDbContext' has pending changes. Add a new migration before updating the database. See https://aka.ms/efcore-docs-pending-changes. This exception can be suppressed or logged by passing event ID 'RelationalEventId.PendingModelChangesWarning' to the 'ConfigureWarnings' method in 'DbContext.OnConfiguring' or 'AddDbContext'.
  ```

  메시지에는 여러분의 context 이름이 나옵니다. 마이그레이션을 추가하세요. 경고를 끄지 마세요.

`DatabaseCollation`을 고르면 모델이 바뀌지 않으므로 추가할 마이그레이션이 없습니다.

**PostgreSQL은** 0.2.x 문서대로 `AddEmailOtp`에 인덱스 필터 `"Status" = 0`을 넘겼다면 **마이그레이션이 필요 없습니다.**
넘기지 않고 생성된 마이그레이션을 손으로 고쳤다면, 다음 `dotnet ef migrations add`가 인덱스
`IX_EmailOtpChallenges_Email_Purpose`를 지우고 0.3.0이 고르는 필터로 다시 만듭니다. 그것을 적용하세요. 추가하기 전까지는 `Database.Migrate()`가 SQL Server와 같은
경고로 멈춥니다. 어느 경우든 `Email`이나 `Purpose`가 `citext`나 비결정 콜레이션을 쓰거나, 고유
인덱스가 평범하고 유효한 B-tree 인덱스가 아니면, 이제 요청이 `EmailOtpSchemaException`(`UnsupportedConfiguration`)으로
멈춥니다. EmailOtp가 만든 표는 통과합니다. 무엇을 확인하는지와 그런 표를 고치는 방법은
[PostgreSQL의 스키마 확인](providers.md#postgresql의-스키마-확인)을 보세요.

**SQLite는 바뀌는 것이 없습니다.**

**직접 만든 `IEmailOtpEmailNormalizer`를 쓴다면:** 앞이나 뒤에 공백이 있는 이메일을 돌려주면 이제 요청과 검증 모두
아무것도 저장하거나 보내기 전에 `ArgumentException`으로 거부합니다. 정규화기에서 Trim하거나 예외를 처리하세요. 업그레이드
전에 그런 주소로 요청한 코드는 더는 검증할 수 없고, 평소처럼 만료되어 `PurgeExpiredAsync`가 지웁니다. 저장된 행은 바꾸지
않습니다. 기본 정규화기를 쓰면 바뀌는 것이 없습니다.

**직접 켜는 새 기능**은 업그레이드할 때 할 일이 없습니다. [`IEmailOtpIssuer`](usage.md#발급과-발송-나누기)로 메일을 직접
보내는 기능과 [해시 형식과 비밀 교체](usage.md#해시-형식과-비밀-교체)입니다. 직접 만든 `IEmailOtpHasher`나
`IEmailOtpHashMatchingStore`를 구현하지 않은 직접 만든 store와 함께 `HashFormat = V2`나 `PreviousSecrets`를 켜면, 첫
호출부터 `RequestAsync`, `VerifyAsync`, `IssueAsync`가 `InvalidOperationException`을 던지고 아무것도 저장하지 않습니다.

### 직접 연 트랜잭션 안의 호출

EmailOtp는 애플리케이션이 연 DB 트랜잭션 안에서 부르면 안 됩니다. 그 트랜잭션이 롤백되면 집계한 오답과 코드 사용 기록도
함께 되돌아갑니다. 0.3.0은 무엇을 저장하거나 보내기 전에 이런 트랜잭션이 있는지 확인합니다. 무엇을 볼 수 있는지는 DB마다
다릅니다:

| DB | 0.3.0의 동작 |
|---|---|
| SQL Server | 시험한 모든 종류의 트랜잭션 안에서 호출을 거부합니다. EF Core나 `TransactionScope`로 연 것, 그리고 EF Core 없이, 예를 들어 연결에서 직접 또는 SQL로 연 것입니다. 일부는 DB 클라이언트의 오류로 끝나며, 어느 쪽이든 아무것도 저장되지 않습니다. |
| SQLite | SQL Server와 같은 종류의 트랜잭션 안에서 호출을 거부합니다. |
| PostgreSQL | EF Core나 `TransactionScope`로 연 트랜잭션 안에서 호출을 거부합니다. **EF Core 없이 연 트랜잭션은 보지 못합니다.** 예를 들어 Npgsql 연결에서 직접 또는 SQL로 연 것입니다. [PostgreSQL에서](#postgresql에서)를 보세요. |

SQL Server 2019, 2022(UTF-8 데이터 정렬 포함), 2025, PostgreSQL 15~18, SQLite에서 EF Core 8, 9, 10으로 시험했습니다.
분산 트랜잭션은 시험하지 않았습니다.

- 거부된 호출은 메시지가 "EmailOtp must not be called inside a transaction you opened"로 시작하는
  `InvalidOperationException`을 던집니다. 아무것도 저장하지 않고 메일도 보내지 않습니다. 이 확인을 끄는 옵션은 없습니다.
- 트랜잭션이 열려 있는지 알 수 없으면, 메시지가 "EmailOtp could not check whether it is called inside a transaction"로
  시작하는 `InvalidOperationException`으로 호출을 거부합니다.
- SQL Server에서는 호출마다 DB 왕복이 한 번 더 생깁니다(`RequestAsync`는 두 번, `PurgeExpiredAsync`는 없음).
- 커밋하거나 롤백한 트랜잭션은 아직 Dispose하지 않았어도 셈에 넣지 않습니다.

**이런 호출 찾기:** 코드에서 트랜잭션 안에 있는 EmailOtp 호출(`RequestAsync`, `VerifyAsync`, `IssueAsync`,
`ConfirmDeliveredAsync`, `ReportDeliveryFailedAsync`)을 찾으세요. `CreateExecutionStrategy().ExecuteAsync(...)` 안도
포함합니다.

**바꾸기:** EmailOtp를 트랜잭션 전이나 뒤에 부르세요. 트랜잭션의 일부로 코드를 보내려면, 트랜잭션 안에서는 의도("이 주소로
코드를 보낸다"는 outbox 행)만 쓰고, 커밋 뒤에 작업자가 `RequestAsync`를 부르게 하세요. 코드는 그때 만들어지고 메일로
나가므로 평문으로 저장되지 않습니다. 같은 의도를 두 번 처리하면 메일이 두 번 나가고, 두 번째 코드가 첫 번째를 대신합니다.

#### PostgreSQL에서

**PostgreSQL에서는 완전히 고쳐지지 않았습니다.** 애플리케이션이 EF Core 없이 연 트랜잭션은 EmailOtp가 보지 못합니다.
예를 들어 Npgsql 연결에서 직접 또는 SQL로 연 것입니다. 그런 트랜잭션 안에서 코드를 검증한 뒤 롤백되면 집계한 오답과 코드
사용 기록이 되돌아가므로, 시도 제한과 1회 사용이 지켜지지 않습니다. 자세한 내용은 권고 [GHSA-55w7-8pjp-6mh8](https://github.com/z0rimo/EmailOtp/security/advisories/GHSA-55w7-8pjp-6mh8)에 있습니다.

할 일:

- EmailOtp는 트랜잭션 밖에서 부르세요. 즉 EmailOtp의 `DbContext` 연결에 트랜잭션이 열려 있지 않을 때만 부르세요. EF Core
  없이 연 트랜잭션 안에서 코드를 요청하지도 마세요. 메일을 보낸 뒤에 요청이 실패할 수 있습니다.
- 그 `DbContext`의 연결을 EF Core 없이 트랜잭션을 여는 코드와 함께 쓰지 말고, 그런 코드가 있으면 검토하세요.

이렇게 하면 문제를 피할 수 있지만, EmailOtp가 그런 트랜잭션을 감지하게 되지는 않습니다. 아직 고쳐진 버전은 없습니다.

안전망으로, 0.3.0은 EF Core가 아는 트랜잭션(`Database.BeginTransaction`으로 연 것, 연결에서 열어
`Database.UseTransaction`으로 넘긴 것, `Database.EnlistTransaction`으로 붙인 것)이나 `TransactionScopeAsyncFlowOption.Enabled`로
만든 `TransactionScope` 안에서 실수로 부른 EmailOtp 호출을 거부합니다. PostgreSQL 15~18에서 시험했습니다.

#### 보안 권고

이 내용은 보안 권고 두 개에 나옵니다. 두 권고는 함께 공개되며 서로를 가리킵니다. 하나는 0.3.0이 고친 것으로 0.1.0~0.2.2에
해당하고, 다른 하나는 PostgreSQL의 남은 한계로 0.3.0을 포함한 0.1.0 이후 버전에 해당하며 아직 고쳐진 버전이 없습니다. [GHSA-93m3-74qr-pqvm](https://github.com/z0rimo/EmailOtp/security/advisories/GHSA-93m3-74qr-pqvm)(0.3.0에서 수정)과 [GHSA-55w7-8pjp-6mh8](https://github.com/z0rimo/EmailOtp/security/advisories/GHSA-55w7-8pjp-6mh8)(PostgreSQL)입니다.

둘 다 `Zolab.EmailOtp.EntityFramework` 패키지에 대한 권고입니다. 권고는 DB가 아니라 패키지와 버전을 가리키므로,
Dependabot이나 `dotnet list package --vulnerable` 같은 도구가 둘 다 보여 줄 수 있습니다. **SQL Server와 SQLite에서도 0.3.0으로 올린 뒤 PostgreSQL 권고의
경고가 보일 수 있습니다.** PostgreSQL을 쓰지 않는다면 해당하지 않습니다.

#### PostgreSQL 지원과 이 한계

둘은 서로 다른 것입니다:

- **지원 버전:** PostgreSQL 15~18. EmailOtp를 어떤 PostgreSQL 버전에서 시험하고 유지하는지를 말합니다.
  [DB 호환성(영어)](../INDEX.md#database-compatibility)을 보세요.
- **직접 연 트랜잭션 안의 호출**은 어떤 DB와 버전에서도 지원하지 않습니다. PostgreSQL에서는 EmailOtp가 그런 호출을 늘
  거부하지는 못합니다. 지원 버전이라고 해서 그런 호출이 안전해지지는 않습니다.

## 0.2.1에서

0.2.2는 버그를 고칩니다. 목록은 [변경 기록(영어)](https://github.com/z0rimo/EmailOtp/blob/main/CHANGELOG.md)에 있습니다.
마이그레이션은 필요 없고 API는 그대로입니다. 한 가지 경우는 이제 예외가 납니다. 새 코드를 저장하다가 DB 잠금을 기다리는
사이에 발송 기한이 지나면 `RequestAsync`가 `EmailOtpConcurrencyException`을 던지고, 현재 코드는 그대로 유지됩니다.
[처리해야 할 예외](usage.md#처리해야-할-예외)대로 이 예외를 이미 처리하고 있다면 바뀌는 것은 없습니다.

## 0.2.0 이하에서

최신 버전으로 바로 올리세요. 0.2.1은 보안 문제를 고쳤습니다. 내용은 [변경 기록(영어)](https://github.com/z0rimo/EmailOtp/blob/main/CHANGELOG.md)에
있습니다. 마이그레이션은 필요 없습니다.

**모든 인스턴스를 업데이트하세요.** 모두 0.2.1 이상으로 바뀌고, 그 전에 발급한 코드가 만료된 뒤부터(기본 10분) 완전히 보호됩니다.
그때까지는 이전 버전 인스턴스가 검증하는 코드는 보호되지 않고, 그 인스턴스에서 이미 쓴 코드가 새 버전에서 한 번 더
통할 수 있습니다. 이전 버전으로 롤백하지 마세요.

기다리지 않으려면 마지막 이전 버전 인스턴스를 내린 뒤 active 코드(`EmailOtpChallenges`에서 `Status = 0`인 행)를
지우세요. 이때 아직 코드를 쓰지 않은 사용자는 모두 새 코드를 요청해야 합니다. 자세한 내용은 변경 기록에 연결된 보안
권고에 있습니다.

대소문자를 구분하지 않는 DB에서 전에는 검증되던 다음 경우가 이제 `NotFound`를 반환합니다.

- 이메일의 대소문자가 코드를 요청할 때와 다르고, `NormalizeEmailToLowerInvariant`가 `false`이거나 직접 만든 정규화가
  대소문자를 유지하는 경우
- 발급과 검증에 쓴 purpose의 대소문자가 다른 경우(예: `"Login"`과 `"login"`)

기본 정규화를 그대로 쓰고, purpose는 상수로 한 번만 정의하세요.
