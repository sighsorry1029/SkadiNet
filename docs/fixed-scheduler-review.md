# 고정 송신창 구성과 남은 비용 절감 후보

2026-11-07. SkadiNet 1.1.6 개발 소스와 원본 Valheim 1.0.21 Windows x64 클라이언트 b26249040·데디케이트 서버 b26266951 기준이다. 자동 송신창을 메인에서 분리한 뒤 세 후보를 검토했고, 후속 사용자 승인으로 RPC 호출 비용 절감 중 `DynamicInvoke` 대체만 선별 구현했다. 최신 승인으로 중첩 쓰기·RPC 호출·생물 동기화의 개별 옵션을 제거하고 master 아래 기본 기능으로 고정했다. 피어 진단은 메인에 기본 OFF로 유지한다. 후보 목록 캐시와 송신 프레임 재사용은 보류하며 실제 게임 성능은 측정하지 않았다.

## 최신 후속 구현 — 서버 전용 기본 OFF 실험 재통합

같은 날 후속 승인으로 자동 창 제어기와 공용 Steam 계측을 메인에 선택적으로 다시 통합했다. `[Experimental] AdaptiveSendWindow=false`는 서버 로컬이며 클라이언트 송신에는 적용하지 않는다. `SchedulerDiagnostics=false`는 독립 설정으로, 고정 창 관찰과 자동 창 관찰 모두 지원한다. 두 소비자는 1초 표본을 공유하고 실제 큐 진입 검사의 최신 값은 캐시로 대체하지 않는다. 자동 창 OFF 시 제어 상태만 지우며 진단이 유지 중이면 공용 관측과 통계를 보존한다. 사이드 브랜치는 변경하지 않았다.

후보 수집·정렬·나머지 필터/우선순위 처리, 패키지 구성·직렬화, RPC 전달 시간과 실제 후보/ZDO/패키지 바이트, 중단 이유, 자동 창 결정 이유를 추가했다. 후보 캐시·RPC 프레임 재사용·라우팅 변경은 여전히 보류다. [현재 실험/진단 정책 및 검증](scheduler-experiment.md)이 최신 기준이며, 아래 분리 단계의 제거 목록·검증 해시는 당시 기록이다.

## 이전 분리 단계의 변경 기록

자동 송신창은 로컬 Git 브랜치 `codex/experimental-adaptive-send-window`의 커밋 `339f604966d0281073ce37955ceb179c0e023e67`에 보존했다. 당시 작업 중이던 개발 소스와 관련 테스트를 함께 담은 재현용 스냅샷이다. 기존 Release 1.1.6 커밋 `77b32bb47bba37b9d0efacb11e897c67a6fb1ffa`를 부모로 하므로 자동 송신창만의 작은 변경 커밋은 아니다. 원래 index와 `main` HEAD를 유지했고 메인 변경을 자동 커밋하거나 원격에 push하지 않았다.

메인 소스와 최종 DLL에서 다음을 제거했다.

- `[Experimental] AdaptiveSendWindow` 설정과 ServerSync 등록.
- `AdaptiveSendWindow`, `AdaptiveWindowPolicy`, `TransportTelemetry` 구현.
- 시작·종료·피어 해제·세션 종료의 자동 송신창 이벤트/상태 처리.
- 자동 송신창 전용 테스트 소스. 이들은 사이드 브랜치에 남으며, 공통 스케줄러 검사는 `tests/Scheduler`로 정리했다.

분리 당시 메인은 `SchedulerThroughput`이 정한 고정 창을 직접 읽었다. 한 번의 `SendZDOs` 호출에서 같은 값을 큐 진입 검사와 패키지 허용량 계산에 사용하고, 원본의 현재 큐 차감·flush·최소 패키지 검사 흐름을 유지했다. 당시에는 이전 설정 파일에 실험 항목이 남아 있어도 바인딩하지 않아 작동하지 않았다. 최신 실험 재통합은 위 절을 따른다.

