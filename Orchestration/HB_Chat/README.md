# HB_Chat

Claude Code(지휘자)를 **브라우저 · 데스크톱 창**에서 방 단위로 쓰는 로컬 채팅 앱입니다. 방마다 작업 폴더와 권한 단계를 정해 두고, 승인 · 질문 카드와 곁칸(단계 · 첨부 · 문서 · 터미널 등)으로 작업을 지켜봅니다. [HB_Orchestration](../HB_Orchestration/README.md)의 외부 에이전트 호출도 방 안에서 말풍선으로 보입니다.

## 주요 기능

- **방**: 작업 폴더 · 권한 단계(읽기 · 명령 · 앱) · 모델 · 추론 강도를 방마다. 앱 단계는 Claude 앱과 같은 쓰임으로, 작업 폴더 편집 · 명령을 카드 없이 돌린다(위험한 명령은 CLI가 거절). 설정에서 Codex 방을 만들 작업 폴더를 고르면 Claude 대신 Codex가 지휘자인 방도 만들 수 있다. 방 목록 · 검색 · 휴지통 · Markdown 내보내기.
- **워크트리 방**: 새 방에서 고르면 저장소의 지금 커밋에서 새 브랜치(`hbchat/<방 ID>`)와 워크트리를 만들어 그 안에서 작업한다. 그 워크트리를 쓰는 방을 모두 휴지통에서 지우면 워크트리도 치운다 (커밋 안 한 변경이 있으면 남기고 알린다, 브랜치는 늘 남긴다).
- **총괄 방 · 하위 방**: 큰 일을 나눠 맡긴다. 사용자가 새 방 화면의 "총괄 방으로 시작"이나 곁칸 "하위 방"에서 하위 방을 새로 만들거나 있는 방을 넣고 빼며, 지휘자도 하위 방을 열고(카드에서 작업 폴더 · 모델 · 추론 강도 · 워크트리 · 첫 말을 보고 허용) 넣고 뺀다(매번 카드). 답하는 중인 방과 Codex 방, 권한이 더 높은 방은 넣지 못하고, 빼도 방과 대화는 그대로다. 하위 방이 끝나거나 막혀 보고하면 앱이 총괄 방에 전해 이어서 일하게 하고, 총괄이 하위 방에 보내는 글은 매번 카드로 묻는다. 하위 방의 승인 · 질문은 그 방에서 사용자가 답하고, 권한은 총괄 방보다 높을 수 없으며, 하위 방은 또 방을 열지 못한다. 새 화면에서는 곁칸 현황판에 하위 방의 상태가 모인다. 일하는 순서는 `/lead` 명령(HB_Orchestration `project-files`).
- **승인 · 질문 카드**: 명령 방의 도구 승인(허용 · 거절 · 이 턴 동안 묻지 않기), 지휘자의 객관식 질문, 계획 확인. 외부 에이전트를 부르기 전에 모델 · 추론 강도를 고르는 카드(방 설정).
- **놀이방**: 방 머리 집 단추 → 따로 된 창에서 그 방 작업을 2.5D 집 안 펫 캐릭터로 본다 (모든 방). 도구에 따라 가구로 간다 — 웹 = 컴퓨터, 읽기 = 책장, 고치기 = 작업 책상, 명령 = 터미널 책상, 답 쓰기 = 소파, 쉼 = 돌아다니기 · 침대. 캐릭터는 창 안에서 고름(기본 Claude 까마귀 · Codex 해달, 스티커 폴더 `Pets/`의 내장 펫 6종). 집은 방마다 정해지고 "새 집"으로 바꾼다. Three.js(MIT, `wwwroot/lib/three`) · 가구 Kenney Furniture Kit(CC0, `wwwroot/house/models`).
- **곁칸**: 단계(할 일) · 방 정보 · 외부 실행(여러 답과 지휘자 판정을 나란히 비교) · 첨부 · 문서(작업 폴더의 계획서 · 작업 로그) · 연결(MCP) · 터미널 · 브라우저(명령 방, 지휘자 전용 Chrome 화면 — 지휘자가 화면 크기를 바꿔 좁은 폭도 볼 수 있다).
- **흐르는 답**: 답하는 중에도 표 · 굵은 글씨 · 목록 · 코드를 끝난 답처럼 그리고, 뭉쳐 온 글자를 고르게 풀어 보인다. 차트 · 위젯 · 도표는 답이 끝나면 그린다.
- **그려 보이기**: 답 속 ` ```widget ` · ` ```chart ` · ` ```slides ` · ` ```mermaid ` 코드 블록을 격리된 틀 · Chart.js · 슬라이드 · Mermaid 도표로. 곁칸 문서 탭(계획서 · 작업 로그)은 ` ```mermaid ` · ` ```chart `만 그린다.
- **파일 보여주기**: 지휘자가 파일 · 그림을 대화에 바로 보인다(`file_show`, 한 번에 10개 · 하나 20MB까지). 그림은 말풍선 안에서 눌러 크게, 문서(`.md` · `.txt` · `.log` · `.csv` · `.docx`)는 앞부분을 바로 보이고 펼쳐 읽게(1MB 넘는 글은 빼고, 워드는 글 · 표 · 목록만), 그 밖은 내려받기 단추로. 보낸 때의 사본이 방에 남고, 그림이 아닌 파일은 작업 폴더(워크트리 방은 원래 작업 폴더도) · 그 방 임시 폴더 · 늘 허용 폴더(설정 → 작업) 밖이면 카드로 묻고, `.env` · 키 같은 비밀 파일은 거절한다.
- **말풍선에서 바로**: 말의 원문(Markdown) 복사, 답 속 ` ```cmd ` 한 줄 명령을 ▶로 실행(`!` 명령과 같이 돌고 결과가 지휘자에게 간다), 글 속 파일 경로를 눌러 열기.
- **답 되돌리기**: Claude 방의 마지막 답을 그 앞의 내 말과 함께 대화에서 걷어내고, 그 답이 고친 파일도 답 전으로 돌린다 (대화만 고를 수도 있다). 이어서 여러 번 되돌릴 수 있고, 새 말을 보내기 전까지 되살릴 수 있다. 답이 쓴 내용 그대로인지 확인되지 않는 파일은 건너뛰며, 명령 · 서브에이전트가 바꾼 파일과 링크 · 네트워크 폴더를 거치는 파일은 돌리지 못한다. 걷어낸 말도 되돌리기 전 세션 기록(`~/.claude/projects`)에는 남는다 — 지우는 기능이 아니다.
- **방 안 찾기**: Ctrl+F로 이 방의 대화 전체에서 찾아 그 말로 간다.
- **보내지 못한 말**: 답하는 동안 써 둔 말을 보내기 전에 앱이 꺼지면 남겨 두었다가, 다시 켠 뒤 하나씩 보내거나 지울 수 있게 보인다 (저절로 보내지 않는다).
- **연결**: 방마다 MCP 서버 켜기 · 끄기, 앱에서 MCP 서버 더하기, Unity 프로젝트 연결.
- **저장소 추가** (새 화면, 설정 → 작업): 폴더를 고르면 그 저장소에 HB_Orchestration 규칙 파일(`project-files`)을 복사하고 `.mcp.json` · 훅 등록 · 작업 폴더 등록까지 차례로 한다. 상위 폴더를 고르면 그 아래 git 저장소를 찾아 여러 개를 한 번에 더하고, 규칙 파일 없이 작업 폴더로만 더할 수도 있다. 바뀔 파일을 먼저 보여 주고 확인을 받으며, 이미 있는 파일이 원본과 다르면 덮지 않고 그 저장소만 멈춘다.
- **경로 고르기** (새 화면): 경로를 적는 칸마다 폴더 고르기 창이 있고, 실행 파일 · 워크트리 폴더 등 앱이 쓰는 경로는 설정 → 연결 → 경로에서 보고 바꾼다.
- **Chrome · 다른 세션** (앱 단계 방 스위치, 기본 끔): **Chrome 쓰기**는 `claude --chrome`으로 사용자의 실제 Chrome(Claude in Chrome 확장, 로그인된 상태)을 지휘자가 쓴다 — 설정의 '기본 Chrome 브라우저'(deviceId)가 있으면 그 브라우저를 바로 고른다. **다른 세션과 대화**는 `ListAgents` · `SendMessage`로 이 PC의 다른 Claude 세션(터미널 CLI · 데스크톱 앱 Code 세션)에 말을 보낸다 — 보낼 때마다 카드. 켠 방만 다른 세션의 말을 받고(답하는 중 · 백그라운드 작업이 남은 동안), 그 밖의 방은 `crossSessionInbound: refuse`로 받지 않는다. 받은 말은 '다른 세션(이름)에서 온 말' 줄로 보인다 (사용자 말풍선이 아님). Chrome 쓰기 방도 이 앱 · 대시보드 주소로는 이동하지 않는다(navigate를 앱이 거절).
- **사용량 한도**: Claude · Codex 구독 한도를 사이드바 아래에. 누르면 방마다 쓴 몫(어림)도 보인다.
- **데스크톱 앱** (`HB.Chat.Desktop`, WebView2): 채팅 · 대시보드 · 앱(Claude · ChatGPT · Gemini 웹, 따로 된 로그인)을 한 창에, 트레이 · Windows 알림 · 미니 창 · 전역 단축키 · 바탕화면 펫.

## 실행

**필요한 것**: Windows · .NET 10 SDK · Claude Code(`claude`가 PATH에 있거나 `Chat:ClaudePath`), 데스크톱 앱은 WebView2 런타임.

| 하는 일 | 방법 |
|---|---|
| 웹 앱 | `HB_Chat.bat` — Release로 빌드해 따로 창에서 띄우고 브라우저를 연다 (기본 http://localhost:5290). 이미 떠 있으면 브라우저만 |
| 데스크톱 앱 | `HB_Chat_Desktop.bat` — 채팅 서버 · 대시보드 · 데스크톱 앱을 빌드하고 띄운다. 앱이 띄운 서버는 앱을 끌 때 같이 끈다. 코드를 고친 뒤에는 트레이 메뉴 **다시 빌드하고 켜기**나 `HB_Chat_Desktop.bat --rebuild`(떠 있는 앱을 끄고 빌드한 뒤 다시 켬) — 채팅 안 `!` 명령으로 부르면 서버와 함께 꺼지므로 트레이나 탐색기에서 쓴다. 트레이 메뉴 **새 판 받고 다시 켜기**는 git으로 새 커밋을 받은 뒤(내 PC에서 고친 파일과 겹치면 받지 않고 멈춤) 같은 순서로 빌드하고, MCP 서버 소스가 게시된 것보다 새것이면 publish도 한다 |
| 빌드 · 시험 | `dotnet build HB_Chat.slnx` · `dotnet test HB_Chat.slnx` |
| 화면 (React) | **Node.js 24가 있어야 한다.** 두 배치 파일이 앱을 빌드할 때 같이 빌드한다 (따로 할 때는 `src/HB.Chat.Web/build.cmd`). 빌드가 실패하면 10초 알린 뒤 앞서 만든 화면으로 켜지고, 만든 적이 없으면 까닭을 보이고 멈춘다. C# 형식을 바꾸면 `HB_WRITE_TS=1`로 `ReactTypes` 시험을 돌려 `api-types.ts`를 다시 만든다 |

설정 파일은 켤 때 한 번만 읽습니다 — 바꾸면 앱을 다시 켭니다. 설정 화면에서 바꾼 것은 바로 쓰입니다.

## 설정 (`src/HB.Chat/appsettings.json`)

이 PC에만 쓸 값은 같은 폴더의 `appsettings.local.json`(git 제외)에 둡니다. `ClaudePath` · `CodexPath` · `UnityCliPath` · `AgyPath` · `AgyRelayDir` · `WorktreeRoot`는 비워 두면 설정 화면(연결 → 경로)에서 고를 수 있고, 여기 적으면 이 값이 먼저라 화면에서는 못 바꿉니다.

| 키 | 기본값 | 뜻 |
|---|---|---|
| `Urls` | `http://localhost:5290` | 듣는 주소 (로컬만) |
| `AllowedHosts` | `localhost;127.0.0.1;[::1]` | 받는 Host |
| `Chat:ClaudePath` | (비움 = PATH의 `claude`) | Claude Code 실행 파일 |
| `Chat:DataDir` | (비움 = `%LOCALAPPDATA%\HB_Chat`) | 방 · 첨부 · 기록 폴더 |
| `Chat:ClaudeProjectsDir` | (비움 = `~/.claude/projects`) | 세션 기록을 읽는 곳 |
| `Chat:Workspaces` | — | 방에서 고를 작업 폴더 (`이름: 경로`). 설정 화면에서도 더함 |
| `Chat:Models` · `Chat:DefaultModel` | `fable` · `opus` · `sonnet` · `haiku` / `opus` | 고를 수 있는 모델 |
| `Chat:SubagentEffort` | `medium` | 방 서브에이전트의 추론 강도 (정의에 강도가 없는 것만). 비우면 방 강도를 그대로 따른다 |
| `Chat:AutoCompactWindow` | `283000` | Claude 방의 자동 압축 창(토큰, `claude --autocompact`). 실제 압축은 약 3.3만 아래(약 25만)에서 걸린다. `0`이면 CLI 기본값, 그 밖은 100000 이상 |
| `Chat:McpServer` | `hb-orchestration` | 외부 에이전트 말풍선 · 모델 선택 카드에 쓰는 MCP 서버 이름 |
| `Chat:DashboardUrl` | `http://localhost:5280` | 대시보드 주소 (데스크톱 앱 탭 · 링크) |
| `Chat:StickerSettingsDir` | 대시보드 폴더 | 스티커 설정을 읽을 곳 (상대 경로 = 앱 폴더 기준) |
| `Chat:CodexPath` · `Chat:CodexHome` | (비움 = npm 전역 설치 → PATH / `CODEX_HOME` → `~/.codex`) | Codex 실행 파일 · 홈 폴더 (Codex 방) |
| `Chat:UnityCliPath` | (비움 = `%LOCALAPPDATA%\Unity\bin\unity.exe` → PATH) | Unity CLI 실행 파일 |
| `Chat:AgyPath` | (비움 = `%LOCALAPPDATA%\agy\bin\agy.exe` → PATH) | agy 실행 파일 (절대 경로) |
| `Chat:AgyRelayDir` | (비움 = `C:\agy_relay`, 시스템 드라이브) | agy에게 줄 파일을 두는 중계 폴더. 사용자 프로필 · 작업 폴더 · 워크트리 폴더 · 데이터 폴더 밖이어야 한다 |
| `Chat:WorktreeRoot` | (비움 = `%USERPROFILE%\HB_Worktrees`) | 워크트리 방 폴더를 만들 곳 |

