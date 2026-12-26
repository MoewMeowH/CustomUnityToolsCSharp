# 프로젝트에 연결하기 (규칙 · 명령 · 훅 · Unity CLI)

[← README](../README.md)

## Unity 프로젝트 쪽

> **`project-files/`가 원본입니다.**
> - Unity 프로젝트의 `CLAUDE.md` · `AGENTS.md`와 `.claude/`의 `commands` · `scripts` · `agents` · `mistakes`는 복사본으로 둡니다.
> - `CLAUDE.md`(Claude Code용)와 `AGENTS.md`(Codex용)는 `RULES.src.md` 하나에서 만듭니다. 원본을 고친 뒤 `python -I tools/build_rules.py`를 돌립니다.
> - `REVIEW_GUIDELINES.md`는 처음에만 복사하고, 그 뒤로는 프로젝트 것입니다.
> - 규칙을 고칠 때는 원본을 고친 뒤 아래 스크립트로 복사합니다. Unity 쪽에서 직접 고치면 두 벌이 갈라집니다.
> - 줄바꿈은 LF입니다 (`.gitattributes`로 고정).

### 처음 설치

**화면으로**: HB_Chat 새 화면의 설정 → 작업 → **저장소 추가**에서 폴더를 고르면 아래 1~3단계와 작업 폴더 등록을 차례로 합니다. 여러 개를 한 번에 찾을 때는 git 저장소만 찾고, git 저장소가 아닌 폴더는 하나씩 고릅니다.

- 바뀔 파일을 먼저 보여 주고 확인을 받습니다. 대상은 `tools\sync-targets.local.txt`에도 적혀 `-All`로 함께 비교됩니다.
- 이미 있는 파일이 원본과 다르면(`다름`) 아무것도 복사하지 않고 그 저장소만 멈춥니다. 훅 등록은 스크립트 복사가 끝난 뒤에만 합니다.
- `.mcp.json` · `.claude/settings.json`이 이미 있으면 덮지 않고 빠진 것만 알립니다. 빠진 훅 · 허용 줄은 체크하면 `add_hooks.py`로 더합니다 (백업을 남김).
- 4단계(`.gitignore`)는 빠진 줄을 알리기만 하고, 5 · 6단계는 직접 합니다.

**손으로**: 폴더째 붙여넣지 않습니다.