송신 빈도·배치 크기·고정 창·soft 시간 예산은 기존 슬라이더에 묶인 상태다. 기본 35는 약 48 KiB와 배치당 4 ms, 100은 192 KiB와 8 ms이며 0은 원본 스케줄러/창으로 돌아간다. 시간 예산은 피어 사이에서 검사하므로 하나의 송신 작업 자체가 예산을 넘을 수 있다. RPC 전체나 소켓 처리를 모두 제한하는 프레임 예산은 아니다.

`SchedulerDiagnostics`는 기본 false인 독립 진단으로 유지했다. 꺼져 있으면 추가 큐 표본과 송신별 시작/종료 시간 측정을 생략한다. 배치 시간 예산용 시계와 기존 `OwnershipIntensity`의 소유권 품질 계측은 별개 기능으로 유지한다. 새 자동 송신창용 통신 상태 계측·이력·조절기는 메인에 없다.

## 검토 결론

세 후보 모두 자동 송신창에 의존하지 않는다. 네트워크 상태를 예측해 정책을 바꾸는 기능 대신, 현재 처리에서 반복되는 호출·수집·직렬화 비용을 줄이는 후보들이다. 개발 중 비교 계측으로 채택 여부를 정할 수 있고, 사용자의 상시 진단이나 새 자동 제어가 선행 조건은 아니다.

| 후보 | 현재 판단 | 취할 부분과 한계 |
| --- | --- | --- |
| RPC 호출 비용 절감 | **호출 부분만 선별 구현** | 정확히 확인된 `RpcMethod<ZPackage>` handler에서 `DynamicInvoke`만 typed adapter로 대체한다. 원본 parameter discovery·역직렬화·인자 배열은 유지해 해당 경로의 패치와 오류 분류를 보존한다. |
| 동기화 후보 목록 캐시 | **메인 도입 보류, 좁은 실험 가능** | NPS식 피어별 TTL 대신 같은 배치의 동일 구역/SimulationDistance에서 raw 후보 수집만 재사용하는 방식부터 검토한다. 캐시 무효화와 목록 복사 비용이 커서 이익이 불확실하다. |
| RPC 송신 프레임 재사용 | **후순위, 여러 수신자에 보내는 경로에 한정** | 이미 한 번만 만드는 inner payload와 최종 소켓 소유 사본을 구분하고, 반복 outer envelope 작성만 줄인다. PlayFab 입력 변경·재진입·압축·송신 카운터 계약을 먼저 해결해야 한다. |

자동 송신창 분리 단계에서는 세 후보를 검토만 했고, 후속 구현은 아래 RPC 호출 부분에 한정한다. 기존 중첩 패키지 쓰기·압축 버퍼 절감은 유지한다.

## 후속 승인으로 실제 구현한 RPC 범위

[RpcPackageInvokePatch](../Networking/RpcPackageInvokePatch.cs)는 원본 `RpcMethod<ZPackage>.Invoke`의 straight-line 호출 계약을 확인하고 `Delegate.DynamicInvoke(object[])` 한 곳만 치환한다. wrapper의 Harmony Prefix/Postfix는 유지하고, 앞선 transpiler가 이 호출 흐름을 바꾸면 해당 최적화를 적용하지 않는다. helper 앞의 `GetParameters`와 `Deserialize` 및 그 패치는 그대로 실행된다. 따라서 이번 구현은 **인자 배열 할당 절감이 아니라 리플렉션 호출 비용 절감**이다.

현재 wrapper 타입, 실제 delegate 타입과 method의 두 인자형, void 반환, 단일 handler와 전달 인자를 확인한 경우만 한 번 생성한 typed adapter로 호출한다. 변성·multicast·특수 bound delegate·다른 generic T·예상 밖 인자에서는 원래 `DynamicInvoke`를 사용한다. 이미 실행된 역직렬화 오류는 건드리지 않고 handler가 던진 예외만 원본과 같은 `TargetInvocationException`으로 감싼다.

분류 캐시는 실제 delegate를 약한 키로 사용하며 결과 bool만 보관한다. `m_action` 교체는 다음 호출부터 새 delegate로 판정되고, 연결/handler를 강하게 보유하지 않는다. 별도 피어 상태·주기적 계측·자동 송신창은 필요 없다.