## 데이터 폴더 (`%LOCALAPPDATA%\HB_Chat\`)

| 경로 | 내용 |
|---|---|
| `rooms.json` · `profiles.json` + `profiles/` · `workspaces.json` | 방 목록 · 프로필(그림) · 작업 폴더 |
| `rooms.json.prev` | 방 목록의 바로 앞 저장본. `rooms.json`이 깨지거나 없으면 켤 때 이것으로 되살림 |
| `rooms.json.broken-<시각>` | 되살릴 때 옮겨 둔 깨진 방 목록. 이 파일이 있는 동안은 주인 없는 파일을 자동으로 지우지 않음 (확인한 뒤 치우고 다시 켬) |
| `attachments/` · `room-memo/` · `room-edits/` · `diff-comments/` | 방별 첨부 · 방 메모 · 고친 파일 기록 · 변경 탭 코멘트 |
| `room-undo/` | 방별 되돌리기 자료 — 턴마다 고친 파일의 지문, 되살릴 때 쓸 파일 사본, `kept/`에는 제자리에 놓지 못해 남긴 내용 (백업 zip에는 안 담김) |
| `room-queue/` | 방별로 기다리는 말 (앱이 꺼져도 남음) |
| `codex-chat/` | Codex 방의 대화 기록 |
| `approvals.jsonl` · `work-approvals/` | 승인 기록 · 작업 모드(`work_main`) 승인 |
| `app-writes.json` · `codex.json` · `unity-projects.json` · `mcp-servers.json` · `snippets.json` · `paths.json` | 설정 화면에서 정한 것 — 폴더 밖 쓰기 · Codex 방 작업 폴더 · Unity 프로젝트 · 앱에서 더한 MCP 서버 · 지시 상용구 · 실행 파일과 폴더 경로 |
| `cli.json` · `limits.json` · `limit-alerts.json` | 확인한 claude 판 · 구독 한도 · 이미 보낸 한도 알림 |
| `agy.json` · `agy-*` | agy 켜기 · 격리 확인 · 샌드박스 설정 · 끝난 실행 보관(`agy-runs/`) |
| `mcp-room-*.json` 등 `mcp-*.json` | 실행 때 만드는 MCP 설정 (실행 토큰이 들어 있음, 다시 만들어짐) |
| `browser/` · `browser-shots/` | 지휘자 브라우저 프로필 · 스크린샷 |
| `shown-files/` | 지휘자가 보여 준 파일의 사본. 방마다 500MB를 넘으면 오래된 것부터 지움 (백업 zip에는 안 담김) |
| `worktrees/` | 워크트리 방 상태(`state.json`). 워크트리 폴더 자체는 `Chat:WorktreeRoot`(또는 화면에서 고른 곳)에 있음 |
| `webview2/` · `webapps/` · `desktop.json` · `desktop-*.json` | 데스크톱 앱 캐시 · 앱 탭의 웹 로그인 · 앱 설정 · 창과 펫 상태 |
| `toast-images/` | Windows 알림에 쓰는 그림 (다시 만들어짐) |
| `logs/` | 데스크톱 앱이 띄운 서버 로그 |

