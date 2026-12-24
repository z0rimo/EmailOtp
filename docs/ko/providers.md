# Provider 및 저장소 참고

[문서 목차(영어)](../INDEX.md) | [English](../providers.md)

- **시험한 DB:** `main` 브랜치의 CI가 net8.0, net9.0, net10.0에서 **SQL Server 2022**(`READ_COMMITTED_SNAPSHOT`
  끔·켬), **PostgreSQL 17**(아래의 인덱스 필터를 직접 넘김), **SQLite**로 통합 테스트를 실행합니다. 1회 사용, 새 코드로 교체,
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
  백그라운드 작업에서 주기적으로 호출하고, 이력이 필요하면 별도로 감사 로그를 남기세요. EF Core를 통해 `DELETE` 한
  문장(`ExecuteDeleteAsync`)으로 실행하므로 전역 쿼리 필터가 적용되고, `DbContext`가 추적 중인 행은 건드리지 않습니다.
  0.3.0부터는 .NET 8 앱이 EF Core 9를 쓸 때도 동작합니다(메서드를 리플렉션으로 한 번 찾음). Trimming과 Native AOT는
  시험하지 않았습니다.
