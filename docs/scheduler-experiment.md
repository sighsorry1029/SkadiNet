# 서버 송신창 실험과 상세 진단

2026-11-07, SkadiNet 1.1.6 개발 소스. 원본 Valheim 1.0.21 Windows x64 클라이언트 b26249040·데디케이트 서버 b26266951 기준이다. 자동 송신창을 메인에 **기본 OFF인 서버 전용 실험**으로 다시 통합했다. 이전 사이드 브랜치 `codex/experimental-adaptive-send-window` / `339f604966d0281073ce37955ceb179c0e023e67`은 보존했다. 전체 브랜치를 병합하지 않아 최근 RPC 최적화와 세 개별 최적화 옵션 제거도 유지한다.

## 설정

| 서버/호스트의 설정 | 동작 |
| --- | --- |
| 두 옵션 OFF | 기존 고정 창. 추가 통신 상태 조회·상세 시계 측정·제어 상태 없음. 작은 비활성 계측 훅과 기존 배치 시간 예산 시계는 남음. |
| `[Experimental] SchedulerDiagnostics=true`만 | 고정 창 유지 + 상세 통계와 공용 Steam 관측. |
| `[Experimental] AdaptiveSendWindow=true`만 | 제어에 필요한 공용 관측 + 제한된 피어별 자동 창. 상세 단계 계측·로그 없음. |
| 두 옵션 ON | 관측을 공유하면서 자동 조절과 상세 통계·결정 이유 기록. |

두 옵션은 `[Experimental]`에 있으며 기본 false이고 서버 동기화 대상이 아니다. **서버/호스트에서만 켜면 된다.** 서로 독립적이므로 진단을 켜도 자동 송신창이 활성화되지는 않는다. 클라이언트의 자동 창 옵션을 켜도 클라이언트→서버 송신은 조절하지 않는다. 서버 로그는 서버→피어 경로와 서버가 읽을 수 있는 연결 상태를 보여 주며 클라이언트 FPS, 수신 후 적용 시간이나 원격 수신 완료를 측정하지 않는다.

2026-11-09 설정 정리에서 `SchedulerDiagnostics`를 `[General]`에서 `[Experimental]`로 옮겼다. 이전 `[General]` 키는 읽거나 이관하지 않는다. 새 `[Experimental]` 키는 저장된 값이 있으면 유지하고 없으면 false로 시작한다. `[Experimental] AdaptiveSendWindow`의 기존 값도 유지되므로 예전 실험 cfg에 true가 남아 있다면 고정 창 기준 비교 전에 false로 설정한다. `DungeonLayerFiltering`의 기본값은 false로 유지한다.

`SchedulerThroughput`은 기존대로 송신 빈도·배치 피어 수·창 상한·soft 시간 예산을 정한다. 기본 35는 약 48 KiB와 배치당 4 ms, 100은 192 KiB와 8 ms다. 자동 창은 그 상한 안에서만 줄이고 회복하며 시간 예산을 바꾸지 않는다. 한 피어의 완전한 송신은 중간에 끊지 않아 예산을 초과할 수 있다. 슬라이더 0 또는 master OFF에서는 원본 스케줄러/창을 사용한다.

## 계측과 제어 경계

- 원본 `GetSendQueueSize()` 결과를 IL에서 복제해 진단에 전달한다. 진단용 추가 큐 호출은 없고 원본의 **매 시도 최신 큐 검사**는 그대로다.
- Steam RTT, 실제 송신 B/s, 품질, pending reliable/unreliable, unacked를 소켓당 최대 1초 간격으로 읽는다. 두 기능은 같은 캐시를 사용한다. 이는 원본 큐 검사에 내부적으로 필요한 Steam 조회를 제거한다는 뜻은 아니다.
- 성공한 공용 표본의 유효기간은 3초다. 연결 handle 변경·재접속을 분리하고, PlayFab/알 수 없는 wrapper·관측 실패에는 고정 창으로 돌아간다. Steam pending은 managed queue를 포함하지 않아 게임 큐와 동일한 값이 아니다.
- 제어는 1초 이상의 새 표본 간격에서만 갱신한다. 두 번 연속 혼잡 관찰 후 제한적으로 축소하고 세 번 연속 양호한 관찰 후 점진 회복한다. 10 KiB 하한과 슬라이더 상한을 유지하며 낮은 수요·캐시된 표본에서는 불필요하게 조절하지 않는다. 실제 송신률은 현재 수요/창에 제한된 값이지 회선 용량이 아니다.
- flush는 고정 상한·원래 최소 패키지 검사와 큐 차감을 유지하며 제어기를 학습시키지 않는다.
- 자동 창 OFF 시 즉시 고정 창으로 복귀하고 제어 상태를 정리한다. 진단이 ON이면 관측/통계는 유지한다. 진단 OFF도 자동 제어 상태를 지우지 않는다. 두 기능 OFF·master OFF·슬라이더 0·세션 종료는 필요한 공용 상태를 정리하고, 피어 연결 해제는 해당 소켓 상태를 제거한다.
- 원본 메서드 계약이 맞지 않으면 해당 계측/창 패치를 적용하지 않는다. 원본 송신·후보 선택·소유권·revision·패키지/RPC 동작을 대체하지 않는다. `hooksQueue`, `hooksSend`, `hooksCandidates`와 시작 경고로 적용 범위를 확인한다.

