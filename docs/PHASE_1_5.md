# Phase 1-5 · 모델별 토큰 계산과 답변 공간 확보

## 1. 사용 기준

채팅 요청을 받으면 C/M이 추론 시작 전에 모델 입력 전체를 계산한다. 시스템 지시, 대화 이력, 현재 질문, 근거 본문과 인용 ID를 그대로 유지한다. 최대 출력 토큰을 임의로 낮추지 않는다.

**입력 한도 = 실행 중인 컨텍스트 크기 − 요청한 최대 출력 − 안전 여유**

| 항목 | 값의 출처 | 예시 |
|---|---|---|
| 컨텍스트 크기 | llama-server의 `/props`에서 읽는 `default_generation_settings.n_ctx` | 8,192 |
| 최대 출력 | 호출자가 지정한 `max_tokens` | 생략 시 1,200 |
| 안전 여유 | C/M의 환경 변수 `CM_CONTEXT_MARGIN_TOKENS` | 기본 256, 양의 정수 |
| 입력 한도 | 위 세 값으로 계산 | 6,736 |

[서버 실행 방법](../README.md)에 따라 `-np 1 --metrics --no-slots`로 실행한다. PC나 모델에 맞게 llama-server의 `-c`를 설정한다. 안전 여유를 바꿀 때는 C/M을 시작하기 전에 환경 변수를 지정한다. 입력 한도는 실제 생성할 수 있는 글자 수와 다르다. 단어를 추가하거나 메시지 경계를 바꾸면 전체 토큰 수를 다시 확인한다.

## 2. 미리보기

`POST /v1/context/preview`는 [채팅 요청](PHASE_1_2.md)과 같은 JSON 본문과 인증을 사용한다. 별도 미리보기를 생략해도 모든 채팅 요청에서 검사한다.

```powershell
$headers = @{}
if ($env:CONTEXT_MANAGER_API_KEY) {
    $headers.Authorization = "Bearer $env:CONTEXT_MANAGER_API_KEY"
}
$request = @{
    model = 'local-chat'
    messages = @(@{role='user'; content='한국의 수도는?'})
} | ConvertTo-Json -Depth 5
$params = @{
    Method = 'Post'
    Headers = $headers
    ContentType = 'application/json; charset=utf-8'
    Body = [Text.Encoding]::UTF8.GetBytes($request)
}
$preview = Invoke-RestMethod 'http://127.0.0.1:8091/v1/context/preview' @params
$preview.budget
```

Qwen3 4B 실측 예시

```json
{
  "model": "local-chat",
  "budget": {
    "context_window": 8192,
    "prompt_tokens": 18,
    "reserved_completion_tokens": 1200,
    "safety_margin_tokens": 256,
    "input_limit": 6736,
    "remaining_tokens": 6718,
    "excess_tokens": 0,
    "fits": true
  }
}
```

- 미리보기는 입력이 너무 길어도 계산에 성공하면 HTTP 200과 `fits=false`를 반환한다. 예약이나 생성은 수행하지 않는다.
- `remaining_tokens`는 답변과 여유까지 확보한 뒤 더 넣을 수 있는 입력량이다. 한도와 정확히 일치하면 0이며 `fits=true`다.
- `excess_tokens`는 입력과 최대 출력의 합계에서 최소한 줄여야 할 양이다. 최대 출력과 안전 여유만으로 한도를 넘는 경우에도 초과량을 그대로 표시한다. 표시하는 입력 한도의 최솟값은 0이다.
- 실제 채팅은 한도를 넘으면 HTTP 400 `context_length_exceeded`와 `error.budget`을 반환한다. 클라이언트에서 근거 선택이나 출력량을 조정한 뒤 다시 요청한다. llama.cpp 자체에서 별도로 크기 오류를 반환하면 같은 오류 코드에 계산 내역이 없을 수 있다.
- `/props`, `/apply-template`, `/tokenize`를 사용할 수 없거나 모델 슬롯이 한 개가 아니면 생성하지 않는다. 측정 불가 시 HTTP 503 `context_unavailable`을 반환한다. `/v1/status`의 `available`은 모델 연결과 유휴 상태를 나타내며 특정 입력이 들어갈지는 미리보기로 확인한다.

