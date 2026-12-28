# 설계와 보안

[문서 목차(영어)](../INDEX.md) | [English](../design.md)

## ASP.NET Core Identity나 직접 구현과 무엇이 다른가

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
또는 `PendingDelivery → (DeliveryFailed | Expired | Superseded)`. filtered unique index와 낙관적 동시성 토큰이 동시 요청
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
  더 새롭고 유효한 active 코드를 supersede하지 않습니다. 마찬가지로 나중에 요청한 코드가 이미 active라면 그 코드를
  유지하고 늦게 온 코드는 활성화하지 않습니다. 요청 순서는 발급한 인스턴스의 시계로 정하므로 인스턴스 시계를 맞춰 두세요.
- `FailureReason`**뿐 아니라 `RemainingAttempts`도** 사용자에게 그대로 노출하지 마세요 — 응답은 generic하게
  유지합니다([빠른 시작](../../README.ko.md#빠른-시작-aspnet-core--ef-core) 참고). 둘 다 logging / metrics / 내부 처리 용도로만 사용하세요.
- **애플리케이션 코드에서도 정확히 비교하세요.** 검증된 이메일로 계정을 조회하면 DB 콜레이션 때문에 주소가 다른
  계정이 나올 수 있습니다. 로그인시키기 전에 저장된 주소가 검증된 주소와 정확히 같은지 확인하세요.
- **EF Core 로그를 개인정보로 다루세요.** SQL Server에서 같은 주소의 첫 요청 두 개가 동시에 들어오면, EmailOtp가
  재시도하기 전에 EF Core가 충돌을 로그에 남기며 그 문구에 이메일 주소가 들어갈 수 있습니다.

> **레이트 리미팅은 소비자 책임입니다.** challenge별 시도 제한은 *하나의* 코드 추측만 막을 뿐, 요청 스팸,
> 반복적인 challenge 교체, 분산 남용, 엔드포인트 플러딩은 막지 못합니다. 공개 전에 request·verify 양쪽
> 엔드포인트에 email·IP 및 광범위한 남용 신호 기준의 애플리케이션 레벨 throttling을 추가하세요.
> [요청 제한](rate-limits.md)을 보세요.