최초 RPC 구현에는 로컬 `RpcInvokeOptimization` 옵션이 있었으나, 최신 승인으로 제거했다. 이제 `Enabled=true`이면 검증된 RPC에 기본 적용하고 master off이면 원본 호출을 사용한다. `SchedulerThroughput`·진단·자동 송신창과 독립적이다. 검증 및 격리 측정 결과는 [RPC 검사 기록](../tests/RpcInvoke/README.md)에 보관한다.

## 최신 설정 정책 — 세 최적화를 기본 기능으로 고정

- `PackageWriteOptimization`, `RpcInvokeOptimization`, `CreatureSyncReduction`의 필드·설정 바인딩·개별 gate를 제거했다. 고급 설정이나 숨은 cfg 옵션으로 옮긴 것이 아니다.
- 세 기능은 `Enabled=true`일 때 현재의 보수적인 동작을 적용한다. `SchedulerThroughput=0`이나 `PayloadReducerStrength=0`으로 해당 기본 기능이 꺼지지는 않는다. master off의 원본 처리, 구조 검증 실패 시 fallback, 예외 처리와 handler/버퍼 소유권은 유지했다.
- 생물 동기화는 master 설정 변경 시 상태를 초기화하는 이벤트를 유지하고, 삭제된 개별 옵션의 이벤트만 제거했다. 재활성화 시 이전 생물 억제 상태를 이어 쓰지 않는다.
- 기존 cfg에 세 이름의 항목이 남아 있어도 읽거나 바인딩하지 않는다. 이전 `false`도 기본 적용을 막지 않는다. 사용자 파일의 다른 설정은 보존한다.
- `SchedulerDiagnostics`는 메인의 로컬 기본 false 옵션으로 유지한다. 서버/호스트에서만 켜도 각 원격 피어의 서버 송신 상태를 기록한다. 클라이언트에서 진단을 켤 필요는 없고, 진단이 송신창을 자동 조절하지 않는다.
- 자동 송신창 브랜치 `codex/experimental-adaptive-send-window`의 커밋 `339f604966d0281073ce37955ceb179c0e023e67`은 수정하지 않았다.

옵션 제거 후 `Debug -p:DeployToGame=true` 빌드는 경고·오류 0으로 완료했다. 최종 병합 DLL과 Steam Valheim 설치 DLL의 SHA-256은 모두 `A2A5F8043DD43E70A200A616A02AE9F8C1FAF9BD0E4D5D21AC50F4BCF47F036A`다. 원본 1.0.21 클라이언트·서버 각각 Compatibility 263개, CreatureSync x64 Mono 167개, RPC x64 Mono 479개, Scheduler x64 Mono 37개 검사를 정상 종료 코드 0으로 통과했다. 이전 false 항목의 비활성화 효과 제거, 바인딩/필드 부재, master OFF/ON, 슬라이더 0에서도 기본 기능 유지와 기존 fallback을 검사했다. RPC 검사 수 감소는 삭제된 개별 옵션 OFF 비교를 제거했기 때문이며 기존 원본/예외/handler 비교는 유지한다. 실제 게임 실행, Release·ZIP·게시 또는 버전 변경은 하지 않았다. 아래 앞선 단계의 검증 해시와 측정은 당시 기록으로 보존한다.

## 1. 제한된 RPC 직접 호출 경로

초기 검토에서 확인한 원본 `ZRpc.RpcMethod<T>.Invoke`는 매 호출마다 `m_action.Method.GetParameters()`로 실제 handler 서명을 읽고, `Deserialize`에서 `List<object>`와 그 내부 배열·`ToArray()` 결과를 만들며, `DynamicInvoke`로 handler를 호출한다. 정확히 `ZRpc, ZPackage`를 받는 handler를 캐시된 typed adapter로 부르면 반복 호출 비용을 줄일 수 있다. 현재 SkadiNet은 게임 DLL에 직접 컴파일 참조하지 않으므로 실행 시 타입에 맞는 delegate로 연결했다. 정상 경로의 adapter 안에서 `MethodInfo.Invoke`나 `DynamicInvoke`를 다시 호출하지 않는다.

