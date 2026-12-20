# Phase 1-4 · 추론 상태, 취소, 장애 복구

## 실행 조건

한 GPU에서 한 C/M 프로세스가 하나의 llama-server를 제어한다. [빠른 시작](../README.md)의 명령 또는 [Phase 1-3 설정](PHASE_1_3.md)에 `--metrics`를 포함해 실행한다. llama-server는 `-np 1 --no-slots --metrics`로 설정한다. 실제 시험에는 Windows x64, llama.cpp 빌드 10107, Qwen3 4B Q4_K_M, 컨텍스트 8192를 사용했다.

C/M과 llama-server는 각각 루프백에 바인딩한다. 운영 시에는 프로그램용 `CONTEXT_MANAGER_API_KEY`와 모델용 `CM_LLAMA_API_KEY`를 분리한다. 모델용 키는 llama-server의 `LLAMA_API_KEY`와 일치해야 한다. 별도 프로그램이 모델을 직접 호출하거나 동일 GPU에 독립 서버를 여러 개 실행하면 단일 실행을 보장할 수 없다.

## 화면과 API

`GET /health`는 C/M 프로세스, `GET /ready`는 모델 연결과 ID를 점검한다. **전송 가능 여부는 `GET /v1/status`로 확인한다.** 정상적인 조회는 HTTP 200과 두 필드만 반환한다.

```json
{"status":"busy","available":false}
```

| 상태 | 화면에서 권장하는 처리 | 새 채팅 요청 |
|---|---|---|
| `available` | 전송 허용 | 서버가 수락 시점에 다시 확인 |
| `busy` | 작성은 허용하고 전송 중지 | 429 `model_busy` |
| `recovering` | 실행 종료 또는 지표 확인 중으로 표시 | 503 `model_recovering` |
| `unavailable` | 연결 또는 모델 이름 확인 | 503 `model_unavailable` |

상태 조회는 예약이 아니다. 동시에 전송하면 첫 요청 한 건만 실행한다. 상태가 바뀌어도 거절된 요청은 자동 전송하지 않는다. 클라이언트는 사용자가 작성한 내용을 유지한다. 응답에는 다른 요청의 질문, 사용자명, 세션 ID, 취소 키가 없다.

## 취소

1. 클라이언트가 요청마다 임의의 16바이트를 생성해 32자리 16진수 문자열로 만든다. PowerShell 7에서 `[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(16))`을 사용할 수 있다.
2. `POST /v1/chat/completions`에 선택 헤더 `X-CM-Cancel-Token`을 넣고 요청이 끝날 때까지 메모리에만 보관한다. 같은 값을 다른 요청에 재사용하지 않는다. 키를 지정하지 않은 클라이언트도 채팅을 사용할 수 있다.
3. 취소할 때 같은 키를 헤더에 넣어 `POST /v1/cancel`을 호출한다. 본문은 필요 없다. 서버 인증이 설정되어 있으면 두 호출 모두 Bearer 인증이 필요하다.
4. 취소 접수는 202, 원래 요청은 409 `generation_cancelled`다. 잘못된 키 형식은 400, 일치하는 실행 요청이 없으면 404다. 202는 취소 접수만 나타내므로 `/v1/status`를 다시 확인한다.

클라이언트 연결 종료도 취소로 처리한다. C/M은 llama.cpp에 내부 스트리밍으로 요청해 서버가 전송 도중 연결 종료를 감지할 수 있도록 한다. 외부 요청은 계속 `stream=false`를 사용한다. 부분 응답과 추론 과정은 반환하지 않는다. 도중에 잘린 스트림은 정상 답변으로 처리하지 않는다.

## 복구 기준

- 생성 제한 시간은 `CM_LLAMA_TIMEOUT_SECONDS`로 설정한다. 기본 120초이며 초과 시 504 `model_timeout`을 반환한다. 자동 재시도는 없다.
- 새 채팅마다 모델의 상태와 ID, `/metrics`의 `llamacpp:requests_processing` 및 `llamacpp:requests_deferred`가 모두 정상인지 확인한다. 두 수치 중 하나라도 0이 아니거나 값이 없거나 해석할 수 없으면 차단한다.
- 시작 직후 및 오류·취소 후에는 250ms 간격으로 두 번 연속 유휴 상태를 확인한다. 별도 감시 서비스가 필요 없으며 다음 상태 조회나 채팅 요청으로 확인을 진행한다. 모델 프로세스 자체를 자동으로 재기동하지 않는다.
- 모델 연결이 정상인데 계속 `recovering`이면 실행 중인 모델의 `--metrics` 옵션과 위 두 지표를 확인한다. 키 또는 원문이 포함될 수 있는 로그를 외부에 올리지 않는다.

## 검증

```powershell
dotnet test ContextManager.slnx -c Release
pwsh -NoProfile -File ./scripts/Test-Inference.ps1
```

두 번째 명령은 유휴 상태의 실제 C/M에서 장문 추론을 한 번 시작한다. 동시 요청 거절, 잘못된 취소 키 거절, 올바른 키 취소, 사용 가능 상태 복귀, 새 한국어 질문의 근거 인용을 검사한다. 다른 사용자의 질문을 대신 취소하지 않는다.

## A/O 연동 범위

A/O의 기존 `ContextManagerChatClient`는 채팅 API를 그대로 사용한다. [Hermes_equip PR #21](https://github.com/WithMK/Hermes_equip/pull/21)에서 `--cm-interactive`를 추가했다. 이 옵션은 A/O 웹 접수 전에 C/M 상태를 조회하고, A/O 측 실행 및 대기 건수 합계를 한 건으로 제한한다. C/M 설치만으로 기존 A/O의 대기열 정책이 바뀌지는 않는다.

Edge 테스트에서는 합성 문서 한 건을 A/O에 제공했다. 다른 요청 처리 중 버튼 비활성화, 요청 거절, 작업 DB 미등록, 초안 보존, 직접 재전송 후 실제 모델의 한국어 답변과 인용을 확인했다. 실제 문서 검색, 회사 네트워크 및 다중 사용자 인증은 시험 범위 밖이다. A/O 작업 전체를 취소하는 UI도 이번 C/M의 개별 추론 취소 API와 구분된다.