Claude 방의 대화 내용 자체는 Claude Code의 세션 기록(`~/.claude/projects`)을 읽어 보여 줍니다.

## 보안 전제

- **로컬 전용입니다.** 로그인이 없고, 명령 방은 PC에서 명령을 실행합니다. 주소를 밖으로 열지 마세요 (포트 포워딩 · 공개 터널 X).
- 쓰기 요청은 같은 출처만 받고(antiforgery 포함), Host는 `AllowedHosts`만.
- 답 속 Markdown은 원시 HTML · 위험한 링크 · 속성을 지우고 그립니다. 위젯은 격리된 틀에서, 스크립트는 사용자가 "실행"을 눌러야 돕니다.

## 폴더 구조

```
HB_Chat/
├─ HB_Chat.slnx · HB_Chat.bat · HB_Chat_Desktop.bat
├─ src/
│  ├─ HB.Chat/            웹 앱 서버 (Razor Pages 처리기 · SSE)
│  ├─ HB.Chat.Web/        화면 (React + TypeScript)
│  └─ HB.Chat.Desktop/    데스크톱 앱 (WinForms + WebView2)
└─ tests/                 HB.Chat.Tests · HB.Chat.Desktop.Tests (화면 시험은 실제 Chrome/Edge, 없으면 건너뜀)
```
