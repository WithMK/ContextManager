# ContextManager (C/M)

**ContextManager는 모든 AI 프로그램이 로컬 LLM에 접속하는 공통 창구입니다.** 일반 채팅, 문서 분석, 개발 도구는 A/O와 EquipmentRAG가 없어도 같은 API로 C/M을 직접 호출할 수 있도록 설계합니다.

**Phase 1-1 · C#과 .NET 10 기반 서버 구조 확정**

회사에서는 ASP.NET Core와 Kestrel로 독립 서버를 운영합니다. 한 번에 한 건의 추론만 허용하고 추가 요청은 즉시 거절하는 설계입니다. 서버 구현은 Phase 1-2부터 진행합니다.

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
