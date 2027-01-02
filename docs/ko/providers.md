# Provider 및 저장소 참고

[문서 목차(영어)](../INDEX.md) | [English](../providers.md)

- **시험한 DB:** `main` 브랜치의 CI가 net8.0, net9.0, net10.0에서 **SQL Server 2022**(`READ_COMMITTED_SNAPSHOT`
  끔·켬), **PostgreSQL 17**(아래의 인덱스 필터를 직접 넘김), **SQLite**로 통합 테스트를 실행합니다. 1회 사용, 새 코드로 교체,
  시도 제한, 병렬 요청과 병렬 검증을 확인합니다. 이 시험을 통과한 커밋에서만 릴리스를 게시할 수 있습니다.
  호환성 workflow는 PostgreSQL 13~18도 시험하며, 그 가운데 15~18을 [지원](../INDEX.md#database-compatibility)합니다.
  **다른 DB와 버전은 시험하지 않았습니다.** 동작할 수는 있으나 확인된 것은 아닙니다.
- **재시도 실행 전략**(`EnableRetryOnFailure` 등)을 쓸 수 있습니다(SQL Server와 PostgreSQL에서 시험). 일시적인 오류가
  나면 메일을 보낸 뒤의 DB 단계만 반복하므로 메일이 다시 나가지 않습니다. `RequestAsync`를 직접
  `CreateExecutionStrategy().ExecuteAsync(...)`로 감싸지는 마세요. 메일 발송을 포함한 호출 전체가 반복됩니다. 0.2.0
  때문에 EmailOtp에 재시도 없는 전용 컨텍스트를 주었다면 그대로 동작하지만, 더는 필요하지 않습니다.
  알려진 제한: `VerifyAsync`가 저장하는 중에 연결이 끊기면, 재시도 전략 때문에 맞는 코드가 소모되고도 `NotFound`가
  반환되거나 오답 1회가 2회로 집계될 수 있습니다. 이때 사용자는 새 코드를 요청하면 됩니다.
  알려진 제한: `VerifyAsync`는 저장하기 전에 만료를 확인합니다. 그 저장이 락을 기다려야 하면, 맞는 코드가 만료된
  뒤에도 저장이 기다린 시간만큼 받아들여질 수 있습니다.
- **직접 연 트랜잭션 안의 호출**은 0.3.0부터 거부합니다([업그레이드](upgrading.md#직접-연-트랜잭션-안의-호출) 참고).
  SQL Server와 SQLite는 EF Core 없이 연 트랜잭션, 예를 들어 연결에서 직접 또는 SQL로 연 트랜잭션 안의 호출도
  거부합니다. PostgreSQL은 그런 트랜잭션을 감지하지 못합니다. 자세한 내용은 [PostgreSQL에서](upgrading.md#postgresql에서)와
  권고 [GHSA-55w7-8pjp-6mh8](https://github.com/z0rimo/EmailOtp/security/advisories/GHSA-55w7-8pjp-6mh8)에 있습니다.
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
  생성됩니다. PostgreSQL은 partial index는 되지만 식별자 quoting이 다릅니다. 0.3.0부터는 PostgreSQL용 필터
  (`"Status" = 0`)를 알아서 고르고, 0.2.2 이하는 직접 넘겨야 합니다. 넘긴 필터는 항상 그대로 쓰므로, 다른 문법이
  필요한 provider라면 필터를 넘기세요:
  ```csharp
  modelBuilder.AddEmailOtp(activeIndexFilter: "\"Status\" = 0"); // 0.2.2 이하, PostgreSQL
  modelBuilder.AddEmailOtp(o => o.ActiveIndexFilter = "..."); // 0.3.0부터, 옵션으로 지정
  ```
  SQL Server에서는 0.3.0부터 `Email`과 `Purpose`가 이진 콜레이션 `Latin1_General_100_BIN2`를 쓰므로, 인덱스가 두 값을
  정확히 비교합니다. 이전 버전으로 만든 DB는 마이그레이션이 필요합니다([업그레이드](upgrading.md#022에서) 참고). Azure SQL
  Database도 같은 방식으로 인식하지만 시험하지 않았습니다.
  다른 DB에서는 이 인덱스가 DB 콜레이션을 따릅니다. 콜레이션이 서로 다른 두 주소를 같다고 보면 두 주소가 한 슬롯을 함께
  씁니다. 한 주소로 코드를 요청하면 다른 주소의 active 코드가 교체되지만, 어느 코드도 상대 주소로는 검증되지 않습니다.
  요청 제한의 기준을 이메일 문자열 하나로 두지 말고 클라이언트 IP 같은 다른 기준도 함께 쓰세요.
- **SQL Server의 스키마 확인:** 코드를 발급하기 전마다 EmailOtp가 표를 확인합니다. [아래](#sql-server의-스키마-확인)를
  참고하세요.
- **열 형식:** DB는 이메일과 purpose를 저장한 그대로 돌려줘야 합니다. 기본 매핑은 이 조건을 만족합니다. 매핑을 바꿔 값이
  다르게 돌아오면 `RequestAsync`가 메일을 보내기 전에 `ArgumentException`을 던집니다. 주소의 모든 문자를 담지 못하는
  유니코드 아닌 열(SQL Server의 `varchar`), 값을 공백으로 채우는 고정 길이 열, 대소문자를 바꾸는 값 변환기가 그
  예입니다. SQL Server에서는 그보다 먼저 [스키마 확인](#sql-server의-스키마-확인)이 `nvarchar`가 아닌 열에서 요청을
  멈춥니다.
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
  백그라운드 작업에서 주기적으로 호출하고, 이력이 필요하면 별도로 감사 로그를 남기세요. EF Core를 통해 `DELETE` 한
  문장(`ExecuteDeleteAsync`)으로 실행하므로 전역 쿼리 필터가 적용되고, `DbContext`가 추적 중인 행은 건드리지 않습니다.
  0.3.0부터는 .NET 8 앱이 EF Core 9를 쓸 때도 동작합니다(메서드를 리플렉션으로 한 번 찾음). Trimming과 Native AOT는
  시험하지 않았습니다.

## SQL Server의 스키마 확인

0.3.0부터 SQL Server에서는 코드를 발급하기 전마다 EmailOtp가 애플리케이션의 DB 사용자로 자기 표의 구조를 읽어 매핑과
비교합니다. 다르면 `RequestAsync`가 아무것도 저장하거나 보내기 전에 `EmailOtpSchemaException`을 던집니다. 이미 발급한
코드는 계속 검증됩니다. 확인은 요청마다 하고 결과를 캐시하지 않으므로, 마이그레이션을 적용하면 다음 요청부터 반영됩니다.
확인을 끌 수는 없습니다.

`Email`과 `Purpose`가 매핑한 길이의 `nvarchar`이고 고른 [비교 방식](#비교-방식)의 콜레이션을 쓰는지, 그리고 표에
`(Email, Purpose)`에 대한 필터 고유 인덱스가 매핑한 필터로 있고 꺼져 있지 않은지 확인합니다. `[Status] IN (0)`처럼 다른 형태로 매핑한 필터도 SQL Server가
`[Status] = 0`으로 저장하면 통과합니다. 매핑에 스키마가 없으면 SQL
Server가 EF Core의 명령에서 표를 찾는 방식 그대로, DB 사용자의 기본 스키마에서 찾고 없으면 `dbo`에서 찾습니다. 확인은
context의 실행 전략 안에서 돌므로 `EnableRetryOnFailure`가 확인도 재시도합니다.

| `Problem` | 원인 | 조치 |
|---|---|---|
| `MigrationMissing` | 열이 0.2.x가 만든 그대로 DB 콜레이션을 씀 | 애플리케이션의 마이그레이션을 적용하세요. [업그레이드](upgrading.md#022에서) 참고 |
| `UnsupportedConfiguration` | 그 밖의 차이: 다른 콜레이션, 두 열의 콜레이션이 다름, 다른 열 형식, 인덱스가 없거나 다르거나 꺼져 있음, 표가 view나 synonym임, `AddEmailOtp` 뒤에 매핑을 바꿈. 무엇이 다른지는 메시지에 있음 | 표를 매핑에 맞추거나, 표에 맞는 비교 방식을 고르세요 |
| `PermissionDenied` | 구조를 읽지 못함: DB 사용자가 표나 두 열 중 하나를 볼 수 없거나 표가 없음 | 표를 만들거나 사용자가 볼 수 있게 하세요. 아래 참고 |
| `TransientError` | 이번 확인이 실패함(예: 시간 초과, 재시도 실행 전략의 재시도 뒤에도 실패). `IsTransient`는 이때만 `true` | 요청을 다시 시도하세요 |

**권한.** 표를 쓰는 데 필요한 권한 외에는 필요 없습니다. 표나 그 스키마에 `SELECT`, `INSERT`, `UPDATE`, `DELETE` 권한이
있거나 `db_datareader`와 `db_datawriter`에 속한 사용자는 열과 그 콜레이션, 인덱스를 읽을 수 있습니다. 이런 사용자는
인덱스 필터의 내용은 읽지 못하므로, 확인은 그 내용을 비교하지 않고 인덱스가 `(Email, Purpose)`에 대한 필터 고유
인덱스인지만 봅니다. 필터 내용까지 비교하려면 표에 `VIEW DEFINITION`을 주세요. 열이나 그 콜레이션을 읽지 못하면(예: 표에
대한 `VIEW DEFINITION`을 거부함) 요청이 `PermissionDenied`로 멈춥니다.

같은 요청 안에서 확인과 INSERT 사이에 바뀐 스키마는 그 요청에 반영되지 않습니다.

Azure SQL Database도 SQL Server처럼 인식하지만 시험하지 않았습니다.

### 비교 방식

`EmailOtpModelOptions.SqlServerComparison`으로 고릅니다. 다른 provider는 이 값을 쓰지 않습니다.

- **`Binary`**(기본): `Email`과 `Purpose`가 `Latin1_General_100_BIN2`를 쓰므로 DB가 두 값을 정확히 비교합니다.
- **`DatabaseCollation`**은 보호 범위가 더 좁습니다. 0.2.x처럼 열이 DB 콜레이션을 그대로 쓰므로, 마이그레이션을 적용하기
  전에 패키지를 먼저 올릴 수 있습니다. 누군가 DB 콜레이션이 다른 사용자의 주소와 같다고 보는 주소로 코드를 요청하면, 그
  사용자의 진행 중인 코드가 무효가 될 수 있고 그 사용자는 코드를 다시 요청해야 합니다. 그 사용자로 인증되지는 않습니다.
  코드는 여전히 보낸 주소와 purpose로만, 한 번만 검증됩니다. `Binary`에는 이 한계가 없습니다. 가능해지면 `Binary`로
  옮기세요.
  ```csharp
  modelBuilder.AddEmailOtp(o => o.SqlServerComparison = EmailOtpSqlServerComparison.DatabaseCollation);
  ```
  이 선택은 모델에 엔티티 주석 `EmailOtp:SqlServerComparison`으로 남고 확인이 그것을 읽으므로, 다음 마이그레이션의
  snapshot에 들어갑니다. 방식은 옵션으로 고르세요. 이 열에 주석이나 콜레이션을 직접 붙이지 마세요. 그렇게 바꾼 매핑은
  `UnsupportedConfiguration`으로 판정됩니다.

**방식을 바꾸면** 열이 바뀌므로 마이그레이션을 추가해 적용하세요. 적용하기 전까지 요청이 멈춥니다. `Binary`로 바꾼 뒤에는
`MigrationMissing`, `DatabaseCollation`으로 바꾼 뒤에는 `UnsupportedConfiguration`입니다.

**DB 콜레이션이 바뀌면**(SQL Server는 인덱스 `IX_EmailOtpChallenges_Email_Purpose`를 지운 뒤에만 허용함)
`DatabaseCollation`을 쓰는 동안 열은 예전 콜레이션으로 남고 요청이 `UnsupportedConfiguration`으로
멈춥니다. 두 열을 새 DB 콜레이션으로 바꾸거나(인덱스 `IX_EmailOtpChallenges_Email_Purpose`를 지우고, 열마다
`COLLATE DATABASE_DEFAULT`로 바꾸고, 같은 필터로 인덱스를 다시 만듦), 마이그레이션으로 `Binary`로 옮기세요. DB 콜레이션을
바꾼 뒤에는 애플리케이션을 다시 시작하거나 연결 풀을 비우세요. SQL Server는 바꾸기 전에 연 연결을 다시 쓸 수 있게 초기화하지
못합니다.

## PostgreSQL의 스키마 확인

0.3.0부터 PostgreSQL에서는 코드를 발급하기 전마다 EmailOtp가 애플리케이션의 DB 사용자로 자기 표가 `Email`과 `Purpose`를
어떻게 비교하는지 읽습니다. DB가 서로 다른 두 주소를 같다고 볼 수 있으면 `RequestAsync`가 아무것도 저장하거나 보내기 전에
`EmailOtpSchemaException`을 던집니다. 이미 발급한 코드는 계속 검증되고, 보낸 주소와 목적에만 맞습니다. 확인은 요청마다
하고 결과를 캐시하지 않으며, 끌 수 없습니다. PostgreSQL은 0.3.0에서 마이그레이션이 필요 없고, EmailOtp가 만든 표는
통과합니다.

다음을 모두 만족하면 통과합니다.

- `Email`과 `Purpose`가 `varchar`나 `text`이고(도메인을 거쳐도 됨), `varchar`라면 매핑한 길이(기본 320, 64) 이상입니다.
- 두 열의 콜레이션과, 열이 쓰는 도메인의 콜레이션이 결정적(deterministic)입니다. DB 기본 콜레이션은 결정적입니다.
- 매핑한 필터를 가진 `(Email, Purpose)` 고유 인덱스가 이 두 키 열에 대한 유효한 B-tree 인덱스입니다(`INCLUDE` 열은
  괜찮음). 키 콜레이션이 결정적이고, 연산자 클래스는 기본 클래스나 `text_pattern_ops`, `varchar_pattern_ops`,
  `bpchar_pattern_ops`입니다. 분할 표에서는 부모 표의 인덱스를 보며, 이 인덱스는 모든 분할에 인덱스가 생겨야 유효해집니다.
  `"Status" IN (0)`처럼 다른 형태로 매핑한 필터도 PostgreSQL이 `"Status" = 0`으로 저장하면 통과합니다.

매핑에 스키마가 없으면 EF Core가 쓰는 표, 곧 사용자의 `search_path`에서 처음 찾은 그 이름의 표를 확인합니다. 확인은
context의 실행 전략 안에서 돌므로 `EnableRetryOnFailure`가 확인도 재시도합니다.

| `Problem` | 원인 | 조치 |
|---|---|---|
| `UnsupportedConfiguration` | 열이 `citext`나 다른 형식이거나 매핑보다 짧음, 열·도메인·인덱스 키에 비결정 콜레이션이 있음, 인덱스가 없거나 고유가 아니거나 유효하지 않음(예: 실패한 `CREATE INDEX CONCURRENTLY`), B-tree가 아니거나 식 인덱스이거나 다른 열·필터·연산자 클래스를 씀, 표가 view·materialized view·foreign table임, `AddEmailOtp` 뒤에 매핑을 바꿈. 무엇이 다른지는 메시지에 있음 | 아래처럼 표를 고치세요 |
| `PermissionDenied` | 표를 찾거나 읽지 못함: 표가 없거나, 사용자에게 그 스키마의 `USAGE`가 없거나 시스템 카탈로그를 읽을 수 없음 | 표를 만들거나 스키마에 `USAGE`를 주세요 |
| `TransientError` | 이번 확인이 실패함(예: 시간 초과, 재시도 실행 전략의 재시도 뒤에도 실패). `IsTransient`는 이때만 `true` | 요청을 다시 시도하세요 |

PostgreSQL에서는 `MigrationMissing`이 나오지 않습니다.

**권한.** 표가 있는 스키마의 `USAGE`만 있으면 확인에 필요한 값을 모두 읽을 수 있습니다. 표에 대한 권한은 EF Core가 어차피
필요로 하는 것입니다.

**표 고치기.** 대소문자를 무시하려고 `citext`나 비결정 콜레이션을 썼다면 필요 없습니다. 기본 정규화가 이미 주소를
소문자로 바꿉니다. 예:

```sql
DROP INDEX "IX_EmailOtpChallenges_Email_Purpose";
ALTER TABLE "EmailOtpChallenges"
    ALTER COLUMN "Email" TYPE character varying(320) COLLATE "default",
    ALTER COLUMN "Purpose" TYPE character varying(64) COLLATE "default";
CREATE UNIQUE INDEX "IX_EmailOtpChallenges_Email_Purpose"
    ON "EmailOtpChallenges" ("Email", "Purpose") WHERE "Status" = 0;
```

활성 행 둘의 주소가 이제 대소문자나 이전 콜레이션이 무시하던 차이로만 다르면 인덱스 생성이 실패합니다. 먼저 오래된 쪽을
지우거나 만료시키세요. 실패한 `CREATE INDEX CONCURRENTLY`로 유효하지 않게 남은 인덱스는 지우고 다시 만들어야 합니다.

같은 요청 안에서 확인과 INSERT 사이에 바뀐 스키마는 그 요청에 반영되지 않습니다.

PostgreSQL 15~18을 지원합니다. PostgreSQL 13~18과 Npgsql.EntityFrameworkCore.PostgreSQL 8, 9, 10에서 시험했습니다.
13과 14는 시험을 통과하지만 지원하지 않습니다. [PostgreSQL 지원(영어)](../INDEX.md#database-compatibility)을 보세요.
