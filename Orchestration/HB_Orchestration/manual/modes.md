# 모드와 run_mode 도구 (modes.json)

[← README](../README.md)

모드는 "어떤 역할을 어느 에이전트에게 어떤 순서로 시킬지"를 적은 것입니다. 에이전트(모델 · 시간 · 재시도)는 [agents.md](agents.md)에 있습니다.

## 기본 모드

이름은 `{종류}_{등급}`(lite · main · high)이고, 정해진 단계에서만 쓰는 모드는 `{종류}_{단계}`입니다. 보는 관점만 다른 리뷰는 모드를 따로 두지 않고 `kind`로 고릅니다.

| 모드 | 하는 일 | 단계 (역할 → 에이전트) | 부르는 곳 |
|---|---|---|---|
| `review_main` ★ | 코드 리뷰. `kind`: code(기본) · perf | sol. `second=true`면 neon도 동시에 | `/cross-review` · `/mode` |
| `sub_main` | 지휘자 쪽 검토. `kind`: self(기본) · perf · security · direction | sol | `/self-review` |
| `design_lite` | 가벼운 설계 비평 | Critic sol | `/mode` |
| `design_main` | 설계 반박 뒤 논리 검증 | Rebuttal sol → LogicCheck helium | `/mode` |
| `design_high` | 설계 토론 (2회차까지) | Rebuttal sol ⇄ Proponent helium → Judge sol | `/mode` |
| `research_main` | 기능 · 도구 후보 조사. 웹 검색은 하지 않음 | Scout sol → Feasibility sol | `/mode` |
| `crash_main` ★ | 크래시 원인 후보 | CrashTriage neon | `/mode` |
| `crash_check` ★ | 크래시 결론 확인 | CrashReview sol | `/mode` |
| `work_order_main` ★ | 작업 지시서 검토 | WorkOrderCheck sol \| helium 동시 | `/work-order` |
| `preflight_p1` ★ | 실행 전 점검 1단계 | A sol \| B neon \| Perf sol 동시 | `/preflight` |
| `preflight_p2` · `preflight_p3` | 2 · 3단계 | A sol \| B neon 동시 | `/preflight` |
| `preflight_check` ★ | 마무리 확인 | neon | `/preflight` |
| `preflight_perf` ★ | 성능 확인 | sol | `/preflight` |
| `work_main` | 실제 작업 폴더에 직접 씀 | WorkerWork codex_cli_work | `/mode` ([작업 모드](#작업-모드-work_main--work_revert)) |

- ★ = `ownReview`가 필수인 모드.
- sol = `codex_cli_sol`, neon · helium = `agy_cli_neon` · `agy_cli_helium`. agy는 HB_Chat에서 agy를 켠 방에서만 돌고 이미지를 받지 못합니다.

### 예전 이름

아래 이름으로 불러도 새 모드로 바꿔 실행하고, 결과 끝에 새 이름을 알려 줍니다. 기록에는 새 이름이 남습니다.

| 예전 이름 | 지금 부르는 법 |
|---|---|
| `review_high` | `review_main` + `second=true` |
| `perf_main` | `review_main` + `kind=perf` |
| `perf_high` | `review_main` + `kind=perf` · `second=true` |
| `sub_self` | `sub_main` |
| `sub_perf` · `sub_security` · `sub_direction` | `sub_main` + `kind=perf` · `security` · `direction` |

- 예전 이름에 `kind` · `second`를 같이 주면 거절합니다. 쓰는 modes.json에 그 이름의 모드가 있으면 바꾸지 않고 그것을 실행합니다.
- 더 오래된 이름(review · panel · critique · debate · research · crash 등)은 실행하지 않고 새 이름을 알려 줍니다. 없앤 `parallel_main`은 모드 목록과 함께 거절합니다.
  - 쓰는 modes.json에 더 오래된 이름의 모드가 남아 있으면 실행은 되지만, 기록이 새 이름으로 읽혀 followUp이 어긋납니다. `list_modes`에 `[주의]`가 보이면 새 이름으로 바꿉니다.
- 예전 기록은 파일을 고치지 않습니다. 합친 이름은 예전 이름 그대로 보이고, 더 오래된 이름은 읽을 때만 바꿔 읽습니다.

## modes.json

실행할 때마다 다시 읽으므로 **저장하면 바로 반영**됩니다. 대시보드 [모드 화면](dashboard.md#모드-modes)에서도 고칠 수 있습니다. 주석 없는 JSON으로 둡니다 — 대시보드에서 저장하면 주석이 사라집니다.

파일을 찾는 순서:

1. appsettings `ModesPath` (상대 경로는 서버 폴더 기준)
2. 환경 변수 `HB_MODES_PATH` (상대 경로는 그 프로세스의 현재 폴더 기준 — 절대 경로로 넘깁니다)
3. 프로젝트 루트의 `hb-modes.json` (프로젝트별 모드)
4. 서버 폴더의 `modes.json`

1 · 2로 지정했는데 파일이 없으면 다음으로 넘어가지 않고 오류입니다.

```json
{
  "Roles": { "Rebuttal": { "Prompt": "너는 반박자다 ...", "UseGuidelines": true } },
  "Modes": {
    "design_main": {
      "Description": "설계 판단 (중요한 것): 반박 후 논리 검증",
      "Flow": "Sequential",
      "Return": "All",
      "MaxInputChars": 100000,
      "Steps": [
        { "Role": "Rebuttal", "Agent": "codex_cli_sol", "CodexMaterial": "Prompt" },
        { "Role": "LogicCheck", "Agent": "agy_cli_helium", "Sees": "InputAndPrevious" }
      ]
    }
  }
}
```

### 역할 (`Roles.<이름>`)

| 키 | 의미 |
|---|---|
| `Prompt` · `PromptFile` | 시스템 프롬프트 본문, 또는 그 파일 (modes.json 기준 상대 경로). 둘 중 하나 |
| `UseGuidelines` | REVIEW_GUIDELINES.md를 붙일지 (기본 `true`). 코드와 무관한 역할은 `false` |
| `Output` | `findings` · `perf_findings` — [구조화 출력](#구조화-출력-역할-output). 출력 형식은 서버가 붙이므로 프롬프트에 적지 않습니다 |
| `OutputSections` | 자유 글 답의 절 개수. 1..N 절 제목이 빠지면 [검사기](agents.md#응답-검사기)가 경고합니다 |

`Reviewer`(`Output: findings`)와 `Critic`은 코드에 들어 있습니다. 같은 이름으로 정의하면 덮어쓰고, 프롬프트 없이 `Output` · `UseGuidelines`만 적으면 그 값만 바뀝니다. 프롬프트까지 적으면 `Output`도 다시 적어야 합니다 (`Reviewer`의 `findings`가 이어지지 않습니다).

### 모델별 덧붙임 (`prompts/`)

모델이 자주 하는 실수만 시스템 프롬프트 **맨 끝**에 `## 모델별 덧붙임`으로 붙입니다.

- `prompts/<에이전트>.md`는 모든 역할에, `prompts/<역할>/<에이전트>.md`는 그 역할에서만 그 뒤에 붙습니다. 에이전트는 교체한 뒤의 이름으로 찾습니다.
- 읽는 곳은 appsettings `PromptsPath`(원본은 `project-files/prompts/`)이고, 비우면 쓰는 modes.json 옆 `prompts/`입니다.
- 파일이 없거나 HTML 주석뿐이면 붙이지 않습니다. 지정한 폴더가 없거나, 주석 짝이 안 맞거나, 읽지 못하면 실행하지 않습니다.
- 무엇이 붙는지는 `list_modes`와 대시보드 호출 상세에 보입니다. 서식은 `project-files/prompts/README.md`에 있고, `save_result`로는 쓸 수 없습니다.

### 모드 (`Modes.<이름>`)

| 키 | 의미 |
|---|---|
| `Description` | `list_modes`에 보이는 한 줄 |
| `Flow` | `Sequential`(차례로) · `Concurrent`(동시에 따로) · `Debate`(토론) · `Graph`(단계마다 볼 것을 적은 대로) |
| `Steps` | 단계 목록 (아래) |
| `Return` | `Last`(기본: 끝 단계와 실패한 단계) · `All` |
| `MaxInputChars` | 입력 글자 상한. 없으면 `Budget.MaxInputChars` |
| `RequireOwnReview` | `true`면 `ownReview` 필수 |
| `RequireContext` | `true`면 `context` 필수이고, 답의 `## 읽은 파일`을 검사합니다 (`sub_main`) |
| `Kinds` | `{ "종류": "역할" }`. `kind`를 고르면 모든 단계의 역할이 그 역할로 바뀝니다 |
| `MaxRounds` · `HistoryWindow` | Debate의 최대 회차(기본 2, 1~5) · 각 턴이 볼 직전 발언 수(기본 2) |
| `Work` | 작업 모드. 단계 하나 · Sequential · `Work` 에이전트만, `FallbackAgent`는 쓸 수 없음 |

### 단계 (`Steps[]`)

| 키 | 의미 |
|---|---|
| `Role` · `Agent` | 역할 이름 · appsettings 에이전트 이름 |
| `Second` | 둘째 검토자. `second=true`일 때만 돌고, 다른 단계 뒤에만 적을 수 있습니다 |
| `Sees` (Sequential, Graph에 적으면 오류) | `Input` 요청만 · `Previous` 앞 단계만 · `InputAndPrevious`(기본) · `All` 요청 + 앞 단계 전부 |
| `Id` | 단계 이름. 영문 · 숫자 · `_` · `-` 1~32자이고 `input`은 쓸 수 없음 |
| `From` (Graph에만, 다른 흐름에 적으면 오류) | 볼 것. `"input"`이나 앞 단계 `Id`의 배열 (기본 `["input"]`) |
| `CodexMaterial` | codex-cli 단계의 [자료 방식](agents.md#자료-방식-stepdefinitioncodexmaterial): `Repository`(기본) · `Prompt` |
| `FallbackAgent` | 한도가 다 찼을 때 대신 부를 에이전트 (기본 모드에는 없음) |

### Graph 흐름

```json
"Flow": "Graph",
"Steps": [
  { "Id": "a", "Role": "Reviewer", "Agent": "codex_cli_sol" },
  { "Id": "b", "Role": "Reviewer", "Agent": "agy_cli_neon" },
  { "Role": "Judge", "Agent": "agy_cli_helium", "From": ["input", "a", "b"] }
]
```

- 볼 것이 끝난 단계부터 실행하고, 서로 기다리지 않는 단계는 동시에 돕니다. 단계는 8개까지입니다.
- `From`은 앞에 적은 단계만 가리킬 수 있고, 비우거나 같은 것을 두 번 적으면 오류입니다. 가리킨 단계가 실패하면 그 단계는 건너뛰고 다른 갈래는 끝까지 돕니다.
- 단계 번호는 `Steps` 차례이고, `images`는 요청을 보는 단계에만 갑니다.

### Debate 흐름

- 단계는 2개나 3개입니다. 1 · 2번 단계가 번갈아 말하고, 3번 단계가 있으면 마지막에 전체를 보고 판정합니다.
- 토론자가 마지막 줄에 `[합의]`를 쓰면 남은 회차를 건너뜁니다. 도중에 실패하면 판정 없이 멈춥니다.
- 발언마다(회차당 두 번) 요청 전체를 다시 보내므로 `MaxRounds`는 많아야 3을 권합니다.

## run_mode

| 인자 | 내용 |
|---|---|
| `mode` (필수) | 모드 이름 (`list_modes`) |
| `input` (필수) | 목적 · 의도 · 제약과 디스크에 없는 자료 |
| `reason` (필수) | 부른 이유 한 줄 |
| `ownReview` | 결과를 보기 전에 쓴 자체 검토 원문. ★ 모드에서 필수 |
| `kind` · `second` | 종류 · 둘째 검토자. 받지 않는 모드에 주면 거절합니다 |
| `context` | `{path, startLine, endLine}` 목록. 서버가 읽어 줄 번호와 함께 붙입니다 |
| `images` | png · jpeg 경로 (`/image-prep`으로 줄인 것) |
| `files` | 관련 파일. 기록 · 링크용이고 에이전트에게 가지 않습니다 |
| `agents` | 이번만 에이전트 교체: `from=to` · `*=to`(단계마다 에이전트가 다르면 거절) |
| `reasoning` | 이번만 [추론 강도](agents.md#추론-강도-reasoningeffort): `에이전트=강도` · `*=강도` |
| `followUp` | [자료 보충 재질문](#자료-보충-재질문-followup) |
| `work` | [작업 모드](#작업-모드-work_main--work_revert)에서만 |

- `reason` · `ownReview`는 **에이전트에게 보내지 않고** 기록과 대시보드에만 남습니다.
- 설정 오류, 입력 초과, 첨부 오류, 빠진 인자는 에이전트를 부르기 전에 거절합니다 (대개 `[`로 시작하는 글).
- 실행 횟수 제한은 없습니다. 세션별 횟수는 대시보드 **세션** 화면에 보입니다.

### 첨부 (`context` · `images`)

- 프로젝트 루트 밖, 링크를 거친 경로, 전송 금지 파일(`DenyPatterns`), 범위 · 크기 초과는 거절합니다.
- 프로젝트 밖 코드는 appsettings `Context.ExtraRoots`에 `"orch": "D:/Work/HB_Orchestration"`처럼 등록하고 `@orch/src/Foo.cs`로 씁니다.
  - 읽기 전용이고, 에이전트에게는 `@orch/…` 이름만 갑니다. 이름은 영문 · 숫자 · `_` · `-` 2~32자입니다.
  - 등록된 이름과 잘못된 항목은 `list_modes`에 보입니다. 재시작 없이 바로 반영됩니다.
- 이미지는 장수 · 크기 · 긴 변 상한이 있고([agents.md](agents.md#appsettingsjson)), 기록에는 경로와 해시만 남습니다.

### 결과 형식

```
runId: 1a2b3c4d5e
첨부 42,310자 + input 2,180자 = 44,490자 / 상한 350,000자 (12%)
### 1. Reviewer · codex_cli_sol (입력 15,551 / 출력 7,502, 144.0초)
(재시도 1회 후 성공 · 1회차 Timeout)
[경고] …
<답>
```

- `runId`는 `save_result` · `record_verdicts` · `followUp`에 넘기는 값입니다.
- 둘째 줄은 첨부 본문을 받는 단계(agy · 빈 폴더 Codex)가 있을 때만 나옵니다. 절반을 넘으면 followUp 여유가 적다고 알립니다.
- 재시도 · 경고 줄은 있을 때만 나옵니다. 시간은 재시도와 대기를 포함합니다.
- 실패한 단계는 답 자리에 `[실패] <종류> — n/m회 시도 모두 실패 …`가 나옵니다.
- Sequential은 앞 단계가 실패하면 뒤 단계를 실행하지 않고, 끝에 `(단계 N에서 실패해 이후 M단계는 실행하지 않음)`을 붙입니다. Graph는 `(실패: 단계 … · 실행하지 않음: 단계 …)`입니다.

### 구조화 출력 (역할 `Output`)

리뷰 답을 JSON으로 받아 지적마다 ID를 매기고 목록으로 그려 줍니다.

```
- 1-F1 [major] src/A.cs:42 — 문제 / 제안 / 확신도(high)
  상세: 발생 조건 · 원인 · 영향
자료 요청 1-N1: Calls 수집부 (path src/Reader.cs · symbol RunCalls) — 중복 id 처리 확인
총 1건(critical 0 / major 1 / minor 0 / nit 0)
겹침 후보: src/A.cs:40-44 — 1-F1, 2-F1
```

- ID는 `단계-F순번`(지적) · `단계-N순번`(자료 요청)이고 그 runId 안에서만 씁니다.
- `perf_findings`는 지적마다 빈도 · 증가 · 측정이, 끝에 사양 의존 · 수정 방향 · 측정 우선순위가 더 붙습니다. 심각도는 high · medium · low입니다.
- 겹침 후보는 서로 다른 단계가 같은 파일의 5줄 안쪽을 짚었다는 표시일 뿐, 합치지 않습니다.

| 상태 | 뜻 |
|---|---|
| `complete` | 정상. 0건이면 `문제 없음` |
| `needs_info` | 자료 요청이 있음 — `검토 불완전: 자료 부족 n건` |
| `incomplete` | 답이 잘렸지만 JSON은 읽힘 — 일부 지적만 있을 수 있음 |
| `failed` | 형식이 틀림 — 원문 그대로 주고 경고 (단계 실패는 아님) |

원문 JSON은 대시보드 호출 상세의 "응답 원문"에서 봅니다.

### 자료 보충 재질문 (`followUp`)

`자료 요청 1-N1`에 답할 코드를 찾아 같은 에이전트에게 한 번 더 묻습니다.

```
run_mode(mode, input: 메모, context: 보충 코드, reason, followUp: { runId, step, requests: ["1-N1"] })
```

- 결과는 같은 runId의 새 단계 번호로 남습니다. 보내지 않은 요청도 결과에 표시됩니다.
- 실행마다 **성공한 보충 1회**입니다. 원래 프롬프트 + 답 + 보충이 입력 상한 안에 들어가야 합니다.
- `agents` · `reasoning` · `images` · `ownReview` · `kind` · `second`와 함께 쓸 수 없습니다.
- agy 단계, `Output`이 없는 역할(`sub_main` 등), Debate, 이미지를 받은 단계, 작업 모드, 골든 실행에는 쓸 수 없습니다.

### 작업 모드 (`work_main` · `work_revert`)

Codex가 **HB_Chat 방의 실제 작업 폴더**에 씁니다.

```
run_mode(mode: "work_main", input, reason, work: { mcpServers: ["서버"], workdir: "방 루트 기준 상대 경로" })
work_revert(runId)
```

- 명령 단계 이상이고 기본 서버를 켠 HB_Chat 방에서만 됩니다. 두 도구 모두 **늘 승인 카드**를 거칩니다.
- 한 번에 780초까지, 재시도 · followUp은 없고 `agents` · `reasoning`도 쓸 수 없습니다. 같은 저장소에서는 한 번에 하나만 돕니다.
- 붙일 수 있는 서버는 방에서 켠 것 중 `unity` · `hb-orchestration` · `hb-chat`을 뺀 것입니다. 붙인 서버는 샌드박스 밖에서 돌고 도구를 묻지 않고 씁니다.
- git 폴더면 실행 전후를 스냅샷(`refs/hb-work/<runId>/before` · `after`)으로 남기고, 바뀐 파일 · diff 보는 명령 · 호출 요약을 돌려줍니다. 기록은 14일 뒤 다음 실행 때 정리됩니다.
- 방 루트의 `.claude/` · `.codex/` · `.agents/` · `.mcp.json` · `CLAUDE.md` · `CLAUDE.local.md` · `AGENTS.md` · `hb-modes.json`이 바뀌면 끝난 뒤 되돌리고, 답 뒤 `## 작업 결과` 첫머리에 `[제어 파일]`로 알립니다.

`work_revert`는 그 실행이 바꾼 파일을 실행 전으로 돌립니다.

- 그 뒤에 다시 고친 파일과 확인할 수 없는 파일은 건드리지 않고 충돌로 알립니다.
- 다음에는 쓸 수 없습니다: git 밖 폴더, 다른 방의 실행, 실행 중 HEAD · 인덱스가 바뀐 실행, 스냅샷이 불완전한 실행, 그 뒤 git 설정 · 훅이 바뀐 경우, 이미 되돌린 실행, 14일이 지나 정리된 실행.
- 일부만 되돌렸으면 충돌을 정리한 뒤 다시 부를 수 있습니다.

스냅샷이 담지 못하는 것: gitignore 파일(위 목록 제외), 서브모듈 안, `%TEMP%`와 작업 폴더 밖, 줄 끝만 바뀐 파일. 실행 중 사람이 고친 것도 diff에 섞입니다.

## save_result — 응답 원문을 파일로

```
save_result(runId, step, path, codeBlock?, overwrite?)
```

기록에 남은 답을 그대로 저장해, Claude가 다시 옮겨 적지 않게 합니다. 구조화 출력이면 그린 목록을 저장합니다.

- `path`는 그 실행의 프로젝트 폴더 기준 상대 경로입니다. 추가 루트에는 쓰지 못합니다.
- `codeBlock: N`이면 N번째 코드 블록만 저장합니다. 있는 파일은 `overwrite: true`일 때만 덮어씁니다.
- 외부 답이 실행 · 설정 파일로 들어가지 않게, 다음은 어느 깊이에서든 거절합니다. 더 막을 것은 `Context.WriteDenyPatterns`에 적습니다.
  - 에이전트 설정 · 지침: `.claude/` · `.cursor/` · `prompts/` · `.mcp.json` · `CLAUDE.md` · `AGENTS.md` · `REVIEW_GUIDELINES.md` · `hb-modes.json` 등
  - 저장소 · IDE · 빌드 설정: `.github/` · `.gitattributes` · `.husky/` · `.vscode/` · `.idea/` · `*.csproj` · `*.props` · `package.json` · `ProjectSettings/` 등
  - 실행 파일 · 스크립트: `*.ps1` · `*.bat` · `*.sh` · `*.py` · `*.js` · `*.exe` · `*.dll` 등
  - Unity가 컴파일하는 것: `Assets/` · `Packages/` 아래 `*.cs` · `*.asmdef` · `*.asmref`, `*.rsp`
- 코드는 `review_tmp/` 같은 폴더에 `.md` · `.cs` · `.txt`로 저장한 뒤 합칩니다.

## record_verdicts — 지적마다 판정 기록

```
record_verdicts(runId?, items: [{ findingKey, findingIds?, verdict, reason?, steps?, summary?, severity?, file?, claudeAlsoFound? }], selfReview?)
```

| 대상 | `verdict` |
|---|---|
| 지적 | `adopted` 채택 · `partial` 부분 채택 · `rejected` 기각 · `deferred` 보류 · `duplicate` 중복 |
| 자료 요청 (`findingIds`에 `1-N1`) | `supplied` 보충 · `declined` 보내지 않음 · `deferred` 보류 |

- `adopted` · `supplied`가 아니면 `reason`이 필요합니다.
- `findingIds`를 주면 단계 · 요약 · 파일 · 심각도를 지적에서 채웁니다. 지적과 자료 요청을 한 판정에 섞을 수 없습니다.
- `findingIds`가 없으면 `summary`가 필요합니다. `severity`는 high · medium · low만 받습니다.
- `steps`와 `findingIds`를 모두 비우면 **Claude만 지적**한 것으로 기록합니다.
- 한 번에 50건까지이고, 하나라도 틀리면 아무것도 쓰지 않습니다. 같은 `findingKey`로 다시 쓰면 나중 것이 이깁니다.
- `selfReview`는 서브에이전트로 한 `/self-review`를 새 실행으로 남깁니다 (`runId`와 같이 쓰지 않음). `review`(원문)에는 `## 지적` · `## 읽은 파일` 절이 있어야 하고, `intent`가 필요합니다. `agent`는 self-reviewer(기본) · perf-reviewer · security-reviewer · direction-reviewer입니다. 지적은 `steps: [1]`로 적습니다. 최근 7일 안의 같은 원문은 거절합니다.

### 판정 화면 (`/Verdicts`)

| 칸 | 뜻 |
|---|---|
| 채택률 | (채택 + 부분 채택 × 0.5) / (채택 + 부분 채택 + 기각). **지휘자가 받아들인 비율**이지 정확도가 아닙니다 |
| 에이전트만 | 받아들인 것 중 `ownReview`에 없던 것 |
| 놓침 | 그 에이전트가 지적을 내는 단계로 있던 실행에서, Claude만 지적해 채택 · 부분 채택된 지적 수 |

기간은 판정한 때가 아니라 실행을 시작한 때 기준입니다 (기본 30일). 구성이 바뀐 모드도 한 이름으로 모이니, 모델별로 보려면 에이전트 표를 봅니다.

## 토큰을 아끼는 법

- 이미 디스크에 있는 코드는 `input`에 옮겨 쓰지 않고 `context`로 넘깁니다.
- 답을 파일로 남길 때는 `save_result`를 씁니다.
- 새 모드를 만들 때는 `Sees` · `From`으로 필요한 것만 보게 하고, 최종 판정만 필요하면 `Return: Last`로 둡니다.
- 코드와 무관한 역할은 `UseGuidelines: false`로 둡니다.
