# 업그레이드

[문서 목차(영어)](../INDEX.md) | [English](../upgrading.md)

## 0.2.2에서

**SQL Server에서는 마이그레이션이 필요합니다.** 0.3.0은 `Email`과 `Purpose`를 이진 콜레이션 `Latin1_General_100_BIN2`로
매핑하므로, EmailOtp와 마찬가지로 DB도 두 값을 정확히 비교합니다. 다른 DB는 이 변경 때문에 마이그레이션할 필요가 없습니다.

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