## 로그 해석

통계는 약 60초 간격으로 `[SchedulerBatch]`와 피어별 `[Scheduler]`에 기록한다. 활성 서버 배치에서 보고하므로 배치가 멈추면 정확히 60초마다 나오지는 않는다. `intervalSec`는 실제 집계 기간이다. 보고 뒤 횟수·합계·최댓값을 비우고 최근 시도/송신 시각과 공용 관측은 보존한다. 무한히 늘어나는 표본 목록은 사용하지 않는다.

| 항목 | 의미와 한계 |
| --- | --- |
| `timeBudgetStops` / `peerLimitStops` | 남은 피어가 있을 때 시간 예산 / 배치 피어 수 제한으로 멈춘 횟수. |
| `deferredPeerAttempts` | 각 배치에서 서비스하지 못한 피어 기회의 합. 고유 피어 수나 미송신 패킷 수가 아님. |
| `meanBatchMs`, `maxBatchMs` | 진단·공용 관측·보고 작업을 포함한 전체 배치 경과시간. |
| `meanCostMs`, `maxCostMs`, `telemetryLookupMs` | 피어 시도 경과시간과 그 안의 진단 관측 조회 시간. CPU 사용률이 아니며 관측 시간은 전체 비용에 이미 포함됨. |
| `reportedQueueBytes` | 최근 실제 진입 검사값. Steam은 managed/pending/unacked 합계, PlayFab은 원본이 보고하는 inflight/4. 로그 출력 순간 재조회한 값이 아님. |
| `outcomes` | `queue-full`, `min-budget`, `no-changes`, `sent`, `error`, 미분류 false를 구분. |
| `candidateTotal`, `rawGather`, `sort` | 후보 목록 생성 전체, 원본 구역 수집, 서버 정렬의 평균/최대 경과시간. |
| `candidateOther` | 전체 후보 시간에서 수집·정렬을 뺀 평균 잔여 시간. 필터·distant/force·던전 우선순위 등의 합이며 순수 필터 시간으로 단정하지 않음. 예외 등으로 단계 횟수가 다르면 unavailable. |
| `packageAssembly` | invalid-sector 처리, ZDO 직렬화, 패키지 쓰기·revision bookkeeping을 포함. ZDO별 시계 호출은 넣지 않음. |
| `rpcHandoff` | 최종 ZDOData RPC 호출 경과시간. 실제 네트워크 전송/원격 적용 완료 시간 아님. |
| `candidates`, `sentZdos`, `remainingCandidates` | 만들어진 후보, 완료된 직렬화 수, 이번 패키지에 담지 못한 후보의 합. 원본 sent counter 차이를 사용하며 별도 후보 정책은 없음. |
| `packageBytes` | 구성된 패키지 바이트. 압축·transport framing 전 수치이고 RPC가 이후 실패한 패키지도 포함하므로 `sends/errors`와 함께 읽음. |
| `transportFreshSamples`, `sampled*` | 새 성공 표본 수, 표본 RTT/송신률 평균·최대, pending/unacked 최대, remote quality 최소. 동일 캐시 표본은 중복 집계하지 않음. |
| `observationAgeSec`, `observationFresh`, `transportFailures` | 마지막 관측의 나이·유효 여부와 미지원/끊김/오래됨/조회 실패 등. 계측 불가를 정상 0으로 취급하지 않음. |
| `windowCap`, `windowBytes`, `decisions` | 최근 상한·선택 창과 축소/회복/유지/고정/fallback 이유별 횟수. 캐시 표본 유지도 시도마다 세므로 모두 새 제어 결정 횟수는 아님. |