## 3. 처리 순서

1. 요청 검증과 [단일 요청 제어](PHASE_1_4.md)를 거친다. 미리보기도 동일한 실행 권한을 잠시 사용하므로 사용 중이면 429다.
2. 매번 같은 로컬 모델 서버에서 컨텍스트 크기를 읽고, `/apply-template`에 실제 메시지 배열과 답변 시작 형식을 전달한다. 반환된 문자열에 `/tokenize`를 적용한다. `add_special`과 `parse_special`을 활성화한다.
3. 계산에는 최대 15초를 사용한다. `CM_LLAMA_TIMEOUT_SECONDS`가 이보다 짧으면 해당 값을 적용한다. 측정 실패 시 문자 수로 추정하지 않는다.
4. 생성이 허용되면 원래 메시지와 최대 출력 설정을 그대로 모델에 전달한다. 응답의 `usage`는 실제 생성 결과다. 원문, 템플릿, 토큰 ID와 세션 식별자는 미리보기 응답에 넣지 않는다.

## 4. 검증

```powershell
dotnet test ContextManager.slnx -c Release
pwsh -NoProfile -File ./scripts/Test-Context.ps1
pwsh -NoProfile -File ./scripts/Test-Inference.ps1
```

`Test-Context.ps1`은 Qwen3 4B로 한국어 대화와 합성 근거를 처리하고, 채팅 형식이 포함된 입력 계산과 실제 사용량을 비교한다. 이어서 긴 입력으로 한도에 정확히 맞는 요청과 최대 출력이 1토큰 더 큰 요청을 비교한다. 회사에서 모델을 바꾼 뒤에도 템플릿과 실제 사용량 일치를 재검증한다. 정답에 인용을 포함하는지는 모델 지시 준수에 따라 달라진다.

| 실측 조건 | 입력 계산 / 실제 사용량 | 답변 예약 | 안전 여유 | 결과 |
|---|---|---|---|---|
| 8,192 · 한국어 대화 | 132 / 132 | 1,200 | 256 | 정상 응답 |
| 8,192 · 긴 입력 | 6,105 / 6,105 | 1,831 | 256 | 한도 일치 |
| 8,192 · 같은 입력 | 6,105 / 생성 없음 | 1,832 | 256 | 1토큰 초과 |
| 4,096 · 긴 입력 | 2,534 / 2,534 | 1,434 | 128 | 한도 일치 |
| 4,096 · 초과 입력 | 9,112 / 생성 없음 | 8 | 128 | 5,152토큰 초과 |

## 5. 중간 요약과 저장 설계

이번 단계에서는 세션 내용을 기록하거나 자동으로 줄이지 않는다. 아래는 이후 기능의 설계이며 현재 API에서 받는 요청 필드가 아니다.

- **입력 구분** — 호출자가 시스템 지시와 확정 제약, 현재 질문, 이번 근거를 보호 대상으로 표시하고, 완료된 과거 대화만 순서가 있는 별도 목록으로 제공한다. A/O가 하나의 문자열에 이력과 근거를 함께 보내면 전체를 보호한다.
- **요약 준비** — 보호 대상만으로도 한도를 넘으면 초과량을 반환한다. 공간이 남으면 최신 대화부터 보존한다. 오래된 완료 대화를 순서대로 묶고 각 요약 호출에도 동일한 토큰 검사를 적용한다. 한 요청 안에서 순차 실행하며 외부 대기열을 만들지 않는다.
- **저장 단위** — 인증된 호출자, 프로젝트, 권한 범위, 설비, 빌드, Agent 및 세션을 구분한다. 요약 버전, 원본 시작·끝 대화 번호, 원본 변경 여부, 주제와 미해결 항목을 저장 후보로 둔다. 이전 인용을 새 근거로 취급하지 않는다. 범위를 확인할 수 없으면 요청 간에 공유하지 않는다.
- **복구** — 요약 결과를 임시 상태로 두고 정상 종료, 내용 검증, 최종 입력 재계산이 모두 성공해야 새 버전을 확정한다. 취소, 시간 초과, 출력 중단 시 이전 버전을 유지한다. 보관 기간, 삭제와 접근 정책을 정한 뒤 영속 저장을 활성화한다.
