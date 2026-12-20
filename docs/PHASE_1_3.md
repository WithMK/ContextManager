# Phase 1-3 · llama.cpp 연결과 실모델 검증

> 이 문서는 1-3의 동작을 기록한다. [Phase 1-4](PHASE_1_4.md)부터 아래 실행 인수에 `--metrics`를 추가해야 한다.

## 1. 프로그램과 모델의 접점

회사와 개인 PC 모두 동일한 C/M API를 사용한다. C/M은 같은 컴퓨터에서 별도로 실행하는 llama.cpp의 `llama-server` 한 대에 연결한다. A/O, EquipmentRAG, Ollama가 없어도 실행할 수 있다. 모델과 실행 파일, 개인 설정, 키는 각 컴퓨터에서 관리한다.

```text
클라이언트 → C/M (127.0.0.1:8091, local-chat)
               → llama-server (127.0.0.1:18081, qwen3-4b)
                   → Qwen3-4B-Q4_K_M.gguf
```

호출 프로그램은 `local-chat`만 요청한다. 회사에서 모델을 바꿀 때는 GGUF 경로, llama-server의 `-a`와 C/M의 `CM_LLAMA_MODEL`을 맞춘다. 같은 GPU를 다른 프로그램이 직접 사용하면 C/M이 그 추론을 제어할 수 없다. 사내 웹 포털 연동은 이후 단계에서 검증한다.

## 2. 실행

.NET 10 SDK, llama-server와 호환 GPU 라이브러리, 사용할 GGUF 파일을 준비한다. 다음은 PowerShell 7에서 한 번씩 실행하는 예다. 경로와 GPU 레이어 수, 컨텍스트는 장비에 맞게 조정한다. 예시의 키는 실행마다 새로 만들고 파일에 기록하지 않는다.

```powershell
$env:LLAMA_API_KEY = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
$server = Start-Process -FilePath 'D:\llama\llama-server.exe' -PassThru -WindowStyle Hidden -ArgumentList @(
    '-m', '"D:\Models\Qwen3-4B-Q4_K_M.gguf"', '-a', 'qwen3-4b',
    '--host', '127.0.0.1', '--port', '18081', '-ngl', '99',
    '-c', '8192', '-np', '1', '--reasoning', 'off', '--no-ui', '--no-slots', '--offline'
)
$env:CM_LLAMA_API_KEY = $env:LLAMA_API_KEY
$env:LLAMA_API_KEY = $null
$env:CM_LLAMA_MODEL = 'qwen3-4b'
dotnet run --project src/ContextManager.Api
```

C/M은 저장소 루트에서 실행한다. 자체 완결형 Windows 배포본을 사용할 때는 마지막 명령 대신 배포 폴더의 `ContextManager.Api.exe`를 실행한다. C/M은 Ctrl+C로 종료하고 같은 터미널에서 `Stop-Process -InputObject $server`로 직접 시작한 모델 서버를 종료한다.

| 환경 변수 | 기본값 | 용도 |
|---|---|---|
| `CM_PORT` | 8091 | C/M 루프백 포트 |
| `CONTEXT_MANAGER_API_KEY` | 미설정 | 지정 시 상태 조회를 포함한 모든 C/M 요청에 Bearer 키 필요 |
| `CM_MODEL` | local-chat | 클라이언트에 공개하는 모델 이름 |
| `CM_LLAMA_PORT` | 18081 | 같은 PC의 llama-server 포트. C/M 포트와 달라야 한다. |
| `CM_LLAMA_MODEL` | local-chat | llama-server의 모델 ID와 대소문자까지 일치해야 한다. |
| `CM_LLAMA_API_KEY` | 미설정 | C/M이 llama-server에 보내는 별도 Bearer 키 |
| `CM_LLAMA_TIMEOUT_SECONDS` | 120 | 생성 요청 제한 시간, 1~3600초 |

C/M은 루프백에만 바인딩한다. 인증 키를 생략하면 같은 PC의 다른 프로세스에서도 호출할 수 있다. 회사에서는 클라이언트용 키와 모델 서버용 키를 분리하고, 인증이 적용된 포털 백엔드에서 호출한다.

## 3. 검증

별도 터미널에서 실행한다. C/M 인증을 설정했다면 터미널에도 해당 `CONTEXT_MANAGER_API_KEY`를 지정한다.

```powershell
dotnet test ContextManager.slnx -c Release
pwsh -NoProfile -File ./scripts/Test-Llama.ps1 -Port 8091 -Model local-chat
```

첫 명령은 외부 모델이 필요 없는 API 및 어댑터 테스트다. 두 번째 명령은 실행 중인 C/M을 통해 실제 모델에 합성 근거 두 개를 보내고, 답변에 ‘별빛나루’와 `[S1]`이 포함되고 `[S2]`가 없는지 확인한다. 종료 사유와 토큰 수도 검사한다. 문서 검색 정확도는 별도의 EquipmentRAG 연동 시험 대상이다.

| 요청 또는 조건 | 기대 결과 |
|---|---|
| `GET /health` | C/M이 실행 중이면 200 |
| `GET /ready` | llama-server의 상태와 모델 ID 일치 시 200, 미준비 시 503 |
| `GET /v1/models` | 준비된 공개 모델 이름 한 개 또는 빈 목록 |
| `POST /v1/chat/completions` | [요청 필드](PHASE_1_2.md)에 따른 비스트리밍 응답. 생성 텍스트와 종료 사유, 제공된 경우 토큰 수 포함 |
| 미등록 모델 이름 | 404 `model_not_found` |
| 추론 중 추가 요청 | 429 `model_busy`. 대기 또는 자동 재전송 없음 |
| llama.cpp의 컨텍스트 초과 오류 | 400 `context_length_exceeded` |
| 모델 미준비 또는 통신 불가 | 503 `model_unavailable` |
| 잘못된 생성 응답 또는 생성 시간 초과 | 502 `invalid_model_response` 또는 504 `model_timeout` |

## 4. 현재 한계

- `/ready`는 모델 연결 상태를 나타낸다. 요청 접수 가능 여부는 실제 생성 요청에서 확인한다.
- 한 C/M 프로세스가 생성 한 건을 처리한다. 클라이언트가 연결을 끊어도 모델 응답 또는 제한 시간까지 사용 중 상태를 유지한다. 시간 초과나 통신 장애 후 모델의 실제 종료를 재확인하는 기능은 Phase 1-4에서 다룬다.
- `session_id`는 모델에 전달하지 않는다. 대화 저장과 중간 요약은 아직 수행하지 않으므로 필요한 이력을 `messages`에 포함한다. 모델 호출 전 토큰 계산과 답변 공간 확보는 Phase 1-5의 범위다.
- 채팅은 문자열 메시지와 `stream=false`를 지원한다. 도구 호출과 스트리밍은 지원하지 않는다. Ollama 전용 어댑터는 보류했다.