`sends`는 원본 `SendZDOs=true` 횟수다. 서비스 대기는 처음 관찰한 시각부터 첫 시도까지, 이후 시도 사이의 간격이다. 시간 합계는 겹치는 포함 구간이 있으므로 단계·전체 값을 모두 더하면 안 된다.

## 서버 비교 방법과 남은 범위

같은 `SchedulerThroughput`과 유사한 인원·활동으로 먼저 진단만 켠 고정 창을 기록하고, 다음에는 진단을 유지한 채 자동 창을 켜서 비교한다. 설정 변경 직후의 혼합 집계 구간은 제외하고 여러 구간을 비교한다. 큐 크기만 줄었다고 개선으로 판정하지 않는다. 실제 직렬화량·미처리 후보, 피어 서비스 대기, 전체 배치/최대 시도 비용, 혼잡 해소 후 회복, 재이동·텔레포트·초기 로딩의 체감 지연을 함께 본다.

이번 결과는 기본 ON 채택이나 실서버 성능 향상 증명이 아니다. 후보 목록 캐시, 구조물 전송 묶음, RPC 라우팅 변경·송신 프레임 재사용은 도입하지 않았다. 이 로그를 근거로 표본 주기·임계값·축소/회복 속도를 후속 패치에서 조정할 수 있다.

## 검증

`dotnet build SkadiNet.sln -c Debug -p:DeployToGame=true`가 경고·오류 0개로 완료됐고 최종 병합 DLL을 Steam Valheim의 `BepInEx/plugins/SkadiNet.dll`에 자동 복사했다. 출력과 설치 DLL의 SHA-256은 모두 다음과 같다.

`459E1299DF8F2EE4475E0A96B3954F88F53D8F5233420B22A43238F4ACC43605`

| 검사 | 결과 |
| --- | --- |
| 정책 linked-source 검사 | 322개 통과. 축소/회복/캐시/유휴/신선도/상한/결정 이유. |
| 공용 계측/제어 fixture | 68개 통과. 두 소비자 공유, 샘플 간격, 서버 제한·OFF·재접속 수명. |
| 원본 Steam 메타데이터/접근 검사 | 클라이언트·서버 각각 74개, x64 Unity Mono 정상 종료. 네이티브 Steam 호출은 fixture로 대체. |
| 최종 DLL Compatibility | 원본 클라이언트·서버 각각 356개. 설정 조합/범위·공용 관측·제어 정리·구간 통계/표본 중복/불가 표시와 기존 검사. |
| 최종 DLL Scheduler | 각각 289개, x64 Unity Mono 정상 종료. 실제 원본 SendZDOs 조기 반환 경로, 큐 한 번 조회, 옵션/역할/슬라이더/flush 조합·패치 등록 순서 반전. |
| 최종 DLL 상세 계측 | 각각 42개, desktop CLR 및 x64 Unity Mono 정상 종료. 원본 IL 계약·변조 시 원자적 거부·Dungeon 경계·원본 패키지 크기·counter wrap. |
| 최종 DLL 기존 기능 회귀 검사 | CreatureSync 167개, RPC 479개씩 양쪽 원본 모두 x64 Unity Mono 정상 종료. |

테스트 프로젝트 빌드도 경고·오류 0개다. 원본은 publicize하지 않았다. 독립 호스트에 기존 byte-array assembly 파일명 경고와 Unity.Time JIT 경고가 남지만 관련 실행은 정상 정리·종료 코드 0을 확인했다. 상세 패키지/후보 본문은 IL·helper 격리 검증이며 실제 Unity 월드 전체 송신은 실행하지 않았다. 실제 게임·서버·크로스플레이·네이티브 Steam 트래픽의 성능/동작 검증과 구분한다. Release·ZIP·게시·버전 변경은 수행하지 않았다.

재현 절차: [Compatibility](../tests/Compatibility/README.md), [Scheduler](../tests/Scheduler/README.md), [상세 계측](../tests/SchedulerDiagnostics/README.md), [정책](../tests/AdaptiveWindowPolicy/README.md), [공용 관측](../tests/TransportTelemetry/README.md).
