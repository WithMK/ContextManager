# ContextManager (C/M)

**ContextManager는 모든 AI 프로그램이 로컬 LLM에 접속하는 공통 창구입니다.** 일반 채팅, 문서 분석, 개발 도구는 A/O와 EquipmentRAG가 없어도 같은 API로 C/M을 직접 호출할 수 있도록 설계합니다.

**Phase 2-1 · 컨텍스트 관리 정책과 데이터 구조**

[`POST /v2/context/plan`](docs/PHASE_2_1.md)은 모델의 실제 토큰 수를 바탕으로 원문 처리, 대화 요약, 작업 분할, 두 방법의 병행 또는 차단을 제안합니다. [요청 예시](design/phase2/example.json)처럼 완료된 대화와 독립 작업을 명시합니다. 이 단계는 계획만 반환합니다. 대화 저장, 자동 요약과 분할 실행은 후속 단계입니다.

ASP.NET Core와 .NET 10 기반 서버가 로컬 llama.cpp를 호출합니다. 프로그램은 `local-chat`으로 요청하고 완성된 응답을 한 번에 받습니다. 매번 모델의 채팅 형식까지 포함해 입력을 계산하고, 요청한 최대 답변과 안전 여유를 합쳐 컨텍스트에 들어갈 때만 생성합니다. 한 번에 한 건을 처리하고 추가 요청에는 HTTP 429를 반환합니다.

## 회사용 설치

[Windows 서비스 설치와 장애 복구](docs/PHASE_1_6.md)에서 배포 파일 검증, 설정 생성, 서비스 등록과 제거 방법을 확인하세요. C/M이 llama.cpp를 직접 관리하거나 별도로 운영하는 모델 서버에 연결할 수 있습니다. C/M은 루프백에서만 수신합니다. 다른 PC의 브라우저는 회사 포털을 거쳐 접속하도록 구성합니다.

## 개발용 빠른 시작

먼저 별도 터미널에서 llama.cpp의 `llama-server`를 실행합니다. 경로는 보유한 GGUF 파일에 맞게 수정합니다.

```powershell
llama-server -m "D:\Models\Qwen3-4B-Q4_K_M.gguf" -a local-chat --host 127.0.0.1 --port 18081 -np 1 -c 8192 --reasoning off --no-ui --no-slots --metrics --offline
```

.NET 10 SDK로 저장소 루트에서 다음 명령을 실행합니다.

```powershell
dotnet run --project src/ContextManager.Api
```

[추론 상태](http://127.0.0.1:8091/v1/status)가 `available`이면 `http://127.0.0.1:8091/v1/chat/completions`로 요청할 수 있습니다. 이전 버전에서 업그레이드할 때 llama-server에 `--metrics`를 추가하세요. 지표를 확인할 수 없으면 C/M이 새 추론을 차단합니다.

기존 `messages` 요청은 `POST /v1/context/preview`로 보내면 생성 없이 입력 한도와 초과량을 확인할 수 있습니다. 기존 채팅 API는 메시지 내부에서 과거 대화나 근거를 추측해 잘라내지 않습니다.

[Phase 1-5 토큰 계산 및 검증](docs/PHASE_1_5.md) · [상태·취소·복구](docs/PHASE_1_4.md) · [모델 설정](docs/PHASE_1_3.md) · [채팅 요청 형식](docs/PHASE_1_2.md)

## 목표 구조

```mermaid
flowchart LR
    App["일반 채팅 · 개발 도구"] --> CM["ContextManager"]
    AO["Agent Orchestra"] -->|답변 생성| CM
    AO -->|근거 검색| RAG["EquipmentRAG"]
    RAG -->|자체 UI의 답변 생성| CM
    CM --> LLM["로컬 LLM 서버"]
```

모델을 바꾸거나 PC별로 컨텍스트 한도를 조정할 때 C/M에서 관리합니다. 호출한 프로그램은 현재 목적과 필요한 근거를 전달하고, C/M은 답변 공간을 확보한 뒤 모델을 호출합니다.

## 역할 분담

| 구성 요소 | 담당하는 질문 |
|---|---|
| ContextManager (C/M) | 어떤 모델을 호출하고, 무엇을 보존하며, 이전 대화를 얼마나 줄여야 하는가? |
| [Agent Orchestra (A/O)](https://github.com/WithMK/Hermes_equip) | 어떤 프로젝트에서 무엇을 해야 하며, 결과를 채택해도 되는가? |
| [EquipmentRAG](https://github.com/WithMK/EquipmentRAG) | 허용된 코드와 문서에서 어떤 근거를 찾을 수 있는가? |

**[Phase 0 설계서 읽기](docs/PHASE_0.md)** · 단독 사용과 연동 흐름, 토큰 예산, 세션 분리, API 예시와 검증 기준을 정리했습니다.

**[Phase 1-1 회사용 운영 설계](docs/PHASE_1_1.md)** · 웹에서 한두 명이 접속하고 한 번에 한 건만 추론하는 환경을 기준으로 합니다.

집과 회사에서 같은 소스를 사용합니다. 각 PC의 대화, 요약, 로그, 인증 정보, 모델 및 실제 설정은 저장소 밖에 둡니다.
