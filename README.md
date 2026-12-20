# ContextManager (C/M)

**ContextManager는 모든 AI 프로그램이 로컬 LLM에 접속하는 공통 창구입니다.** 일반 채팅, 문서 분석, 개발 도구는 A/O와 EquipmentRAG가 없어도 같은 API로 C/M을 직접 호출할 수 있도록 설계합니다.

**Phase 1-3 · llama.cpp 기본 연결**

ASP.NET Core와 .NET 10 기반 서버가 로컬 llama.cpp에 비스트리밍 채팅 요청을 전달합니다. 호출 프로그램은 `local-chat`을 사용하고, PC마다 실제 GGUF 모델을 선택합니다. 한 답변을 생성하는 동안 추가 요청은 대기 없이 HTTP 429로 거절합니다.

## 빠른 시작

먼저 별도 터미널에서 llama.cpp의 `llama-server`를 실행합니다. 경로는 보유한 GGUF 파일에 맞게 수정합니다.

```powershell
llama-server -m "D:\Models\Qwen3-4B-Q4_K_M.gguf" -a local-chat --host 127.0.0.1 --port 18081 -np 1 -c 8192 --reasoning off --no-ui --offline
```

.NET 10 SDK로 저장소 루트에서 다음 명령을 실행합니다.

```powershell
dotnet run --project src/ContextManager.Api
```

[서버 상태](http://127.0.0.1:8091/health)가 `ok`이고 [모델 상태](http://127.0.0.1:8091/ready)가 `ready`이면 `http://127.0.0.1:8091/v1/chat/completions`로 요청할 수 있습니다.

[Phase 1-3 실행 및 검증 안내](docs/PHASE_1_3.md)에서 모델 설정, 인증, 한국어 테스트와 오류 처리를 확인할 수 있습니다. [Phase 1-2 문서](docs/PHASE_1_2.md)는 모델 연결 전 API 서버에 대한 기록입니다.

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