1. 스크립트 `-Apply`로 규칙서 · 명령을 복사합니다 ([아래](#동기화-스크립트-sync-projectfilesps1)).
2. `project-files/.mcp.example.json`을 Unity 프로젝트 루트에 **`.mcp.json`으로** 복사하고, `<publish 폴더>`를 실제 publish 폴더로 고칩니다.
3. `project-files/.claude/settings.example.json`을 `.claude/settings.json`으로 복사합니다. 이미 있으면 `python -I tools\add_hooks.py <프로젝트>`로 훅 등록 · 허용 줄을 맞춥니다.
4. Unity 프로젝트 `.gitignore`에 다음을 넣습니다.
   - 기기별 절대 경로 · 개인 값: `.mcp.json` · `.claude/push_guard.local.txt` · `.claude/share_guard.local.txt`
   - 서브에이전트 입력 사본 · 리뷰 임시 사본 · 사내 시안: `subagent_in/` · `review_tmp/` · `docs/image/`
5. `.claude/push_guard.local.txt`를 만들고, 공개되면 안 되는 개인 값(이메일 · 로컬 사용자 경로 등)을 한 줄에 정규식 하나로 넣습니다. H2 훅이 씁니다. 외부 에이전트에게 가는 글에서만 막을 이름(사내 이름 등)은 `.claude/share_guard.local.txt`에 넣습니다. 파일이 없으면 내장 패턴만 검사합니다.
6. 두 검사가 통과하는지 봅니다. 훅은 새 세션부터 걸립니다.
   ```powershell
   python -I .claude/scripts/check_agents.py   # 훅 등록
   python -I .claude/scripts/test_hooks.py     # 훅 동작
   ```

설정 템플릿은 실제 설정과 이름이 다르다(`*.example.json`). 폴더째 붙여넣어도 Unity 쪽 `.mcp.json` · `.claude/settings.json`이 덮이지 않게 하기 위해서입니다 (덮이면 `<publish 폴더>` 자리표시 때문에 MCP 연결이 끊깁니다).

### 동기화 스크립트 (`Sync-ProjectFiles.ps1`)

```powershell
# 비교만 (기본)
powershell -ExecutionPolicy Bypass -File tools\Sync-ProjectFiles.ps1 -UnityProject F:\MyGame

# 복사 + 해시 확인
powershell -ExecutionPolicy Bypass -File tools\Sync-ProjectFiles.ps1 -UnityProject F:\MyGame -Apply

# 모든 대상 비교만 (대상 목록은 tools\sync-targets.local.txt)
powershell -ExecutionPolicy Bypass -File tools\Sync-ProjectFiles.ps1 -All

# 비교 결과를 확인한 뒤 모든 대상을 한 번에 맞춤 (대상에서 직접 고친 '다름'이 있는 곳은 멈춤 — 버려도 되면 -Force)
powershell -ExecutionPolicy Bypass -File tools\Sync-ProjectFiles.ps1 -All -Apply

# 파일이 모두 맞은 뒤 훅 등록 · 허용 줄을 맞춤 (settings.json, 백업을 남김)
python -I tools\add_hooks.py -All

# 스크립트 시험 (임시 폴더만)
powershell -ExecutionPolicy Bypass -File tools\Test-SyncProjectFiles.ps1
python -I tools\test_add_hooks.py
```

| 종료 코드 | 뜻 |
|---|---|
| 0 | 모두 같음 |
| 1 | 다른 것이 있음 |
| 2 | 실행 오류 |

`-All`의 종료 코드는 대상 중 가장 나쁜 값입니다.

`tools\sync-targets.local.txt`는 `sync-targets.example.txt`를 복사해 이 PC 경로로 고친 파일입니다 (git 제외).

**동기화 대상**

- `CLAUDE.md`, `AGENTS.md`, `.claude/`의 `commands/*.md` · `scripts/*.py` · `agents/*.md` · `mistakes/*.md`. 바이트가 같아야 합니다.
- 비교 전에 원본 `.claude/agents/*.md`를 `check_agents.py`로 검사합니다 (tools 허용 목록 · bypass 계열 permissionMode 금지). 실패하면 아무것도 하지 않고 종료 코드 2.

**`-Apply`**

원본과 다른 파일은 원본 git 이력과 견주어 가릅니다 (줄 끝 차이는 보지 않음).

| 상태 | 뜻 | `-Apply` |
|---|---|---|
| `옛 판` | 이력의 어느 판과 같음 = 프로젝트에서 고치지 않음 | 새 판으로 바꿈 (이력에 있으므로 백업 없이) |
| `다름` | 이력에 없음 = 프로젝트에서 직접 고쳤을 수 있음 | **아무것도 복사하지 않고 멈춤** |
| `원본에서 지움` | Unity에만 있고 이력의 판과 같음 | 지움 |
| `원본에서 지움-아직 씀` | 위와 같지만 대상 설정에 훅으로 등록됐거나 대상에만 있는 스크립트가 불러 씀 | 그대로 둠. 설정을 맞춘 뒤 다시 하면 지움 |

- `다름`이면 그 내용을 원본에 먼저 합칩니다. 버려도 되면 `-Force`로 덮습니다. 덮기 전 파일은 `<Unity>/review_tmp/sync-backup/<시각>/`에 백업됩니다.
- git이 없거나 원본이 저장소가 아니면 가르지 못해 모두 `다름`으로 봅니다.

**`-All`**

- 기본은 비교만 합니다. 비교 결과를 확인한 뒤 `-All -Apply`로 모든 대상을 한 번에 맞출 수 있습니다 — 한 대상이 멈추거나 실패해도 다음 대상으로 갑니다.
- **원본을 바꾸는 커밋마다 `-All`로 모든 대상을 비교**해 뒤처진 곳을 보고합니다.
  - 까닭: 비교를 빼먹으면 옛 훅이 그대로 돕니다.
- 요약은 "맞출 것"과 별도로 설정(빠진 훅 · 남은 훅 · 바뀐 훅 · 빠진 허용 줄)과 참고(프로젝트 지침 · 대상에만 있는 파일)도 이름으로 보여 줍니다 (종료 코드에는 넣지 않음).
- 끝에 다음에 돌릴 명령을 하나 보여 줍니다. 파일이 모두 맞은 뒤에만 설정 명령이 나옵니다 — 스크립트가 없는데 훅을 먼저 등록하면 모든 도구 호출이 막히기 때문입니다.

**`REVIEW_GUIDELINES.md` — 없으면 만듦**

프로젝트마다 고쳐 쓰는 지침이라 덮지 않습니다.

| 대상 상태 | 동작 |
|---|---|
| 없음 | 원본(기본 지침)을 복사 |
| 있고 원본과 다름 | `프로젝트 지침`으로 보여 주기만 (멈추지 않고 `-Force`로도 덮지 않음) |
| 원본 git 이력의 옛 판과 같음 (프로젝트에서 고치지 않음) | `기본 지침 옛 판`으로 맞출 대상. `-Apply`가 갱신 |

프로젝트 전용 규칙은 그 프로젝트의 `PROJECT.md`에, 지휘자 실수 목록은 `MISTAKES.md`에 둡니다. 공통 `CLAUDE.md` 끝의 `@PROJECT.md` · `@MISTAKES.md`가 불러오고, 파일이 없으면 오류 없이 건너뜁니다. Sync는 두 파일이 없을 때만 빈 틀을 만들고, 있으면 덮지 않습니다.

게임 프로젝트면 `project-files/PROJECT_DIRECTION.md` 틀을 프로젝트 루트에 복사해 게임 방향성 요약을 짧게 씁니다. 공통 `CLAUDE.md` 끝의 `@PROJECT_DIRECTION.md`가 매 세션 불러오고, 파일이 없으면 건너뜁니다. 상세 문서는 `docs/direction/`에 두고 요약의 목록에 "언제 읽나"를 적으면 관련 작업일 때만 엽니다. Sync는 이 파일을 만들지 않습니다 (게임이 아닌 저장소에는 필요 없음).

**확인만 하는 파일** (만들거나 덮지 않음, 종료 코드와 무관)

- `.claude/settings.json`: `settings.example.json`과 훅 등록 · 허용 줄을 비교해 다른 것의 이름을 보여 줍니다. 맞추는 것은 `add_hooks.py`입니다.
  - 견본에 있는데 없는 훅 등록 · 허용 줄은 더하고, 견본에 없는데 남아 있는 원본 스크립트의 훅 등록은 뺍니다.
  - 대상에만 있는 훅 · 허용 줄은 건드리지 않습니다. 스크립트가 아직 없는 대상은 건너뜁니다.
- `.mcp.json`: 기기마다 경로가 달라 해시는 비교하지 않습니다. 없거나 `<publish 폴더>`가 남아 있으면 `[할 일]`로 알립니다.
- Unity 쪽에 템플릿 이름 파일이 있으면 `Unity에 템플릿 사본`으로 보여 줍니다 (지워도 됩니다).

**이스케이프 잔재 경고** (종료 코드와 무관)

줄 맨 앞 `\---`, `\_`, `\[`, `1\.` 같은 이스케이프 잔재가 보이면 경고만 합니다. 규칙서에 이런 이스케이프가 섞이면 지침 불러오기가 깨질 수 있습니다 (예: `@REVIEW\_GUIDELINES.md`).

### 복사되는 파일

**규칙서**

| 파일 | 내용 |
|---|---|
| `CLAUDE.md` | Claude Code가 세션마다 읽는 규칙: 언제 외부 에이전트를 부르고, 무엇을 보내고, 어떻게 기록하나 |
| `AGENTS.md` | 같은 규칙의 Codex용. 둘 다 `RULES.src.md`에서 만듭니다 |
| `REVIEW_GUIDELINES.md` | 새 프로젝트용 기본 리뷰 기준 (Unity). 복사된 뒤에는 그 프로젝트가 고쳐 씁니다. 서버가 프로젝트 루트에서 찾아 외부 리뷰어에게 붙입니다 |

**명령 (`.claude/commands/`)**

| 파일 | 부르는 법 | 하는 일 |
|---|---|---|
| `self-review.md` | `/self-review [sub] [perf\|security\|direction\|trace]` | 지휘자와 검토형 리뷰어가 따로 봅니다. 기본은 Codex(`sub_main`), `sub`를 붙이면 서브에이전트 |
| `cross-review.md` | `/cross-review [main\|high]` | 외부 리뷰 `review_main`까지 (high는 `second=true`). 먼저 서브에이전트 리뷰를 받아 `ownReview`로 넣습니다 |
| `mode.md` | `/mode <모드> <요청>` | 설계 · 조사 · 크래시 · 성능 등 그 밖의 모드 |
| `preflight.md` | `/preflight <요청> [첨부]` | 큰 작업의 실행 전 점검. 단계마다 멈추고 `docs/preflight/`에 남깁니다 |
| `work-order.md` | `/work-order [agent\|human] <요청> [첨부]` | 작업 지시서를 만듭니다. 코드는 고치지 않습니다 |
| `lead.md` | `/lead <나눌 큰 일>` | 큰 일을 HB_Chat 하위 방 여러 개로 나눠 맡기고 합치는 순서. HB_Chat 방에서만 씁니다 |
| `unity-test.md` | `/unity-test [EditMode\|PlayMode] [필터]` | Unity CLI로 관련 테스트를 돌립니다 |
| `image-prep.md` | `/image-prep <제목> <xlsx...>` | 기획서 이미지를 골라 줄여 `images`로 보낼 준비를 합니다 |
| `record-rules.md` | `/record-rules` | 계획서 · 작업 로그 · 실수 목록을 쓰는 규칙 |
| `mode-steps.md` · `review-direction.md` · `review-trace.md` · `subagent-rules.md` | (목록에 안 보임) | 위 명령이 필요할 때만 읽는 절차 |

- 리뷰는 자동으로 돌지 않습니다. CLAUDE.md의 조건에 걸리면 지휘자가 무엇을 돌릴지 묻습니다.
- 리뷰 판정은 `record_verdicts`로 남깁니다 ([modes.md](modes.md#record_verdicts--지적마다-판정-기록)).

**훅 (`.claude/settings.json`에 등록)**

규칙을 글로만 두지 않고 도구를 쓰는 순간 검사합니다. 막을 때는 까닭과 고칠 방법을 돌려줍니다. 이 표는 `settings.example.json`의 등록과 같아야 하고, 어긋나면 `tools/test_manual_hooks.py`가 실패합니다.

| 때 | 도구 | 스크립트 | 보는 것 | 걸리면 |
|---|---|---|---|---|
| `PreToolUse` | `Bash` · `PowerShell` | `cleanup_guard.py` (H1) | 다른 명령과 묶었거나 절대 경로가 아닌 폴더 삭제 | 막음 |
| `PreToolUse` | `Bash` · `PowerShell` | `push_guard.py` (H2) | 비밀 값 · 개인 값 · 임시 폴더가 든 push, 단독이 아닌 push, 시험이 통과로 끝나지 않은 커밋 | 막음 |
| `PreToolUse` | `Bash` · `PowerShell` | `habit_guard.py` (H7) | 백슬래시가 바뀌어 들어가는 코드, 하위 폴더로 `cd`, 사용자용 앱 실행, Sync `-Force` | 막음 |
| `PreToolUse` | `Bash` · `PowerShell` | `text_guard.py` (H9) | 보이지 않는 줄바꿈 · BOM 글자 | 막음 |
| `PreToolUse` | `mcp__hb-orchestration__run_mode` | `run_mode_guard.py` (H3 · H4) | 계획서 없는 외부 리뷰, 원문이 아닌 `ownReview`, 밖으로 나가는 글의 개인 값 | 막음 |
| `PreToolUse` | `Agent` · `Task` · `SendMessage` | `subagent_input_guard.py` (H6) | 서브에이전트 입력 폴더에 섞인 `CLAUDE.md` · `.claude` · 폴더 링크 | 막음 |
| `PreToolUse` | `Write` · `Edit` · `MultiEdit` · `NotebookEdit` | `plan_ref_guard.py` (H8) | git에 올라가는 파일이 git 밖 계획서 · 작업 로그를 가리킴 | 막음 |
| `PreToolUse` | `Write` · `Edit` · `MultiEdit` · `NotebookEdit` | `text_guard.py` (H9) | 보이지 않는 줄바꿈 · BOM 글자 | 막음 |
| `PostToolUse` · `PostToolUseFailure` | `Bash` · `PowerShell` | `commit_gate.py` (H14) | 방금 만든 커밋의 시험을 뒤에서 돌림 | 실패를 알림 |
| `PostToolUse` · `PostToolUseFailure` | `Bash` · `PowerShell` | `commit_notice.py` | `project-files/`를 바꾼 커밋 | 동기화 비교를 알림 |
| `PostToolUse` | `Write` · `Edit` · `MultiEdit` | `record_check.py` (H12 · H13) | 계획서 · 작업 로그 · 실수 목록의 서식, 서브에이전트 정의 | 알림 |
| `SubagentStop` | — | `subagent_result_check.py` (H10) | 검토형 서브에이전트 결과의 형식 | 알림 |
| `Stop` | — | `stop_check.py` (H11) | 지우지 않은 임시 파일, 판정 없는 실행, 못 본 시험 실패 | 한 번 더 돌며 알림 |

- `subagent_read_guard.py`는 여기가 아니라 검토형 서브에이전트 정의에 등록합니다. 읽기를 `subagent_in/` 안으로 막습니다.
- settings.json을 고치면 새 세션부터 걸립니다.
- **커밋 시험**: 저장소 루트의 `commit-gate.json`에 "이 경로가 바뀌면 이 명령을 돌린다"를 적습니다. 파일이 없으면 아무것도 하지 않습니다. 커밋은 기다리지 않고, 시험이 실패했거나 아직 돌고 있거나 기록이 없으면 push 때 한 번 멈춥니다.
  ```json
  { "suites": [ { "name": "app", "paths": ["src/", "tests/"], "run": [["dotnet", "test", "tests/App.Tests"]] } ] }
  ```

**그 밖의 스크립트 (`.claude/scripts/`)**

Python 3.9 이상이 필요합니다. xlsx · 이미지 스크립트를 쓰려면 `python -m pip install openpyxl pillow`를 한 번 돌립니다.

| 파일 | 하는 일 |
|---|---|
| `review_prep.py` | 리뷰 준비를 한 줄로: diff 파일을 만들고, 서브에이전트를 쓰면 입력 폴더까지 만듭니다 |
| `subagent_copy.py` · `subagent_copy_tracked.py` | 서브에이전트 입력 사본 (고른 파일 · 저장소 전체) |
| `xlsx_dump.py` | 기획서 xlsx · csv를 Markdown 표로 뽑습니다 (병합 셀 · 메모 · 글 상자 포함). `openpyxl`이 필요하고 `.xls`는 안 됩니다 |
| `image_prep.py` | `/image-prep`의 이미지 뽑기 · 줄이기. `pillow`와 `openpyxl`이 필요합니다 |
| `check_agents.py` | 서브에이전트 정의와 훅 등록 검사 |
| `hook_common.py` | 훅이 함께 쓰는 셸 명령 해석 |
| `temp_tree.py` | 임시 폴더 지우기 (`review_prep.py`와 시험이 함께 씀) |
| `test_*.py` | 위 스크립트의 시험. 훅 시험은 `test_hooks.py`(하나만은 `--part H14`). `test_backslash.py`는 Claude Code 판이 바뀌었을 때 지휘자가 돌립니다 |

**서브에이전트 (`.claude/agents/*.md`)**

| 종류 | 서브에이전트 | 특징 |
|---|---|---|
| 검토형 | `self-reviewer` · `perf-reviewer` · `security-reviewer` · `direction-reviewer` | `subagent_in/`만 읽음. 같은 출력 형식 `## 지적` · `## 자료 부족` · `## 읽은 파일` |
| 수집형 | `web-searcher` | 웹 검색만 |
| 수집형 | `evidence-collector` | 요구마다 코드의 근거 위치를 모음 (`/preflight` P4 · `/self-review trace`) |
| 골든 하네스 | `harness-editor` | 역할 프롬프트 · 지침 수정안 |

- 정의에는 `tools` 허용 목록이 반드시 있습니다. 없으면 MCP 도구까지 물려받아 `run_mode`를 부를 수 있습니다.
- 자주 하는 실수는 `.claude/mistakes/<이름>.md`에 적습니다. 입력을 준비할 때 함께 복사됩니다.

**설정 견본**

| 견본 | Unity 쪽 | 내용 |
|---|---|---|
| `.claude/settings.example.json` | `.claude/settings.json` | 훅 등록 + 승인 없이 쓸 Unity CLI 명령. 기존 파일이 있으면 `add_hooks.py`로 맞춥니다 |
| `.mcp.example.json` | `.mcp.json` | dll 경로를 publish 폴더로 고칩니다. API 키는 넣지 않습니다 |

`.mcp.json` 안에서는 경로를 `/`로 씁니다. `\`는 JSON에서 특수 문자입니다.

## Unity CLI 연동 (지휘자가 직접 테스트)

이 서버와는 독립적입니다. Claude Code가 터미널에서 `unity` CLI를 직접 쓰는 구조라 서버 코드 변경이 없습니다.

```powershell
# 설치 (베타 채널)
$env:UNITY_CLI_CHANNEL='beta'; irm https://public-cdn.cloud.unity3d.com/hub/prod/cli/install.ps1 | iex
unity --version

# (선택) Claude Code에 Unity CLI 사용법 문서 설치
unity skill install --help
```

### 테스트

지휘자는 사람이 여는 프로젝트가 아니라 **실측 전용 프로젝트**에서, 직접 띄운 **창 없는 상주 에디터**로 테스트합니다. 사람이 에디터를 켜거나 끌 일이 없습니다.

- 프로젝트: HB Chat 설정 → 작업 → Unity 프로젝트에서 **실측 전용**으로 표시한 프로젝트 (버전마다 하나, git 저장소 안에 둡니다). 계획 단계 위험 실측도 같은 프로젝트를 씁니다.
- 패키지는 `Packages/manifest.json`의 `file:` 경로로 넣습니다 (에디터를 띄우기 전에).
- 흐름:
  ```powershell
  unity open <프로젝트> --batchmode --until-ready      # 창 없이 띄움 (unity close까지 계속 돎)
  unity recompile --project-path <프로젝트>            # 코드를 고친 뒤 컴파일 · 에러 확인
  unity command --project-path <프로젝트> test run --mode editor --filter <필터>
  unity command --project-path <프로젝트> test run --mode playmode --async-tests true --filter <필터>   # 뒤에 test status로 확인
  unity close <프로젝트>
  git -C <프로젝트> checkout -- . ; git -C <프로젝트> clean -fd -- .   # 그 버전 폴더만 되돌림
  ```
- **씬이 저장되지 않은(dirty) 채로 `test run`을 하면 테스트 러너의 저장 확인 대화창에 에디터가 멈춥니다.** 창이 없어 누를 수 없으니 `scene save` 뒤에 돌리고, 멈췄으면 `unity close --force`로 닫습니다.
- 전체 테스트는 마지막에 상주 에디터를 닫고 `unity test`(따로 띄우는 배치 실행)로 한 번 돌립니다. 같은 프로젝트가 에디터에 열려 있으면 `unity test`는 프로젝트 잠금으로 실패합니다.
- 절차는 `/unity-test` 명령 파일, 추가 루트는 `@unity_ai_test`.

`unity test` 종료 코드:

| 종료 코드 | 뜻 |
|---|---|
| 0 | 통과 |
| 8 | 실패 |
| 그 외 | 실행 오류 |

### 에디터 조작 · MCP · 권한

- **라이브 에디터 조작**(씬 · 오브젝트 편집, Play 모드 등)은 프로젝트에 Pipeline 패키지가 필요합니다: `unity pipeline install` (Unity 6.0+).
- **Unity MCP 서버**(`unity mcp configure claude-code`)도 있습니다. 하지만 에디터 명령이 전부 도구로 올라와 Claude 컨텍스트를 차지합니다. 토큰을 아끼려면 기본은 CLI(Bash)로 쓰고, 에디터 조작을 자주 할 때만 MCP를 추가하는 걸 권장합니다.
- `.claude/settings.json`이 자동 허용하는 것: `unity status/list/pipeline list/test/logs/open/close/recompile` · `unity --version` · `WebFetch(docs.unity.com)` · `list_modes`.
- `unity command`(임의 C# 실행이 가능한 `eval` 포함)는 일부러 매번 승인을 받게 뒀습니다.
