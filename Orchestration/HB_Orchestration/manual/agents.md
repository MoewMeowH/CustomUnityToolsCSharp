# 에이전트 설정 (appsettings.json)

[← README](../README.md)

에이전트 하나 = 제공사 + 모델 + 시간 · 재시도 설정입니다. 모드가 이 이름으로 부릅니다 ([modes.md](modes.md)).

## 지금 있는 에이전트

모두 구독 CLI입니다. API로 부르는 제공사는 없습니다.

| 이름 | 제공사 | 모델 | 쓰는 곳 |
|---|---|---|---|
| `codex_cli_sol` | codex | gpt-6.1-sol | 기본 모드의 sol 자리 전부 |
| `codex_cli_sol62` · `codex_cli_astra62` · `codex_cli_astra63` | codex | gpt-6.2-sol · gpt-6.2-astra · gpt-6.3-astra | 교체용 (astra63은 codex-cli 0.177.3 이상) |
| `codex_cli_work` | codex | gpt-6.1-sol | `work_main` 전용 ([작업 모드](#작업-모드-work)) |
| `agy_cli_neon` | agy | gemini-4-neon-high | `review_main` 둘째 검토자 · `crash_main` · preflight B · `preflight_check` |
| `agy_cli_helium` | agy | gemini-helium-medium | `design_main` · `design_high` · `work_order_main` |
| `agy_cli_carbon` | agy | gemini-4-carbon-high | 교체용 |

- codex는 ChatGPT 구독, agy는 Google 구독의 한도를 씁니다. 다 차면 대체 없이 실패합니다. codex는 `[실패] Quota`, agy는 `[실패] Client`("agy가 실패했습니다")로 보입니다.
- agy는 HB_Chat에서 agy를 켜고 카나리(격리 확인)를 통과한 방에서만 돕니다. 이미지를 받지 못합니다. agy 판이 올라가면 카나리를 다시 돌릴 때까지 실패합니다.
- 실제로 쓰는 값은 publish 폴더의 appsettings.json입니다. 이번 설정으로 무엇이 켜졌는지는 `list_modes` 끝의 `에이전트:` 줄에 보입니다.

## appsettings.json

모든 칸은 `Orchestration` 아래에 있습니다. 주석 없는 JSON으로 두고, 대시보드 **모드** 화면에서도 에이전트를 고칠 수 있습니다 (이름을 바꾸면 modes.json 단계도 같이 바뀝니다).

- 저장하면 다음 호출부터 반영됩니다. JSON이 깨졌으면 앞 설정으로 계속 돌고 `list_modes` · `server_info`에 경고가 뜹니다.
- 설정이 틀린 에이전트는 그것만 `(사용불가)`가 됩니다.

### 경로

| 키 | 비우면 |
|---|---|
| `ModesPath` | [modes.json을 찾는 순서](modes.md#modesjson) |
| `GuidelinesPath` | 환경 변수 `REVIEW_GUIDELINES_PATH` → 프로젝트 루트의 `REVIEW_GUIDELINES.md` |
| `PromptsPath` | 쓰는 modes.json 옆 `prompts/` |

상대 경로는 서버 폴더 기준입니다. 지정한 곳에 파일이나 폴더가 없으면 다음 후보로 넘어가지 않고 거절합니다.

### 제공사 (`Providers.<이름>`)

| 키 | 기본 | 의미 |
|---|---|---|
| `Type` | — | `codex-cli` · `agy-cli` |
| `ExecutablePath` | npm 전역 설치 → PATH | codex 실행 파일의 절대 경로 |
| `TimeoutSeconds` · `MaxAttempts` · `StructuredOutput` | 15분 · 2 · `Prompt` | 에이전트에 값이 없을 때 쓰는 값 |
| `CodexEvidenceTools` | `false` (원본 설정은 `true`) | [자료 도구](#자료-도구-hb_evidence)를 붙일지. 끄면 빈 폴더 단계는 돌지 않습니다 |
| `CodexEvidenceOriginalRoot` | `false` (원본 설정은 `true`) | 자료 도구가 사본 대신 원본 프로젝트를 읽을지 |

### 에이전트 (`Agents[]`)

| 키 | 기본 | 의미 |
|---|---|---|
| `Name` | — | 영문 · 숫자 · `_` · `-`, 64자 이내 |
| `Provider` · `Model` | — | 제공사 이름 · 모델 ID |
| `Enabled` | `true` | 켜고 끄기 |
| `TimeoutSeconds` | 제공사 값 → 15분 | 호출 하나의 시간 상한 |
| `MaxAttempts` | 제공사 값 → 2 | 첫 시도를 포함한 시도 횟수 (1~5). codex만 씁니다 ([재시도](#재시도)) |
| `MaxOutputTokens` | 제한 없음 | 답 길이 상한. codex · agy에는 보내지 않아 효과가 없으니 비워 둡니다 |
| `Vision` | `true` | 이미지를 받는지. `false`인 에이전트가 낀 모드에 `images`를 주면 거절합니다 |
| `StructuredOutput` | 제공사 값 → `Prompt` | [구조화 출력](modes.md#구조화-출력-역할-output)을 요청하는 법. `Prompt` 글로만 · `Schema` JSON 스키마로 강제 (codex) |
| `ReasoningEffort` | 보내지 않음 | [추론 강도](#추론-강도-reasoningeffort) |
| `Work` | `false` | 작업 모드 전용 (codex만, 시도 1회) |

### 추론 강도 (`ReasoningEffort`)

`low` · `medium` · `high` · `xhigh` · `max`. 비우면 모델 기본값입니다.

- codex만 씁니다. agy는 강도가 모델 이름 끝(`-high` 등)에 들어 있어 이 칸을 쓰지 않습니다.
- 이번 실행만 바꾸려면 `run_mode`의 `reasoning`, 골든은 `--reasoning`을 씁니다. followUp은 원래 값을 따릅니다.
- 실제로 보낸 값은 호출 기록 `ReasoningEffort`에 남습니다.

### 상한 · 첨부 · 기록

| 키 | 기본 | 의미 |
|---|---|---|
| `Budget.MaxInputChars` | 350,000 | `input` + 첨부 글자 상한. 모드의 `MaxInputChars`가 우선 |
| `Budget.FreeProviders` | `local` + 설정 값 | 사용량 집계에서 뺄 제공사 (원본 설정은 codex · agy) |
| `Context.MaxRanges` · `MaxFileBytes` | 30 · 2,000,000 | `context` 범위 수 · 파일 크기 상한 |
| `Context.DenyPatterns` | 내장 목록 | 밖으로 보내지 않을 파일의 **추가분** |
| `Context.WriteDenyPatterns` | 내장 목록 | [save_result](modes.md#save_result--응답-원문을-파일로)가 쓰지 않을 파일의 **추가분** |
| `Context.ExtraRoots` | 없음 | [추가 루트](modes.md#첨부-context--images) (`이름 → 절대 경로`) |
| `Images.MaxCount` · `MaxBytes` · `MaxDimension` | 20 · 2,000,000 · 1024 | 장수 · 장당 바이트 · 긴 변(px). 서버는 줄이지 않고 거절합니다 |
| `ResponseChecks.ExpectedLanguage` | `ko` | [응답 검사기](#응답-검사기)의 언어. `""`이면 끔 |
| `ResponseChecks.ForeignScriptRatio` | 0.02 | 가나 · 한자 비율이 이 값 이상이면 경고 |
| `Records.MaxReasonChars` · `MaxOwnReviewChars` | 500 · 30,000 | 넘으면 거절 (0 = 무제한) |
| `Records.BlobFolder` | `calls.jsonl` 옆 `blobs/` | 원문 저장 폴더 |
| `Records.StoreSettingsText` | `false` | 설정 원문도 저장할지. 키처럼 보이는 값이 있으면 저장하지 않습니다 |
| `WorkOrders.Folder` | 없음 → `docs/work-orders/` | `/work-order`가 지시서를 둘 폴더 (프로젝트 기준 상대 경로) |
| `Debug.DumpToolResults` | `false` | `run_mode` 결과를 `dumps/`에 남길지 (조사용) |

`DenyPatterns` 내장 목록: `.env` · `.env.*` · `*.pem` · `*.key` · `*.p8` · `*.p12` · `*.pfx` · `*.keystore` · `*.jks` · `*.mobileprovision` · `*.provisionprofile` · `credentials*` · `secrets*` · `.git/`.

### 단가 (`Pricing`)

API로 부르던 때의 단가 · 환율 설정입니다. 지금은 이 값으로 비용을 보이는 화면이 없어 고칠 일이 없습니다.

## `sub_main` (검토형 리뷰)

지휘자 쪽 검토(`/self-review`의 기본)를 Codex로 돌리는 모드입니다. 종류마다 같은 이름의 검토형 서브에이전트와 같은 글을 역할로 씁니다.

| `kind` | 역할 | 짝이 되는 서브에이전트 |
|---|---|---|
| `self` (기본) | `SubSelf` | self-reviewer |
| `perf` | `SubPerf` | perf-reviewer |
| `security` | `SubSecurity` | security-reviewer |
| `direction` | `SubDirection` | direction-reviewer |

- `context`가 꼭 있어야 하고, 저장소 사본에서 읽습니다.
- 서브에이전트로 하려면 `/self-review sub …`를 고릅니다. `/cross-review`는 외부 쪽 sol도 Codex라 지휘자 쪽을 서브에이전트로 합니다.
- 결과를 다른 모드의 `ownReview`로 쓸 때는 답 본문(`## 지적`부터)만 넣고, `reason`에 `[ownReview:sub_main:self]`처럼 종류를 적습니다. 둘을 합쳤으면 `[ownReview:sub_main:self+sub_main:security]`입니다.

## codex-cli 제공사 (sol 자리)

`codex exec`를 읽기 전용 샌드박스에서 한 번 돌립니다. 정확한 인자는 `CodexArguments.cs`에 있습니다.

- **로그인**: ChatGPT 구독 로그인만 씁니다. 저장된 인증이 API 키여도 쓰지 않고, 제공사에 `ApiKeyEnv`를 두면 설정 오류입니다.
- **격리**: 사용자의 `~/.codex/config.toml`(MCP 서버 · 훅)을 읽지 않고, 웹 검색 · 앱 · 브라우저 · 하위 에이전트를 끕니다. 환경 변수는 허용 목록만 넘깁니다.
- **흔적**: `~/.codex/sessions`에 기록을 남기지 않습니다.
- **시스템 프롬프트**는 명령줄로 가므로 24,000자를 넘으면 실패합니다.
- **기록**: 토큰 · 스레드 ID · 명령 목록 · 자료 도구 호출 · codex 판이 남습니다. 구독 한도 %는 CLI가 알려 주지 않습니다.
- 샌드박스는 쓰기와 네트워크만 막습니다. 셸이 켜져 있으면 디스크를 읽을 수 있으므로, 자료 도구를 붙여 셸을 끕니다.

### 자료 방식 (`StepDefinition.CodexMaterial`)

| 값 | 작업 폴더 | 프롬프트 | 쓰는 곳 |
|---|---|---|---|
| `Repository` (기본) | 저장소 사본 | 요청 + 볼 곳 목록 + `.diff` · `.patch` 본문 | `review_main` · `sub_main` · `preflight_p1` |
| `Prompt` | 빈 폴더 | 요청 + 첨부 본문 | 그 밖의 sol 단계 |

요청을 보지 않는 단계와 `context` 없는 실행은 늘 빈 폴더입니다.

### 작업 폴더 (`ReviewWorkFolder`)

`Repository`면 서버가 저장소 사본을 만들고 끝나면 지웁니다.

- git이 아는 파일(추적 파일 + `.gitignore` 밖 새 파일)을 지금 작업 트리 상태로 복사하고, `context` 파일을 그 위에 덮습니다.
- 빼는 것: 전송 금지 파일 · 비밀처럼 생긴 이름 · 링크 · 이진 · 큰 파일, 그리고 `AGENTS.md` · `.codex/` · `.agents/`와 지시 · 계획 문서. 파일 **안에** 박힌 비밀은 거르지 못하니 `Context.DenyPatterns`에 넣습니다.
- diff에 든 파일이 지시 · 계획 문서나 설정 폴더라서 빠졌으면 결과 끝에 `(사본에서 뺀 변경 파일: …)`이 붙습니다. 이진 · 큰 파일 · 비밀처럼 생긴 이름이라 빠진 것은 알리지 않습니다.
- git이 아니거나 2만 파일 · 64MB를 넘으면 `context` 파일만 복사합니다.
- `context` 파일은 합계 4,000,000바이트까지입니다. 넘으면 실행하지 않습니다.

### 자료 도구 (`hb_evidence`)

리뷰어가 코드를 찾아 읽는 전용 읽기 도구입니다. 붙으면 셸을 끄고, 그래도 셸이나 다른 도구를 쓴 흔적이 있으면 결과를 버립니다.

| 도구 | 하는 일 |
|---|---|
| `evidence_list` · `evidence_search` · `evidence_read` | 파일 목록 · 글자 찾기 · 나눠 읽기 (한 번에 6,000자) |
| `evidence_git_history` · `evidence_git_read` | 파일의 최근 커밋 20개 · 그때 내용 (원본 모드만) |
| `evidence_environment` | git · claude · codex의 판 번호 (원본 모드만) |

- 실행마다 48번, 모두 합쳐 200,000자까지입니다. 모자라면 리뷰어가 [자료 요청](modes.md#자료-보충-재질문-followup)으로 남깁니다.
- 원본 모드도 git이 아는 파일만 보여 주고 전송 금지 목록을 지킵니다. `.gitignore`된 파일은 `context`로 넘긴 것만 보입니다.
- 무엇을 읽었는지(경로 · 줄 범위 · 해시)는 호출 기록에 남고, 본문과 검색어는 남기지 않습니다.

### 작업 모드 (`Work`)

`codex_cli_work`는 사본이 아니라 HB_Chat 방의 실제 폴더에 씁니다. 쓰는 법 · 승인 · 되돌리기는 [modes.md](modes.md#작업-모드-work_main--work_revert)에 있습니다.

- 셸은 작업 폴더와 `%TEMP%`에만 쓰고 네트워크는 막힙니다. 자료 도구는 붙지 않습니다.
- 그 폴더의 `AGENTS.md`를 읽지 않습니다. 프로젝트 규칙이 필요하면 `input`에 적습니다.
- 붙인 MCP 서버의 환경 변수 값은 명령줄과 셸에 드러나지 않게 넘깁니다. 서버의 현재 폴더는 `workdir`입니다.

## 재시도

codex가 **일을 시작하기 전에** 막혔을 때만 다시 보냅니다. agy는 늘 한 번만 부릅니다.

| 종류 (`ErrorKind`) | 다시 보내나 (codex) |
|---|---|
| `Server` 모델 용량 초과 | O. 20초 뒤 |
| `RateLimit` 429 | O. 2초, 다음은 5초 뒤 |
| `Timeout` 시간 초과 | X |
| `Quota` 구독 한도 | X. 1시간 안에 같은 기록이 있으면 부르지 않습니다 |
| `Client` 모델 · 인자 · 로그인 오류 | X |
| `Canceled` 취소 · `Lost` 프로세스가 죽음 | X |
| 빈 답 | X |

- 시도마다 기록이 한 줄씩 남습니다.
- 일을 시작한 뒤에는 다시 보내지 않으므로, 한 단계는 대개 `TimeoutSeconds` 안에 끝납니다.
- 모드 단계에 `FallbackAgent`를 적으면 codex가 `Quota`일 때 그 에이전트로 한 번 다시 보냅니다. 기본 모드에는 없습니다. agy의 한도 소진은 `Client`라 넘어가지 않습니다.

끊긴 호출은 토큰을 알 수 없어 대시보드가 어림해 `≈`로 보입니다. 근거는 호출 상세에 있고, 기록 파일은 고치지 않습니다.

## 응답 검사기

빈 답만 실패이고 나머지는 경고입니다. 답은 그대로 전달하고, 그 단계 아래에 `[경고] …`를 한 줄씩 붙입니다. 대시보드에도 `경고 n`으로 보입니다.

| 검사 | 걸리는 때 |
|---|---|
| 빈 답 | 본문이 없음 (**실패**) |
| 잘림 | 제공사가 길이 상한에서 끊었다고 알림 (codex · agy는 알리지 않음) |
| 언어 이탈 | 코드를 뺀 본문에서 가나나 한자가 `ForeignScriptRatio` 이상 (5자 이상) |
| 외국어 소량 섞임 | 가나 2자 이상, 또는 한글 · 영문자에 바로 붙은 한자. 따옴표 안 · 괄호 속 한자 병기는 보지 않음 |
| 영어 문장 섞임 | 한글 없이 영어 낱말 5개 이상인 줄이 2줄 이상. 인용 · 표 줄은 보지 않음 |
| 출력 형식 절 빠짐 | 역할의 `OutputSections`만큼 `1.`~`N.` 절 제목이 없음 |

## 호출 기록의 지침 · 설정 해시 (`Provenance`)

"어떤 지침과 설정으로 실행됐나"를 나중에 확인할 수 있게 기록마다 SHA-256을 남깁니다.

| 필드 | 대상 | 원문 저장 |
|---|---|---|
| `instructionsSha256` | 에이전트에 넘긴 시스템 프롬프트 전체 | O |
| `guidelines` | 리뷰 지침 파일. 안 붙였으면 그 까닭 | O |
| `modes` | 그때의 modes.json | O |
| `appendShared` · `append` | 모델별 덧붙임 공용 · 역할별 파일 | O |
| `settings` | 적용 중이던 appsettings.json (환경 변수로 덮은 값은 빠짐) | X |

원문은 `blobs/<sha256>.txt`에 같은 내용이면 한 번만 저장합니다. 저장에 실패해도 호출은 그대로 가고 `storeErrors`에 남습니다.

## 데이터 폴더 (`%LOCALAPPDATA%\HB_Orchestration\`)

서버 · 골든 · 대시보드가 함께 씁니다. `HB_ORCH_LOG_PATH`(calls.jsonl 경로)를 주면 그 파일의 폴더로 함께 옮겨집니다 (`config-backup/` · `commit_gate/` · `work/`는 제외).

| 경로 | 내용 |
|---|---|
| `calls.jsonl` | 호출 기록. 한 줄 = 시도 한 번 |
| `blobs/` | 지침 · 모드 · 4,096바이트 이상인 프롬프트 원문 |
| `verdicts.jsonl` | 판정. `HB_ORCH_VERDICTS_PATH`로 따로 둘 수 있습니다 |
| `inflight/` | 지금 도는 호출 표시. 프로세스가 죽었으면 `Lost` 기록으로 옮깁니다 |
| `review_in/` | Codex 작업 폴더. 남은 것은 하루 뒤 다음 실행이 지웁니다 |
| `work/runs/` | 작업 모드의 기록 · diff (14일) |
| `sessions/` | 서버 프로세스마다 모드 실행 횟수 |
| `subagents/` | 검토형 서브에이전트가 돌려준 결과 원문 ([dashboard.md](dashboard.md) "서브에이전트 결과") |
| `commit_gate/` | 커밋 뒤 시험 결과 (커밋마다 한 파일) |
| `config-backup/` | publish 전 설정 백업 (최근 20개, [setup.md](setup.md#publish와-설정-파일)) |
| `dumps/` | `Debug.DumpToolResults`를 켰을 때만 |

예전 기록의 큰 프롬프트를 `blobs/`로 옮기려면 한 번 돌립니다. 원래 파일은 `calls.jsonl.bak-…`으로 남습니다. 종료 코드 1이면 옮기지 못한 것이 있다는 뜻입니다.

```powershell
dotnet <publish 폴더>\HB.Orchestration.Mcp.dll --compact-log [calls.jsonl 경로]
```

## 재시작이 필요한 경우

| 바꾼 것 | 할 일 |
|---|---|
| modes.json · appsettings.json · `prompts/` | 없음 — 다음 호출부터 반영 |
| 서버 코드 (publish) | Claude Code에서 `/mcp`로 다시 연결 ([setup.md](setup.md#publish와-실행-중인-claude-code)) |