`ReadPackage()`가 만드는 패키지와 내용 복사는 유지한다. 처음 검토한 인자 목록/배열 제거도 현재는 보류했다. `Deserialize`를 건너뛰면 그 함수에 적용된 다른 패치까지 생략하므로, 동작 보존 범위를 명확히 하기 위해 호출 한 곳만 바꾼다. 이번 이익을 배열 무할당, 패키지 무복사 또는 네트워크 송신량 감소로 설명해서는 안 된다.

구현 범위는 처음에 검증된 단일 exact handler로 제한하는 편이 적절하다.

- wrapper의 실제 generic 타입과 현재 `m_action.Method`의 실제 인자형을 검사한다. delegate 변성 때문에 `Action<ZRpc,ZPackage>`로 캐스팅 가능해도 원본 handler가 `object` 인자를 받을 수 있다. 원본은 generic T가 아니라 실제 메서드 서명으로 역직렬화한다.
- null, 변성, 특수 bound delegate, 미검증 multicast와 다른 T는 원본 호출을 유지한다. multicast도 구현 가능하지만 마지막 handler의 `Method`를 읽는 원본 역직렬화와 실행 순서·예외 시 중단을 함께 검증해야 한다.
- handler 교체를 반영한다. 일반 재등록은 새 wrapper를 만들지만 외부 패치가 기존 `m_action`을 바꿀 수 있으므로 캐시된 필드 접근자로 delegate identity를 확인하고 필요할 때 재분류한다.
- 원본 `ReadPackage()`를 handler용 catch 바깥에서 호출한다. handler가 던진 예외만 `TargetInvocationException`으로 감싸야 원본 `ZRpc.Update`의 `EndOfStreamException` → `IncompatibleVersion` 구분을 보존한다. 빈/잘린/음수 길이도 원본 역직렬화 동작과 비교한다.
- Harmony의 참조형 generic 코드 공유에 대비해 실제 인스턴스 타입 guard와 원본 DLL을 사용한 x64 Mono 격리 검사를 둔다. [Harmony generic 패치 설명](https://harmony.pardeike.net/v2/articles/patching-edgecases.html#generics), [DynamicInvoke 예외 계약](https://learn.microsoft.com/en-us/dotnet/api/system.delegate.dynamicinvoke?view=netframework-4.8.1).

NPS의 `RpcInvokePatches.cs`는 좁은 typed 호출의 참고가 되지만 `ConditionalWeakTable`에 최초 delegate를 저장하는 구현은 기존 wrapper의 handler 교체를 놓칠 수 있다. 그대로 가져오는 대신 이 경계를 보완해야 한다.

검증은 정상 handler, 교체·재등록, 변성·multicast fallback, handler 예외와 역직렬화 예외, 다른 참조형 T, 원본/패치 결과와 할당량 비교를 포함한다. 성능 비교는 wrapper 단독 비용뿐 아니라 실제 RPC 처리 전체에서 차이가 있는지 확인한다.

## 2. 후보 목록 캐시

2026-11-07 후속 구현: 아래 좁은 후보 중 **동일 송신 배치의 raw near/distant 재사용**만 도입했다. 예정된 피어의 zone·전체 SimulationDistance가 반복되는 키만 캐시에 넣어 분산 피어의 불필요한 목록 복사를 피한다. 변경 무효화, 원본 조회 계약·외부 Harmony 패치 검사와 한도·배치 종료 정리를 적용했다. [현재 구현·검증 범위](raw-candidate-cache.md)를 기준으로 보며, 아래 내용은 당시 채택 조건과 보류한 넓은 캐시를 설명하는 검토 기록이다.

원본 `FindSectorObjects`와 `CreateSyncList`는 이미 scratch 목록과 visited set을 재사용한다. 단순히 목록 풀을 추가하는 것으로 줄어드는 정상 경로 할당은 거의 없다. 수집을 생략하는 캐시라면 새 객체와 이동한 객체를 언제 발견하는지가 핵심이다.

원본 서버의 순서는 raw near/distant 수집 → near의 현재 `ShouldSend` 판정 → 현재 정렬 → eligible near가 10개 미만이면 distant 추가 → force-send다. `ShouldSend`는 시간 기반이 아니라 현재 피어 기록과 ZDO의 owner/data revision 비교다. 시간·현재 위치·소유권은 정렬에 영향을 준다. 피어 sector invalidation이 기록을 제거할 수도 있어 ZDO revision만 같다고 과거 `ShouldSend=false`를 유지하면 안 된다. SkadiNet의 층 필터와 AlwaysSend도 기존 순서에 들어가야 한다.

NPS 기본 TTL은 100 ms이고 설정 설명도 sector 이동 객체의 발견 지연을 허용한다고 명시한다. Load/LoadChunks에는 전역 무효화를 연결하지만 일반 생성·이동·제거에는 같은 즉시 무효화가 없다. UID/유효성 검사로 오래된 항목과 풀 재사용을 걸러도 새로 들어온 객체는 발견할 수 없다. 피어별 여러 목록·UID/revision 배열·lowered set도 보유한다. 따라서 원본 결과를 그대로 재사용하는 순수 캐시로 취급하지 않는다.

Skadi 기본 35의 명목 송신 간격은 약 65 ms이고 8피어에서는 배치 크기가 4다. 시간 예산에 걸리지 않아도 동일 피어 재방문은 약 130 ms이므로 100 ms 피어별 TTL이 계속 만료되는 예가 가능하다. 실제 hit율은 서버 상황별로 측정해야 한다.

좁은 실험은 **같은 `SendToPeerBatch` 호출 안에서 같은 zone과 전체 SimulationDistance 값을 가진 피어끼리 raw near/distant 수집 결과만 공유**하는 방식이다. 다음 배치로 넘기지 않아 TTL과 장기 피어 이력이 필요 없지만 다음 조건은 남는다.

- 생성·파괴·sector 이동·portal 변경·로딩·`Distant` 변경을 포괄하는 무효화. `Deserialize`는 `SetDistant`를 거치지 않고 property setter를 직접 사용한다.
- 다른 Harmony 코드의 재진입으로 같은 배치 안에서 상태가 바뀌면 즉시 폐기. 같은 프레임이라는 사실만으로 불변을 보장하지 않는다.
- 풀에 반환된 같은 ZDO 참조가 새 UID로 재사용될 수 있으므로 참조·UID 정체성을 함께 확인.
- cached raw 목록을 별도 scratch에 복사한 뒤 피어별 층 필터·현재 revision 판정·정렬·distant 조건·force-send 수행. `DungeonLayerFilter`는 목록을 제자리에서 삭제하므로 공유 목록을 그대로 넘기면 피어 간 결과가 오염된다.
- 캐시 크기 제한과 배치 종료/예외 시 정리. hit에도 O(N) 복사·검증·정렬이 남으므로 수집 절감보다 부가 비용이 크면 채택하지 않는다.

검증에서는 후보 UID 집합뿐 아니라 **최종 순서까지** 원본과 비교한다. 풀 재사용·층 이동·portal·반경 변경·피어 기록 삭제·강제 전송·10개 경계·재진입을 포함한다. 밀집 피어에서는 전체 배치 시간이 줄고, 단독/분산/계속 이동하는 피어에서는 회귀가 없는지 비교한 뒤 판단한다.

## 3. RPC 송신 프레임 재사용

원본 `ZRoutedRpc.RouteRPC`는 이미 inner routed payload를 한 번 직렬화하고 여러 피어에 전달한다. 추가로 줄일 대상은 수신자마다 반복하는 outer ZRpc envelope 작성, `params object[]`, hash/type dispatch다. SkadiNet의 `PackageWritePatch`가 이미 nested `Write(ZPackage)`의 중간 `GetArray()`를 제거했으므로 이를 새 효과로 중복 계산하지 않는다.

최종 transport 버퍼의 소유권은 남아야 한다. Steam은 `GetArray()` 사본을 큐에 넣는다. **PlayFab은 입력 패키지 자체에 sequence와 message type을 덧붙인 다음 사본을 만든다.** 공통 frame을 재사용하려면 매 수신자 전송 전에 기본 Length/Position을 복원해야 하며 최종 큐 사본까지 없앨 수는 없다.

추가로 보존해야 하는 조건은 다음과 같다.

- `ZRpc.SendPackage(pkg)`는 카운터에는 인자를 쓰지만 실제 전송에는 필드 `m_pkg`를 사용한다. 새 공통 frame을 이 메서드의 인자로 넘기는 것만으로 구현할 수 없다.
- 카운터는 압축/PlayFab footer가 붙기 전 RPC 길이로 계산한다. debug 모드에서는 hash 뒤 method 문자열이 들어가는 형식도 보존한다.
- target peer·준비 상태·sender 제외·클라이언트 forwarding·순서와 단일 전달을 유지한다. 일부 수신자에게 보낸 뒤 전체 원본으로 fallback하면 중복 송신된다.
- 기존 `ISocket.Send` 경로를 유지해 SkadiNet의 피어별 압축 협상을 보존한다. 공통 원본 frame과 피어별 압축 결과를 구분한다.
- NPS 전역 mutable frame의 owner stamp만으로는 현재 Send prefix가 재진입해 frame을 덮는 상황까지 보호하지 못한다. 호출별 소유권이나 재진입 시 별도 frame이 필요하다.
- 입력을 보관/변경할 수 있는 미검증 socket이나 패치 계약 밖에서는 원본 경로를 사용한다.

단일 수신자에서는 여러 수신자용 재사용의 이익이 작고, inner package를 유지하면서 매번 outer package까지 새로 만들면 할당이 늘 수 있다. 다수 피어 broadcast에 한정한 비교가 먼저다. 정확한 바이트·길이·위치·카운터, Steam/PlayFab/혼합 수신자, 압축 협상 차이, debug 형식, 재진입, 중간 예외에서 중복/누락 여부를 검증해야 한다. 전체 RPC 라우터 재작성과는 별도 후보로 둔다.

## 근거 자료

원본을 publicize하거나 변경하지 않고 기존 추출 자료를 사용했다.

- [클라이언트 원본 추출 폴더](C:/Users/blizz/.codex/references/valheim/snapshots/client-b26249040-windows-x64-20261029T094619Z-depot-restored/derived/ilspy-9.1.0.7988-r1/assemblies/assembly_valheim/csharp)
- [서버 원본 추출 폴더](C:/Users/blizz/.codex/references/valheim/snapshots/dedicated-server-b26266951-windows-x64-20261029T094713Z-depot-restored/derived/ilspy-9.1.0.7988-r1/assemblies/assembly_valheim/csharp)

두 역할의 `ZRpc`, `ZPackage`, `ZRoutedRpc`, `ZPlayFabSocket`, `ZDO`, `ZDOPool`, `SimulationDistance` 추출 내용을 대조했다. `ZSteamSocket.Send`의 큐 사본 계약과 `ZDOMan`의 후보 수집/정렬 경로도 양쪽에서 확인했다. 아래 원본 행 번호는 클라이언트 추출 기준이다.

| 영역 | 원본 위치 | 참고 모드 / 현재 구현 |
| --- | --- | --- |
| RPC 수신 호출 | `ZRpc.cs:38,47,139,240,370,411`, `ZPackage.cs:369` | [NPS RpcInvokePatches](../../OverallPerformance/refer/decompiled/NetworkPerformanceSystem/NetworkPerformanceSystem.Patches/RpcInvokePatches.cs) |
| 후보 수집·정렬 | `ZDOMan.cs:38,52,1208,1278,1354,1377,1433,1450` | [NPS SyncListCache](../../OverallPerformance/refer/decompiled/NetworkPerformanceSystem/NetworkPerformanceSystem.Runtime/SyncListCache.cs), [패치](../../OverallPerformance/refer/decompiled/NetworkPerformanceSystem/NetworkPerformanceSystem.Patches/SyncListCachePatches.cs), [설정](../../OverallPerformance/refer/decompiled/NetworkPerformanceSystem/NetworkPerformanceSystem/ValConfig.cs), [Skadi 층 필터](../Zdo/DungeonLayerFilter.cs) |
| 후보 무효화·정체성 | `ZDOMan.cs:789,798,811,1030,1798`, `ZDO.cs:88,282,545,952`, `ZDOPool.cs:33` | 원본 생성·로딩·제거·portal·Distant·풀 재사용 경계 |
| RPC 송신 프레임 | `ZRoutedRpc.cs:140`, `ZRpc.cs:281,290`, `ZPlayFabSocket.cs:649`, `ZSteamSocket.cs:241` | [NPS RelaySend](../../OverallPerformance/refer/decompiled/NetworkPerformanceSystem/NetworkPerformanceSystem.Runtime/RelaySend.cs), [Skadi 중첩 쓰기](../Networking/PackageWritePatch.cs), [압축 훅](../Networking/CompressionPatches.cs), [패키지 버퍼](../Networking/ZPackageTools.cs) |

## 자동 송신창 분리 시점의 검증

- `dotnet build SkadiNet.sln -c Debug -p:DeployToGame=true`: 경고·오류 0. 최종 병합 DLL을 Steam Valheim `BepInEx/plugins/SkadiNet.dll`에 자동 복사했다.
- 빌드/설치 DLL SHA-256 일치: `BDE48F7D7CA6DE8BF1CED9941E53EE9A227551B5810898B6631D794CEA347D20`.
- 원본 1.0.21 클라이언트·서버별 [Compatibility](../tests/Compatibility/README.md) 255개, [x64 Unity Mono Scheduler](../tests/Scheduler/README.md) 37개 통과. 테스트 프로젝트 빌드도 경고·오류 0, 검사 종료 코드 0.
- Compatibility는 원본 메타데이터·IL·고정 창과 진단 독립성·시간 예산/회전 및 자동 송신창 타입/설정 부재를 검사했다. 두 Player Prepare 실행의 기존 desktop CLR 제한은 남는다.
- Mono 검사는 실제 Harmony transpiler와 원본 `SendZDOs`의 큐/최소 패키지 조기 반환을 실행했다. 그 뒤의 Unity world 처리·직렬화·native transport를 실행한 것은 아니다. 호스트의 기존 Unity.Time 내부호출/byte-array assembly 진단 메시지와 실제 실행 한계는 Scheduler README에 기록했다.
- 실제 게임·멀티플레이 성능은 미측정이다. 후보 세 가지는 정적 검토 결과이며 별도 구현/실행 결과가 아니다. Release, 버전 변경, ZIP 생성 또는 게시를 하지 않았다.

## RPC 후속 구현의 검증

- `dotnet build SkadiNet.sln -c Debug -p:DeployToGame=true`: 경고·오류 0. 최종 병합 DLL과 Steam Valheim 설치 DLL의 SHA-256은 모두 `D928F7518315D2AA64A5C17348567C99E9D26B6C427C70F9F963B4620C0D6AB0`이다.
- 원본 1.0.21 클라이언트·서버별 RPC 전용 x64 Unity Mono 검사 **576개**, 기존 Compatibility **255개**, Scheduler Mono **37개** 통과. 정상 정리·종료 코드 0. 자동 송신창 타입/옵션 부재도 유지한다.
- RPC 검사는 실제 Harmony 변환·원본 wrapper 실행·다른 참조형/값형 T·handler 교체/재등록·변성/multicast/bound/null·잘린 패키지·예외 체인·reader 위치·재진입·수신 패키지 소유권·다른 Deserialize postfix 적용·계약 불일치 시 원본 유지와 스위치 전환을 비교했다.
- 20,000회씩 5회 측정한 원본 전체 ZPackage wrapper의 중앙값은 클라이언트 **13.890 → 7.845 ms**, 서버 **13.824 → 7.930 ms**였다. 할당은 양쪽 **1,208 B/call**로 동일했다. 문자열 fallback은 약 **1.7~2.8%** 증가했고 int 경로는 약 ±0.5% 차이였다. 이 비용도 포함한 실제 게임 이익은 미측정이다.
- 정확한 fixture·측정 순서·범위·재현 명령은 [RPC 검사 기록](../tests/RpcInvoke/README.md)을 따른다. 원본 DLL을 publicize하거나 변경하지 않았고 native transport·Unity world·멀티플레이 실행은 하지 않았다. Release·ZIP·게시 또는 main 자동 커밋은 하지 않았다.
