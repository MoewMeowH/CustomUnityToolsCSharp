# HB_Orchestration

Claude Code를 지휘자로 두고 다른 AI를 함께 쓰는 개인용 도구 모음. MCP 서버 · 대시보드와 채팅 앱이 들어 있다.

## 저장소의 의의
AI 에 익숙해지고 익숙해지는 김에 평소 필요하다 느꼈던 툴이나 만들까? 가 점점 커져버림
오케스트레이션을 구축하면서 방향과 위험사항, 사용 사례등을 내가 정리하고 그에 대한 생성을 오케스트레이션이 함

| 폴더 | 종류 | 한 줄 요약 | 쓰는 곳 |
|---|---|---|---|
| [`Orchestration/HB_Orchestration/`](Orchestration/HB_Orchestration/README.md) | MCP 서버 + 대시보드 | Claude Code를 지휘자로 두고 GPT · Gemini를 구독 CLI(Codex · Antigravity)로, 모드 단위로 호출 (리뷰 · 설계 검토 · 조사) | Claude Code (Unity 프로젝트에서 실행) |
| [`Orchestration/HB_Chat/`](Orchestration/HB_Chat/README.md) | 웹 채팅 앱 + 데스크톱 앱 | Claude Code를 브라우저 · 데스크톱 창에서 방 단위로 쓰는 채팅 화면 (승인 카드 · 곁칸 · 워크트리 방) | 로컬 PC |

이 저장소에 있던 Unity용 도구는 자리를 옮겼습니다.

- `HB_Lint` → [HB_Lint](https://github.com/MoewMeowH/HB_Lint)
- `EString` · `UnityTestFrameWorkChecker` → [CustomUnityTools](https://github.com/MoewMeowH/CustomUnityTools)

## 구조

```
├─ .gitignore
├─ Orchestration/
│  ├─ HB_Orchestration/          ← 솔루션 · 배치 (자세한 설명은 이 폴더의 README · manual/)
│  │  ├─ src/ · tests/           ← MCP 서버 · 대시보드 · 공용 코드, xunit 테스트
│  │  ├─ project-files/          ← Unity 프로젝트에 복사하는 CLAUDE.md · .claude/(명령 · 훅 · 서브에이전트) 원본
│  │  ├─ manual/                 ← 설명서
│  │  └─ tools/                  ← project-files 동기화 · 골든 회차 스크립트
│  ├─ HB_Chat/                   ← 채팅 앱 · 데스크톱 앱 (src/ · tests/)
│  └─ Publish_Output/            ← publish 결과 (git 제외)
```

## 빌드 환경

| 프로젝트 | 대상 | 필요한 것 |
|---|---|---|
| HB_Orchestration | `net10.0` | .NET 10 SDK (없으면 `Directory.Build.props`에서 `net9.0`으로 변경) |

```powershell
# 오케스트레이션은 배치 메뉴로 (publish · 대시보드)
Orchestration/HB_Orchestration/HB_Orchestration.bat
```

Rider에서는 각 폴더의 솔루션을 따로 엽니다.

- `Orchestration/HB_Orchestration/HB_Orchestration.slnx`
- `Orchestration/HB_Chat/HB_Chat.slnx`

## Git 정책 (`.gitignore`)

```
.idea/  .vs/  *.user  *.suo  obj/          ← IDE 설정 · 빌드 중간 산출물
**/bin/**                                   ← 빌드 산출물
Orchestration/Publish_Output/               ← publish 결과
.claude/push_guard.local.txt  Orchestration/HB_Orchestration/tools/sync-targets.local.txt   ← 이 PC의 개인 값 · 경로
```

- 그 밖에 작업 중 생기는 로컬 폴더(리뷰 임시 사본 등)도 `.gitignore`로 뺍니다. 자세한 목록은 `.gitignore`를 봅니다.

- Orchestration은 빌드 산출물을 커밋하지 않습니다. `Publish_Output/`은 배치가 매번 다시 만듭니다.
- 오케스트레이션은 API 키를 쓰지 않습니다 — 외부 에이전트는 로그인한 구독 CLI로 부릅니다 ([에이전트 설정](Orchestration/HB_Orchestration/manual/agents.md)). 다른 키가 생겨도 파일에는 넣지 않습니다.