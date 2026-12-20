# Phase 1-2 · 기본 API 서버

독립형 C/M을 실행해 모델 연결 전에도 클라이언트의 HTTP 요청을 확인하는 단계다. Windows x64에서 ASP.NET Core와 Kestrel을 사용한다. A/O, EquipmentRAG, GPU, 모델 파일 없이 실행할 수 있다.

## 1. 서버 실행

**Windows 배포본** — ZIP 전체를 전용 폴더에 풀고 `ContextManager.Api.exe`를 실행한다. 창에서 Ctrl+C를 누르면 종료된다. 배포 폴더의 DLL과 런타임 파일을 함께 보관한다. Windows 서비스 설치와 외부 PC의 직접 접속은 이 단계에 포함하지 않는다.

**소스 실행** — .NET 10 SDK가 있는 PC에서 저장소 루트로 이동한다.

```powershell
dotnet run --project src/ContextManager.Api
```

기본 주소는 `http://127.0.0.1:8091`이다. 루트 경로에는 웹 화면이 없다. 브라우저에서 [상태 확인](http://127.0.0.1:8091/health)을 열면 JSON이 나온다.

| 실행 시 환경변수 | 동작 |
|---|---|
| `CM_PORT` | 1~65535 사이의 포트. 기본값은 8091이다. |
| `CONTEXT_MANAGER_API_KEY` | 설정하면 상태 확인을 포함한 모든 경로에서 Bearer 키를 확인한다. 공백 없는 출력 가능 ASCII만 허용한다. 미설정 시 이 PC에서 인증 없이 호출할 수 있다. |

키는 저장소와 배포 파일에 넣지 않는다. 웹 브라우저의 주소창에서는 인증 헤더를 넣기 어려우므로 키를 설정했다면 아래 예시처럼 헤더를 전달한다. 프로세스에 적용한 설정은 재시작 시 다시 읽는다.

## 2. HTTP API

| 메서드 및 경로 | Phase 1-2의 응답 |
|---|---|
| `GET /health` | HTTP 200. C/M 프로세스가 HTTP 요청을 처리할 수 있다. |
| `GET /ready` | HTTP 503, `model_unavailable`. 모델은 미연결 상태다. |
| `GET /v1/models` | HTTP 200, `{"object":"list","data":[]}`. 임의의 모델을 등록하지 않는다. |
| `POST /v1/chat/completions` | 유효한 요청은 HTTP 503, `model_unavailable`. 잘못된 요청은 모델 확인 전에 거절한다. |

A/O의 [ContextManagerChatClient](https://github.com/WithMK/Hermes_equip/blob/main/src/hermes_equipment_poc/orchestrator/chat_client.py)가 쓰는 OpenAI 호환 비스트리밍 형식만 지원한다. 요청 본문은 최대 1 MiB의 UTF-8 JSON이다. 이 한도는 전송 크기이며 모델의 토큰 한도와 별개다.

| 필드 | 규칙 |
|---|---|
| `model` | 필수. 비어 있지 않은 문자열 |
| `messages` | 필수. 한 건 이상의 배열. 각 항목은 `role`과 문자열 `content`로 구성한다. |
| `role` | `system`, `user`, `assistant` 중 하나 |
| `stream` | 생략하거나 `false` 지정 |
| `temperature` | 0~2. 기본값 0.1 |
| `max_tokens` | 양의 정수. 기본값 1200 |
| `session_id` | 선택 사항. 최대 500자. 현재 대화 저장이나 복원은 수행하지 않는다. |

정의되지 않은 필드와 중복 필드는 거절한다. 모델 호출은 `IChatBackend` 인터페이스로 분리했다. 운영 실행 파일은 `UnconfiguredBackend`를 사용한다. 정상 응답의 `choices[0].message.content`, `finish_reason`, `usage`는 테스트 프로젝트에서만 생성해 확인한다. 실제 추론은 Phase 1-3에서 연결한다.

## 3. 호출 예시

서버를 실행한 상태에서 새 PowerShell 창으로 확인한다.

```powershell
$base = 'http://127.0.0.1:8091'
$headers = @{}
if ($env:CONTEXT_MANAGER_API_KEY) {
    $headers.Authorization = "Bearer $env:CONTEXT_MANAGER_API_KEY"
}
Invoke-RestMethod "$base/health" -Headers $headers
Invoke-RestMethod "$base/v1/models" -Headers $headers

$body = @{
    model = 'local-chat'
    messages = @(@{ role = 'user'; content = '오늘의 작업을 정리해 주세요.' })
    temperature = 0.1
    max_tokens = 256
    stream = $false
    session_id = 'sample'
} | ConvertTo-Json -Depth 5
try {
    Invoke-RestMethod "$base/v1/chat/completions" -Headers $headers -Method Post `
        -ContentType 'application/json; charset=utf-8' -Body ([Text.Encoding]::UTF8.GetBytes($body))
} catch {
    $_.ErrorDetails.Message
}
```

정상 형식의 요청은 현재 다음 오류를 받는다. 모델 미연결 상태에서 성공한 답변으로 처리하지 않도록 클라이언트에서 HTTP 상태와 오류 코드를 함께 확인한다.

```json
{
  "error": {
    "message": "연결된 모델이 준비되지 않았습니다.",
    "type": "server_error",
    "param": null,
    "code": "model_unavailable"
  }
}
```

그 밖에 잘못된 JSON·필드·스트리밍 요청은 400, 인증 오류는 401, 본문 한도 초과는 413, JSON이 아닌 요청은 415로 응답한다. 응답에는 사용자 질문, 세션 ID, 인증 키를 포함하지 않는다.

## 4. 빌드 및 검증

```powershell
dotnet test ContextManager.slnx -c Release
dotnet publish src/ContextManager.Api -c Release -r win-x64 --self-contained true -o artifacts/win-x64
```

테스트는 이 PC의 임시 루프백 포트에 실제 Kestrel 서버를 열어 HTTP로 확인한다. 테스트용 모델은 외부 서버를 호출하지 않는다. 첫 테스트 및 Windows 배포본 생성에는 NuGet 패키지와 런타임 팩을 받을 수 있는 빌드 환경이 필요하다. 자체 완결형 배포본을 실행하는 PC에는 .NET SDK가 필요 없다.

모델 연동, 추론 중 요청 거절, 토큰 계산과 세션 저장은 이후 단계에서 별도로 시험한다. 이 버전으로 운영 중인 모델 서버 주소를 대체하지 않는다.
