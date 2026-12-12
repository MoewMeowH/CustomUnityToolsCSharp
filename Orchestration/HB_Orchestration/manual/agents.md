# 에이전트 설정 (appsettings.json)

[← README](../README.md)

## 에이전트 — `appsettings.json` ("누가")

에이전트 하나 = 제공사 + 모델 + 출력 상한입니다.

- 이름은 자유입니다 (영문 · 숫자 · `_` · `-`).
- 등급별로 나눠 두면 모드에서 고르기 쉽습니다.

원본 `src/HB.Orchestration.Mcp/appsettings.json`의 에이전트 (이름 = `{회사}_{등급}_{모델 별칭}`):

| 이름 | 제공사 | 모델 | 쓰는 곳 |
|---|---|---|---|
| `gpt_high_astra` | openai | gpt-6-astra | 교체용 상위 모델 (기본 모드에는 없음) |
| `gpt_main_sol` | openai | gpt-6.1-sol | 교체용 (2026-11-21부터 기본 모드에는 없음 — 자리는 `codex_cli_sol`) |
| `gpt_high_astra62` | openai | gpt-6.2-astra | 교체용 (기본 모드에는 없음) |
| `gpt_main_sol62` | openai | gpt-6.2-sol | 교체용 (기본 모드에는 없음) |
| `gpt_mini_luna` | openai | gpt-6-luna | 교체용 (2026-11-21부터 기본 모드에는 없음) |
| `gpt_mini_luna_web` | openai-web | gpt-6-luna | 웹검색 단계 (research_main Scout · crash_main CrashSearch) |
| `gemini_high_argon` | gemini | gemini-4-argon | 교체용 (기본 모드에는 없음) |
| `gemini_main_hydrogen` | gemini | gemini-4-hydrogen | 논리 검증 · 토론 상대 · parallel · 지시서 검토 (추론 medium) |
| `gemini_high_carbon` | gemini | gemini-4-carbon | crash 분류 · preflight B · preflight_check |
| `gemini_high_neon` | gemini | gemini-4-neon | 교체용 (기본 모드에는 없음) |
| `gemini_mini_lite` | gemini | gemini-3.5-flash-lite | 가벼운 교체용 |
| `deepseek_main_flash` | fireworks | `accounts/fireworks/models/deepseek-v4p1-flash-1017` | review_high · perf_high의 두 번째 시선 (`Vision: false`) |
| `local` | local (Ollama) | `ollama list`의 모델 | 꺼 둠 (`Enabled: false`) |
| `claude_cli_opus` | anthropic-cli | claude-opus-5-5 | API 리뷰 `sub_*`의 한도 소진 대체 (기본은 `codex_cli_sol`, [claude-cli 제공사](#claude-cli-제공사-sub_-모드)) |
| `codex_cli_sol` | codex | gpt-6.1-sol | 웹검색 밖 기본 모드의 sol 자리 전부 — 리뷰 · sub_* · 반박 · 판정 · 성능 · preflight A · 지시서 검토 (ChatGPT 구독, [codex-cli 제공사](#codex-cli-제공사-sol-자리)) |
| `codex_cli_sol62` | codex | gpt-6.2-sol | 교체용 (기본 모드에는 없음) |
| `codex_cli_astra62` | codex | gpt-6.2-astra | 교체용 (기본 모드에는 없음) |
| `codex_cli_astra63` | codex | gpt-6.3-astra | 교체용 (기본 모드에는 없음, codex-cli 0.177.3 이상) |
| `codex_cli_work` | codex | gpt-6.1-sol | `work_main` 전용 — HB_Chat 방의 실제 작업 폴더에 씀 (`Work`, 780초, 1회, [작업 모드](#작업-모드-work)) |

제공사는 일곱입니다.

| 제공사 | Type |
|---|---|
| `openai` · `gemini` · `fireworks` · `local` | `openai-compatible` |
| `openai-web` | `openai-responses` |
| `anthropic-cli` | `claude-cli` |
| `codex` | `codex-cli` |

실제로 쓰는 값은 publish 폴더의 appsettings.json입니다. `list_modes` 마지막의 `에이전트:` 줄에 보입니다.

알아 둘 것:

- **`MaxOutputTokens`는 넉넉하게** (1만 이상 권장). 응답 상한인데, **추론 모델은 생각 토큰도 포함**됩니다. 낮게 잡으면 답변 없이 끝나고, 서버가 `[빈 응답]` 실패로 기록합니다. 폭주 방지용으로만 씁니다.
- 키가 없거나 설정이 틀린 에이전트는 그것만 건너뜁니다. 서버는 정상 시작하고, `list_modes`에 `(사용불가)`로 표시됩니다.
- **저장하면 바로 반영됩니다.** 서버가 호출 때마다 파일 수정 시각을 보고, 바뀌었으면 설정 · 에이전트를 다시 읽습니다. 재시작은 필요 없습니다.
  - JSON이 깨졌으면 이전 설정으로 계속 동작하고, `list_modes` · `server_info`에 경고가 뜹니다.
- 대시보드 **모드** 화면에서 추가 · 수정 · 삭제할 수 있습니다 ([대시보드](dashboard.md)). **이름을 바꾸면 그 이름을 쓰는 modes.json 단계도 같이 바뀝니다.**
- appsettings.json도 주석 없는 순수 JSON으로 둡니다. 필드 설명은 아래 표에 있습니다.

## appsettings.json 필드 (`Orchestration` 섹션)

### 경로

| 키 | 비우면 | 의미 |
|---|---|---|
| `ModesPath` | [modes.md](modes.md)의 찾는 순서 | modes.json 위치를 직접 지정 |
| `GuidelinesPath` | `REVIEW_GUIDELINES_PATH` 환경 변수 → Unity 프로젝트 루트의 `REVIEW_GUIDELINES.md` | 리뷰 지침 파일 |
| `PromptsPath` | modes.json 옆 `prompts/` | 모델별 덧붙임(외부 에이전트 실수 목록) 폴더. 원본은 `project-files/prompts`. 상대 경로는 서버 폴더 기준 |

- `GuidelinesPath`: 직접 지정한 경로(이 설정 또는 환경 변수)에 파일이 없으면, 다음 후보로 넘어가지 않고 run_mode가 `[리뷰 지침 경로 없음]`으로 거절합니다. modes.json 지정 경로와 같은 규칙입니다.
- `PromptsPath`: 지정했는데 폴더가 없으면 `[모델별 덧붙임 폴더 오류]`로 거절합니다 ([modes.md](modes.md) "모델별 덧붙임").

### 제공사 (`Providers.<이름>.*`)

| 키 | 생략하면 | 의미 |
|---|---|---|
| `Type` | — | 아래 Type 표 |
| `ExecutablePath` | `claude`는 PATH, `codex`는 npm 전역 설치 → PATH | `claude-cli` · `codex-cli` 전용. 실행 파일 절대 경로 |
| `Endpoint` | (OpenAI는 비움) | API 주소. 아래 주소 표 |
| `ApiKeyEnv` | (로컬처럼 키가 필요 없으면 생략) | API 키를 담은 **환경 변수 이름** (`OPENAI_API_KEY` · `GEMINI_API_KEY` · `FIREWORKS_API_KEY`). 키 값은 서버 프로세스가 시작될 때 물려받은 값만 보입니다 |
| `TimeoutSeconds` | SDK 기본 100초 | 요청 하나의 네트워크 타임아웃(초). 에이전트에 값이 없을 때 적용 |
| `MaxAttempts` | 2 | 한 단계의 최대 시도 횟수 (첫 시도 포함). 에이전트에 값이 없을 때 적용 |
| `PromptCache` | `ProviderDefault` | 프롬프트 캐시 방식. 아래 [프롬프트 캐시](#프롬프트-캐시-promptcache) |
| `ImageDetail` | 보내지 않음 (= 제공사 기본값) | 이미지 부분에 실을 `detail` 값 (OpenAI: `auto` · `low` · `high` · `original`) |
| `Stream` | `false` | `openai-compatible` 전용. 응답을 스트리밍으로 받아 한 응답으로 합칩니다. 원본 설정은 `gemini`에만 켭니다 — 스트리밍이 아니면 carbon · argon 출력이 32,768 토큰(추론 포함)에서 끊깁니다 |
| `StructuredOutput` | `Prompt` | 구조화 출력 요청 방식. 아래 [구조화 출력](#구조화-출력-structuredoutput) |

`ImageDetail`이 제공사 단위인 까닭: Gemini OpenAI 호환 엔드포인트가 이 필드를 문서화하지 않습니다.

**Type**

| 값 | 뜻 |
|---|---|
| `openai-compatible` | Chat Completions — OpenAI · Gemini · Fireworks · Ollama · LM Studio |
| `openai-responses` | OpenAI Responses API, 웹검색 단계용 |
| `claude-cli` | 아래 [claude-cli 제공사](#claude-cli-제공사-sub_-모드) |
| `codex-cli` | 아래 [codex-cli 제공사](#codex-cli-제공사-sol-자리) |

**Endpoint**

| 제공사 | 주소 |
|---|---|
| OpenAI | (비움) |
| Gemini | `https://generativelanguage.googleapis.com/v1beta/openai/` |
| Fireworks | `https://api.fireworks.ai/inference/v1` |
| Ollama | `http://localhost:11434/v1` |
| LM Studio | `http://localhost:1234/v1` |

### 에이전트 (`Agents[].*`)

| 키 | 생략하면 | 의미 |
|---|---|---|
| `Name` | — | 에이전트 이름 (영문 · 숫자 · `_` · `-`, 64자 이내). modes.json의 `Agent`가 이 이름을 가리킵니다 |
| `Provider` | — | 위 `Providers`의 이름 |
| `Model` | — | 제공사의 모델 ID |
| `MaxOutputTokens` | 제한 없음 | 응답 상한 |
| `TimeoutSeconds` | 제공사 값 → SDK 기본 100초 | 요청 하나의 네트워크 타임아웃(초). 긴 응답을 쓰는 모델(sol 등)만 길게 잡을 때 씁니다. 대시보드 에이전트 표의 "타임아웃(초)" 칸 |
| `MaxAttempts` | 제공사 값 → 2 (= 최대 1회 재시도) | 한 단계의 최대 시도 횟수 (첫 시도 포함, 1~5). 아래 [재시도](#재시도) |
| `Enabled` | 켬 | `false`면 끕니다 |
| `MaxTurns` | 40 | `claude-cli` 전용. 도구 턴 상한 (`--max-turns`) |
| `MaxBudgetUsd` | 없음 | `claude-cli` 전용. 실행 1회 비용 상한 USD (`--max-budget-usd`). CLI 추정 기준이라 한 응답만큼 넘을 수 있습니다 |
| `Vision` | `true` | 이미지 입력을 받는 모델인지. `false`인 에이전트가 낀 모드에 `images`가 오면 실행 전에 거절합니다 |
| `StructuredOutput` | 제공사 값 → `Prompt` | 아래 [구조화 출력](#구조화-출력-structuredoutput) |
| `ReasoningEffort` | 보내지 않음 | 추론 강도. 아래 [추론 강도](#추론-강도-reasoningeffort) |
| `Work` | 끔 | `true`면 작업 모드(`Work` 모드, `work_main`) 전용 에이전트 — codex 제공사만, 시도는 1회로 고정. Work 에이전트는 작업 모드에서만, 작업 모드는 Work 에이전트만 씁니다 (교체 `agents`도 같은 규칙). 아래 [작업 모드](#작업-모드-work) |

### 프롬프트 캐시 (`PromptCache`)

OpenAI Chat Completions 전용입니다. 다른 제공사에는 넣지 않습니다 (모르는 필드 오류가 날 수 있습니다).

| 값 | 동작 |
|---|---|
| `ProviderDefault` (생략) | 손대지 않습니다. OpenAI는 입력 전부를 캐시에 쓰고, 쓰기분을 입력의 1.25배로 청구합니다 |
| `Off` | 쓰지 않습니다. 읽기 할인도 없습니다 |
| `Context` | 첨부 자료가 약 3,000자 이상이면 그 끝에만 저장 지점을 둡니다. 짧으면 `Off`와 같습니다 |

캐시는 30분 보관됩니다.

- 같은 첨부로 30분 안에 다시 물으면 첨부 부분이 0.05배(sol)로 읽힙니다.
- 30분이 지나 다시 쓰면 그 1회는 1.25배입니다.

### 구조화 출력 (`StructuredOutput`)

역할에 `Output`이 있을 때 구조화 출력을 어떻게 요청할지 정합니다. 순서는 **에이전트 → 제공사 → `Prompt`** 입니다.

| 값 | 동작 |
|---|---|
| `Prompt` | 시스템 프롬프트에만 JSON 형식을 적습니다 |
| `Schema` | 거기에 `response_format: json_schema`(strict)까지 보내 강제합니다 |

- 모델이 `Schema`를 지원하지 않으면 400 → 그 단계가 실패합니다. 자동으로 `Prompt`로 다시 보내지 않으니, 이 값을 `Prompt`로 바꿉니다.
- 기본 설정: 제공사 단위로는 `openai`만 `Schema`, 에이전트 단위로는 `gemini_high_argon` · `gemini_high_carbon` · `gemini_high_neon` · `deepseek_main_flash` · `codex_cli_*`도 `Schema`입니다 (codex-cli는 `--output-schema`로) ([modes.md](modes.md) "구조화 출력").

### 추론 강도 (`ReasoningEffort`)

값: `none` · `low` · `medium` · `high` · `xhigh` · `max` (대소문자 무시).

- **에이전트 전용**입니다. 같은 제공사라도 모델마다 받는 값이 달라 제공사 기본값은 없습니다.
- 비우면 보내지 않는다 = 제공사 · 모델 기본값.
- 목록에 없는 값이면 그 에이전트를 건너뜁니다.
- `max`는 codex-cli · claude-cli 에이전트만 받습니다. 그 밖의 제공사에 주면 설정은 그 에이전트를 건너뛰고, `run_mode` 덮어쓰기 · 대시보드 저장은 오류로 돌려줍니다 (MEAI에 max 값이 없어 API로는 보내지 않음).
- 나가는 필드: Chat Completions는 `reasoning_effort`, Responses(openai-web)는 `reasoning.effort`.

덮어쓰기:

- 실행마다 `run_mode`의 `reasoning`으로 덮어씁니다 (`"에이전트=강도"` · `"*=강도"`, 에이전트는 `agents` 교체 뒤 이름).
- 골든은 `--reasoning`으로 덮어씁니다.
- followUp은 원래 호출 값을 그대로 씁니다.

**주의**: 추론 토큰도 `MaxOutputTokens` 안에 들어갑니다. 강도를 올리면 상한에 닿아 본문 없이 끝날 수 있습니다. 원본 설정의 sol · argon · deepseek는 64,000입니다.

어디서 보나:

- 호출 기록 `ReasoningEffort`에 실제로 보낸 값이 남습니다.
- `list_modes` 에이전트 줄에 설정 값이 보입니다.
- 대시보드 에이전트 편집에서도 고칩니다.

제공사별 받는 값:

| 제공사 | 받는 값 |
|---|---|
| OpenAI gpt-6.1-sol | low~xhigh (none · minimal은 400, 기본 medium) |
| Gemini OpenAI 호환 | low~high (xhigh 매핑 없음, 3.x · 4는 끌 수 없음) |
| Fireworks | low~xhigh · none (모델별 기본값 문서 없음) |
| codex-cli gpt-6.3-astra | low~max (none은 서버가 먼저 막음, 기본 medium) |
| claude-cli | low~max (none은 서버가 먼저 막음) |

**Gemini OpenAI 호환의 특이점**

- **강도를 비우면 모델 기본값으로 돕니다** (공식 문서: carbon · argon · 3.8-flash는 medium, hydrogen은 high). 골든 리뷰 사례로 잰 추론 토큰 (2026-11-15):

  | 모델 | 비움 | medium |
  |---|---|---|
  | gemini-3.8-flash (9건) | 142,482 | 117,618 |
  | gemini-4-hydrogen (9건) | 132,388 | 65,937 |
  | gemini-4-carbon (8건) | 139,408 | 136,441 |
  | gemini-4-argon (1건) | 0 | 0 |

  - argon은 비움 · medium 모두 추론 토큰이 잡히지 않았고, high를 명시한 호출에서만 잡혔습니다 (2026-10-25, 2,440 · 6,265).
- 추론 토큰을 usage의 `total_tokens`에만 넣습니다. 그래서 서버는 Gemini 제공사(엔드포인트 generativelanguage.googleapis.com)에서만, 추론 칸이 없고 total > prompt + completion이면:
  - 그 차이를 `ReasoningTokens`로 기록하고
  - `OutputTokens`에 더합니다 (비용이 출력 단가로 잡힙니다).
- **crash_main 분류 · preflight B · preflight_check는 `gemini_high_carbon`입니다 (2026-11-15부터, 그 전에는 `gemini_high_argon`).** ReasoningEffort가 비어 있어 모델 기본값(medium)으로 추론합니다.
  - carbon은 추론이 길어질 수 있습니다: 골든 리뷰 사례 하나에서 추론 30,726 토큰 · 373초 (제공사 `TimeoutSeconds` 600초가 호출 전체 상한).
  - `gemini_high_argon`은 교체용으로 남겼습니다. ReasoningEffort가 비어 있어 추론 토큰이 잡히지 않습니다 (위 표). high를 명시하면 비용 약 6배 · 시간 약 10배입니다.
  - 에이전트 이름은 호출 기록(provenance)과 이어져 있어 그대로 둡니다.
  - appsettings 에이전트의 `Note` 칸에도 같은 설명이 있습니다. `Note`는 서버가 읽지 않는 메모 칸이고, 주석과 달리 대시보드 저장 때 지워지지 않습니다.

### 예산 · 첨부 · 이미지

| 키 | 기본값 | 의미 |
|---|---|---|
| `Budget.FreeProviders` | `local` | 대시보드 비용 집계 · 오늘 사용량에서 뺄 제공사 |
| `Budget.MaxInputChars` | 350,000 | `run_mode` 입력 최대 글자 수 (input + `context` 첨부 합계) |
| `Context.MaxRanges` | 30 | `context` 범위 개수 상한 |
| `Context.MaxFileBytes` | 2,000,000바이트 | 읽기 전에 확인하는 파일 크기 상한 |
| `Context.DenyPatterns` | (내장 목록) | 외부로 보내지 않을 파일 glob **추가분** |
| `Context.WriteDenyPatterns` | (내장 목록) | save_result가 쓰지 않을 파일 glob **추가분** (쓰기에만 적용) |
| `Context.ExtraRoots` | 비어 있음 | 프로젝트 루트 밖에서 `context`로 **읽을** 수 있는 추가 루트 (`이름 → 절대 경로`). [modes.md](modes.md) "추가 루트" |
| `Images.MaxCount` | 20 | `run_mode` `images` 장수 상한 |
| `Images.MaxBytes` | 2,000,000 | 장당 바이트 상한 |
| `Images.MaxDimension` | 1024 | 긴 변 px 상한 |

- `Budget.FreeProviders`: 설정 값은 기본값 뒤에 **덧붙습니다**. 그래서 `local`은 항상 빠집니다 (`[]`로 써도 마찬가지).
  - 예전 키 `DailyTokenLimit` · `DailyCostLimitUsd`(하루 토큰 · 비용 상한)는 없어졌습니다. 남아 있어도 무시합니다.
- `Budget.MaxInputChars`: Debate는 토론자가 매 턴 요청 전체를 받으므로 비용이 턴 수만큼 곱해집니다.
- `Context.DenyPatterns`의 내장 목록은 항상 적용됩니다:
  ```
  .env  .env.*  *.pem  *.key  *.p8  *.p12  *.pfx  *.keystore  *.jks
  *.mobileprovision  *.provisionprofile  credentials*  secrets*  .git/**  **/.git/**
  ```
- `Context.WriteDenyPatterns`: 내장 쓰기 금지 목록(실행 · 설정 파일, [modes.md](modes.md) save_result 절)과 `DenyPatterns`는 항상 적용됩니다.
- 이미지:
  - 서버는 이미지를 줄이지 않습니다. 상한을 넘으면 거절합니다. 축소는 `image_prep.py shrink`로 합니다.
  - 이미지는 `MaxInputChars`에 들어가지 않습니다. 토큰은 실제 사용량으로 비용에 잡힙니다.

### 응답 검사 · 기록 · 기타

| 키 | 기본값 | 의미 |
|---|---|---|
| `ResponseChecks.ExpectedLanguage` | `ko` (검사 켬) | 기대하는 응답 언어. 지금은 `ko`만 지원. `""`이면 끕니다. 아래 [응답 검사기](#응답-검사기) |
| `ResponseChecks.ForeignScriptRatio` | 0.02 (2%) | 코드 블록을 뺀 본문에서 일본어 가나 비율, 또는 한자 비율(중국어)이 이 값 이상이면 경고 |
| `Debug.DumpToolResults` | `false` | `true`면 `run_mode`가 반환하는 문자열을 그대로 `%LOCALAPPDATA%/HB_Orchestration/dumps/`에 남깁니다 |
| `Records.BlobFolder` | `calls.jsonl` 옆 `blobs/` | 원문 저장 폴더. 상대 경로면 `calls.jsonl` 폴더 기준. 아래 [Provenance](#호출-기록의-지침--설정-해시-provenance) |
| `Records.MaxReasonChars` | 500 | `run_mode`의 `reason` 글자 수 상한 (0 = 무제한) |
| `Records.MaxOwnReviewChars` | 30,000 | `run_mode`의 `ownReview` 글자 수 상한 (0 = 무제한) |
| `Records.StoreSettingsText` | `false` | 서버 설정(`appsettings.json`) 원문도 저장할지. `false`면 해시와 키 패턴 검사 결과만 |
| `WorkOrders.Folder` | (비움) | `/work-order`가 지시서를 남길 폴더 (프로젝트 루트 기준 상대 경로) |
| `Pricing.KrwPerUsd` | (비움) | 1달러당 원. 비우면 대시보드는 달러만 표시 |
| `Pricing.Models.<모델 ID>` | — | 모델 단가. 아래 [단가](#단가-pricing) |

- `Debug.DumpToolResults`: 조사용입니다. 결과가 Claude에게 가는 동안 바뀌는지 가를 때 쓰고, 끝나면 끕니다.
- `Records.BlobFolder`에 저장하는 원문: 시스템 프롬프트 · 지침 · modes.json · 설정 · 4,096바이트 이상 프롬프트.
- `Records.MaxReasonChars` · `MaxOwnReviewChars`: 넘으면 잘라 쓰지 않고 거절합니다 (실행 횟수 차감 없음).
- `Records.StoreSettingsText`: `true`여도 키 패턴이 보이면 저장하지 않습니다.
- `WorkOrders.Folder`:
  - 값이 있으면 `list_modes` 끝에 `지시서 폴더: …` 줄이 붙습니다.
  - 비우면 줄이 없고, 명령은 `docs/work-orders/`를 씁니다.
  - 절대 경로 · `..` · `@이름`은 `[주의]`로만 표시합니다.
  - **서버는 이 폴더에 쓰지 않습니다** (지휘자가 직접 씁니다).

### 단가 (`Pricing`)

`Pricing.Models.<모델 ID>`의 칸 (USD / 1M 토큰):

| 칸 | 비우면 | 뜻 |
|---|---|---|
| `InputPerMillion` | — | 입력 |
| `CachedInputPerMillion` | 입력과 같음 | 캐시 읽기 |
| `CacheWritePerMillion` | 입력과 같음 | 캐시 쓰기. OpenAI GPT-5.6 이후는 입력의 1.25배. 쓰기 토큰은 호출 기록 `CacheWriteTokens` |
| `OutputPerMillion` | — | 출력 |
| `WebSearchPerThousand` | — | 웹검색 단계를 쓰는 모델만. 1,000회당 USD |

- 키는 에이전트 이름이 아니라 **모델 ID**(기록에 남는 값)입니다.
- 지금 안 쓰는 예전 모델도 남겨 두면 예전 기록의 비용이 계속 계산됩니다.
- 단가는 **실효 단가**(할인 후 실제로 내는 값)로 둡니다.
  - 예: `gemini-4-argon`은 $2 / 캐시 $0.10 / $10 (11-30까지 소개 가격, 12-01부터 $4 / $20).
  - Gemini 콘솔 SKU 금액은 정가($4 / $20)로 집계되고, 50% 할인은 '절감'에서 상계됩니다. 그래서 청구 대조는 SKU 금액이 아니라 할인 후 금액이나 크레딧 사용분과 합니다.

**단가가 바뀌면** 위 칸(처음 단가)을 고치지 말고 `Changes[]`에 항목을 더합니다. 기록 시각 기준으로 그때 단가가 적용됩니다. 칸을 고치면 지난 호출 비용까지 새 단가로 다시 계산됩니다.

```json
"Changes": [
  { "From": "yyyy-MM-dd", "<바뀌는 칸>": …, "Note": "…" }
]
```

- `From`은 UTC 0시부터입니다. 바뀌는 칸만 넣습니다.
- 날짜 형식 오류 · 같은 날짜 중복 · 단가 칸 없음 · 음수는, 서버가 설정을 읽을 때 경고만 합니다.
- 대시보드 모드 화면은 처음 단가만 고칩니다. `Changes`는 파일에서 직접 고칩니다.

누가 쓰나: 서버는 비용 계산에 쓰지 않습니다 (설정을 읽을 때 `Changes` 문제만 경고). 대시보드 비용과 골든 실행 전 비용 추정이 씁니다.

## claude-cli 제공사 (`sub_*` 모드)

검토형 서브에이전트(self-reviewer 등)를 Claude Code 구독 대신 **Anthropic API 키**로 돌립니다. 2026-11-04부터 `sub_*`의 기본은 `codex_cli_sol`(Codex 구독)이고, 이 제공사는 Codex 한도 소진 때의 대체(`FallbackAgent`)입니다.

- 서버가 `claude --safe-mode --restricted --strict-mcp-config -p`를 읽기 전용 에이전트로 띄웁니다.
- claude-cli로 돌 때 `sub_self` · `sub_perf` · `sub_security`는 작업 폴더가 저장소 사본입니다 (모드의 `RepoCopy`). 사본 목록은 `git ls-files --cached --others --exclude-standard` — 추적 파일과 `.gitignore` 밖 새 파일입니다. 에이전트가 Glob · Grep으로 찾아 Read로 읽습니다. `sub_direction`은 지휘자가 넘긴 파일만 받습니다. (Codex로 돌 때는 단계의 `CodexMaterial`을 따릅니다 — sub_* 넷 모두 `Repository`.)
- 사본에서 빼는 것: `.gitignore` 대상 · 이진 · 큰 파일, 지시 · 규칙 · 계획 문서 · `docs/preflight`, `DenyPatterns`, 비밀 모양 이름(`.mcp*.json` · `.mcp*.json.*`(백업) · SSH 키 `id_rsa*` 등 · `*.ppk` · `.npmrc` · `.netrc` · `.git-credentials` · `*.tfstate` · `*.har` · `*.log` · `appsettings.*.json` · `google-services.json` · 이름에 secret · token이 든 설정 파일). 코드 · 에셋 안에 박힌 비밀은 이름으로 거르지 못합니다. 더 빼려면 `Context.DenyPatterns`에 넣습니다.
- diff에 든 파일이 사본에서 빠지면 결과 끝에 `(사본에서 뺀 변경 파일: …)`이 붙습니다. 전체를 보게 하려면 그 파일을 `context`로 넘깁니다.
- **`--bare`는 쓰지 않습니다.** `--tools`에 Glob · Grep을 줘도 Read만 나옵니다 (Claude Code 2.1.312).

모드 · 에이전트:

| 항목 | 값 |
|---|---|
| 모드 | `sub_self` · `sub_perf` · `sub_security` · `sub_direction` |
| 역할 | `SubSelf` · `SubPerf` · `SubSecurity` · `SubDirection` = 각 검토형 서브에이전트 정의 본문 (읽는 것만 작업 폴더 · Read 기준) |
| 에이전트 | 기본 `codex_cli_sol` · 한도 소진 대체 `claude_cli_opus` 공용 = claude-opus-5-5 · effort medium · MaxTurns 40 · MaxBudgetUsd 2 · 재시도 없음 (제공사도 MaxAttempts 1) |

`sub_*`는 `/self-review`의 기본입니다. `/cross-review`(main · high) 2단계와 `perf_*` ownReview는 외부 쪽 sol도 Codex라 기본이 서브에이전트입니다. 서브에이전트는 `/self-review sub …`로 고르거나 한도 · 크레딧이 소진됐을 때도 씁니다.

### 실행

```
claude --safe-mode --restricted --strict-mcp-config -p --no-session-persistence --output-format json
  --model <Model> --effort <ReasoningEffort> --max-turns <MaxTurns> [--max-budget-usd <MaxBudgetUsd>]
  --permission-mode dontAsk --tools Read,Glob,Grep
  --settings <폴더 밖 읽기 막음 · 훅 끔>
  --append-system-prompt-file <역할 + 출력 형식 + 공통 규칙 + 지침>
```

사용자 프롬프트는 stdin, 작업 폴더는 [아래](#작업-폴더).

플래그를 고른 까닭:

- `blockReadsOutsideWorkingDirectories`는 상대 · 절대 경로 모두 폴더 밖 읽기를 거절합니다.
- `--restricted`는 사용자 · 프로젝트 · 로컬 설정 파일을 무시하고, `--settings`만 적용하고, 파일 도구를 작업 폴더로 제한합니다.
- `--safe-mode`는 CLAUDE.md · 스킬 · 플러그인 · 훅 · MCP · 커스텀 명령을 끕니다. `--strict-mcp-config`는 MCP 서버를 하나도 붙이지 않게 합니다.
- 훅은 `--settings`의 `disableAllHooks`로도 끕니다.
- `claude -p`는 세션 기록(소스 사본 포함)을 `~/.claude/projects`에 남깁니다. `--no-session-persistence`로 끕니다.

실행 파일 찾기:

- `ExecutablePath`(절대 경로만) 또는 PATH의 **절대 경로 항목에서만** `claude.exe`를 찾습니다.
  - 까닭: 상대 이름을 넘기면 Windows가 서버의 현재 폴더(프로젝트 루트)를 먼저 찾아, 거기 놓인 claude.exe가 키를 받을 수 있습니다.
- npm 설치본(claude.cmd)은 찾지 않습니다. 그런 PC는 `ExecutablePath`에 실행 파일을 넣습니다.

### 과금 · 키

- 자식 프로세스에만 `ANTHROPIC_API_KEY` = `ApiKeyEnv`(기본 `HB_REVIEWER_API_KEY`) 값을 줍니다.
- 자식 환경에서 지우는 것:
  - `ANTHROPIC_AUTH_TOKEN` · `CLAUDE_CODE_OAUTH_TOKEN` · 클라우드 제공사 플래그 · `ANTHROPIC_BASE_URL`
  - 키를 담은 원래 변수
  - 이름이 `_API_KEY` · `_ADMIN_KEY` · `_TOKEN` · `_SECRET`으로 끝나는 변수 (다른 제공사 키)
- 설정 · 실행 기록(record의 ToString)에 키 값은 찍히지 않습니다.
- 키가 비어 있으면 서버가 시작하지 않습니다. 틀린 키는 구독으로 넘어가지 않고 실패합니다 (Claude Code 2.1.312).
- `ApiKeyEnv`에 `ANTHROPIC_API_KEY`를 쓰면 에이전트를 건너뜁니다. 사용자 환경 변수로 두면 Claude Code 자체가 API 과금으로 바뀌기 때문입니다.
- 제공사에 `MonthlyCreditUsd` · `CreditResetDay`(매달 1~28, 비우면 1일)를 넣으면 대시보드 첫 화면 플랫폼 표에 지난 갱신일부터의 사용량이 크레딧 대비로 보입니다. 호출 기록으로 센 값이고 서버 동작에는 쓰지 않습니다.

키는 각 프로젝트 `.mcp.json`의 `env`로 넘깁니다.

```json
"env": { "HB_REVIEWER_API_KEY": "${HB_REVIEWER_API_KEY:-}" }
```

환경 변수를 새로 넣었으면 Claude Code(백그라운드에 남은 claude 프로세스 포함)를 모두 끄고 다시 켜야 MCP 서버가 값을 받습니다. /mcp 재연결만으로는 옛 환경 그대로입니다.

### 작업 폴더

- 서버가 `<데이터 폴더>/review_in/<임의>/`에 `context`가 가리키는 파일을 **파일 전체**로, 상대 경로 그대로 복사합니다.
  - 경로 규칙 · 추가 루트 `@이름/` · 전송 금지 · 파일 크기 상한은 첨부와 같습니다.
  - 합계 4,000,000바이트 상한.
- 프롬프트의 첨부 절에는 본문 대신 두 목록만 들어갑니다:
  - **파일 목록** (경로 · SHA-256 앞 12자 — 기록에 남아 나중에 대조)
  - "이번 검토의 중심" (경로:줄)
- 본문을 보내지 않으므로 모드 입력 상한(MaxInputChars)은 input에만 적용합니다.
- context가 없으면 실행하지 않습니다 (claude-cli). codex-cli는 아래 "자료 방식"을 따릅니다.
- API 제공사 단계와는 한 모드에 섞을 수 있습니다 — 단계마다 입력 · 호출 정보를 따로 만들고, API 단계에는 작업 폴더를 싣지 않습니다. claude-cli와 codex-cli는 폴더 모양이 달라 한 모드에 섞지 않습니다.
- claude-cli는 images · followUp을 받지 않습니다.

**정의 색인** (`DefinitionIndex`): claude -p가 Read만 주므로, 파일 목록에 줄 수와 정의 위치를 붙입니다.

```
정의: class X 12 · Run() 40 · …
```

- 대상: C# · Python · Markdown · JSON 얕은 키 · PowerShell. 줄 단위 정규식이라 대략의 위치입니다.
- 파일당 80개 · 전체 2만 자 · 1MB 이하 UTF-8 파일만.

### 결과

- CLI JSON의 `result`가 응답입니다.
- 토큰: 입력 = 캐시 안 됨 + 캐시 쓰기 + 캐시 읽기. 캐시 읽기 · 쓰기는 따로 기록합니다.
- 단가 `claude-opus-5-5`: 입력 4 / 읽기 0.2 / 쓰기 5 / 출력 20.
- usageRaw에 CLI 원문을 남깁니다 (본문 제외: `total_cost_usd` · `num_turns` · `permission_denials` …).

실패 처리:

| 상황 | 처리 |
|---|---|
| `error_max_turns` · `error_max_budget_usd` · refusal | 재시도 없는 실패. 이때도 결과 JSON의 토큰 · usageRaw를 실패 기록에 남겨 비용에서 빠지지 않습니다 |
| "credit balance" 문구 | 상태 코드와 상관없이 Quota |
| 429 · 5xx | [재시도](#재시도) 규칙대로 |
| CLI가 입력을 읽기 전에 끝남 (인자 오류 · 판 변경) | 네트워크 오류가 아니라 CLI 출력으로 실패를 남깁니다 |
| 추론 강도 `none` | 거절 (Opus 5.5는 thinking을 끌 수 없음) |
| 결과 JSON에 `permission_denials`가 있음 | `[경고] claude-cli 도구 사용 N건이 거절됨` |
| 결과에 `result` · `usage`가 없음 | CLI 판이 바뀐 것으로 보고 실패 |

시간: 에이전트 · 제공사 `TimeoutSeconds`(없으면 15분)를 넘으면 프로세스 트리를 끝내고, 종료를 기다린 뒤(작업 폴더 잠김 방지) Timeout으로 남깁니다.

### 크레딧 소진 대체

- claude-cli 단계는 그 제공사의 최근 판정 가능한 기록(성공 또는 Quota)이 1시간 안의 Quota면, 호출 없이 `[실패] Quota (최근) …`를 돌려줍니다. 지휘자는 서브에이전트로 대신합니다.
- 1시간 뒤에는 한 번 시도합니다.
  - 까닭: 계속 막으면 성공 기록이 생기지 않아, 크레딧을 채워도 풀리지 않습니다.
  - 크레딧이 없을 때 실패 호출은 비용 0입니다. 충전 뒤 최대 1시간이면 풀립니다.
- 대시보드 첫 화면:
  - `API 리뷰(sub_*) 이번 달 N회 · $X` (claude-cli 제공사 기준, 단가 없는 기록은 건수로)
  - 마지막 판정 가능한 기록이 Quota면 `크레딧 소진 — 서브에이전트로 대체 중` (1시간이 지났으면 `다음 호출에서 다시 시도`)
- 절차는 `/self-review` 명령 파일 "API 리뷰".

### ownReview로 쓸 때

`/cross-review` 2단계 · `perf_*`에서:

- 응답 본문(`## 지적`부터)만 넣습니다.
- reason 태그는 `[ownReview:sub_self]` · `[ownReview:sub_perf]` · `[ownReview:sub_self+sub_security]`.
- H4 훅이 읽은 파일을 작업 폴더 기준 상대 경로로 검사합니다.

## codex-cli 제공사 (sol 자리)

외부 에이전트의 sol 자리(웹검색 단계 밖)를 OpenAI API 대신 **Codex CLI + ChatGPT 구독 로그인**으로 돌립니다 (2026-11-21부터 — 처음은 `review_main`만). 코드 리뷰 단계는 리뷰어가 저장소 사본에서 정의 · 호출부를 직접 찾아 읽습니다 (지휘자가 고른 첨부에 갇히지 않게). 판정 · 설계 단계는 첨부 본문을 받습니다 — 아래 "자료 방식".

### 실행

```
codex exec --json --ephemeral --ignore-user-config
  -c windows.sandbox="unelevated" -c web_search="disabled" -c forced_login_method="chatgpt"
  -c tool_output_token_limit=120000
  -s read-only --skip-git-repo-check -C <작업 폴더> [-i <그림> …] -m <Model>
  --disable apps · plugins · remote_plugin · browser_use · browser_use_external · computer_use · in_app_browser · multi_agent · image_generation
  -c model_reasoning_effort=… -c developer_instructions=<시스템 프롬프트>
  [--output-schema <구조화 출력 스키마>] -
```

- 사용자 프롬프트는 stdin.
- 한 턴만 돕니다. assistant 메시지는 거절합니다 — 토론 · followUp은 앞 기록을 user 글에 합쳐 새로 부릅니다.

플래그를 고른 까닭:

- `--ignore-user-config`: `~/.codex/config.toml`의 MCP 서버 · 훅이 붙지 않게 합니다. 그래서 샌드박스도 인자로 고릅니다 (MXC는 git이 작업 폴더로 chdir 하지 못합니다).
- `--ephemeral`: `~/.codex/sessions`에 명령 출력(소스 사본)이 든 기록을 남기지 않습니다.
- `tool_output_token_limit`: 명령 출력이 모델에 갈 때의 상한입니다. 기본 약 1만 토큰에서 가운데가 잘립니다. 이 값만으로는 풀리지 않고, 작업 폴더 안내대로 모델이 바깥 `// @exec:` 첫 줄과 안쪽 `max_output_tokens`도 함께 올려야 합니다 (0.165.0 실측, 내부 도구 형식이라 판이 바뀌면 다시 확인합니다).
- 시스템 프롬프트는 명령줄로 가서, 2.4만 자를 넘으면 실패합니다.

실행 파일 찾는 순서 (`codex.cmd`는 쓰지 않습니다):

1. `ExecutablePath` (절대 경로)
2. npm 전역 설치의 네이티브 `codex.exe` (`%APPDATA%\npm\node_modules\@openai\codex\…\vendor\<triple>\bin`)
3. PATH의 절대 경로 항목

### 과금 · 키

- `ApiKeyEnv`를 두면 설정 오류입니다.
- `forced_login_method="chatgpt"`라서, 저장된 인증이 API 키여도 쓰지 않습니다.
- 인증은 `CODEX_HOME`(`~/.codex/auth.json`).
- 자식 환경은 **허용 목록**(`CodexCliChatClient.KeptEnvironment` — PATH · SystemRoot · TEMP · USERPROFILE · APPDATA · CODEX_HOME · 프록시 등)만 남기고 모두 지웁니다.
  - 까닭: API 과금으로 넘어가거나, 셸 명령(`Get-ChildItem Env:`)으로 비밀이 모델 문맥에 들어가지 않게.
  - git ls-files · `--version`도 같은 환경에서 돕니다.
- 제공사 `codex`는 `Budget.FreeProviders`에 있어 비용 0이고 사용량 집계에서 빠집니다. 대신 구독 한도(5시간 · 주간)를 씁니다. `exec --json`에는 한도 %가 없어 기록하지 않습니다.

### 작업 모드 (`Work`)

`Work: true` 에이전트(`codex_cli_work`)는 읽기 전용 사본이 아니라 **HB_Chat 방의 실제 작업 폴더**에서 쓰기 셸로 돕니다. 승인 · 스냅샷 · 되돌리기 흐름은 [modes.md](modes.md) "작업 모드". 위 "실행"과 다른 인자:

```
-s workspace-write -C <workdir> -c sandbox_workspace_write.network_access=false -c project_doc_max_bytes=0
-c mcp_servers.<이름>.command=… .args=[…] .required=true .default_tools_approval_mode="approve" [.startup_timeout_sec=…] [.env_vars=[이름…]]
[-c shell_environment_policy.exclude=[서버 env 이름…]]
```

- 셸 쓰기는 workdir 안과 %TEMP%(Codex 기본 허용)만, 네트워크 없음. 자료 도구(`hb_evidence`) · 셸 읽기 안내는 붙지 않습니다.
- `project_doc_max_bytes=0`: `--ignore-user-config`여도 Codex는 git 루트부터 workdir까지의 `AGENTS.md`를 읽습니다 (0.174.0 실측). 방의 규칙 사본(지휘자용)이 역할 프롬프트와 부딪히지 않게 끕니다 — 프로젝트 규칙이 필요하면 지휘자가 input에 적습니다.
- MCP 서버의 현재 폴더는 workdir입니다 (0.174.0 실측). args에 상대 경로를 쓰는 서버는 workdir이 방 루트가 아니면 못 뜰 수 있습니다.
- 붙일 MCP 서버는 방에서 켠 stdio 서버 중 지휘자가 고른 것만 (`unity` · `hb-orchestration` · `hb-chat` 제외). 서버는 Codex 샌드박스 밖에서 돌고 서버 도구는 묻지 않고 허용됩니다.
- 서버 env 값은 인자에 넣지 않습니다 — 자식 환경(허용 목록 + 서버 env)에 넣고 인자에는 이름만(`env_vars`), 셸 환경에서는 그 이름을 뺍니다(`shell_environment_policy.exclude`).
- 명령줄이 30,000자를 넘으면 띄우기 전에 거절합니다.
- 시간 초과 · 취소면 Job째 끝내고 프로세스가 모두 끝났는지 5초까지 확인합니다. 확인하지 못하면 after 스냅샷을 "불완전"으로 적고 되돌리기를 막습니다.

### 실행 중 자료 도구 (`hb_evidence`)

`evidence_environment(tool)`는 설치된 `git`·`claude`·`codex`의 고정 `--version`만 실행합니다. 임의 명령·인자·실행 경로를 받지 않으며 별도 모델/API 호출을 하지 않습니다. PATH의 저장소 내부 위치는 제외하고 최소 환경·임시 작업 위치·5초·출력4096자 상한을 적용합니다. 결과는 버전 토큰·상태·UTC 시각·OS·.NET·아키텍처이며 stdout/stderr 원문·계정·설치 경로·인증 값은 반환하지 않습니다. 같은 실행 내 재조회는 캐시하고 자료 예산은 공유합니다. 환경 도구는 설치 검색 기준이므로 제공사 설정의 ExecutablePath와 다를 수 있습니다. `scope=version_only`, `behaviorVerified=false`이며 도구 가용성·격리·인증 전환을 증명하지 않습니다. 유료 동작 실험은 지휘자가 합성 자료로 `run_mode`를 명시 호출해 별도 기록합니다. 자료 도구 안에서 리뷰를 재호출하지 않습니다.

버전 실행은 원본 자료 루트를 아는 모드에서만 제공하며 사본 모드에서는 거절합니다. PATH의 빈 항목·상대 경로·원본 내부 항목을 제거하고 후보 파일과 상위 디렉터리에 symlink/junction이 있으면 거절합니다. `~` 별칭과 Windows 장치 경로도 허용하지 않습니다. 검증된 PATH만 자식에게 전달합니다. 이 경로 해석은 Git 이력 조회의 Git 선택에도 공유합니다. 링크를 쓰는 정상 설치도 unavailable일 수 있습니다. 관측 실패도 측정 시각과 함께 같은 실행 내 캐시합니다. `output_limit`는 설치 없음과 별개로 출력 상한 초과를 뜻합니다. 이 검사는 OS 실행 격리가 아니며 설치 파일과 시스템 디렉터리는 신뢰 입력입니다.

`Orchestration.Providers.codex.CodexEvidenceTools=true`이면 Codex 실행에 전용 stdio MCP를 연결합니다. 기본값은 false이고 소스 appsettings.json은 true입니다. 기존 publish 설정을 보존하는 배포에서는 해당 키를 추가해야 합니다. 실행 폴더의 MCP apphost를 절대 경로로 실행합니다. apphost가 없으면 DLL과 현재 dotnet 또는 PATH에서 찾은 dotnet의 절대 경로를 사용합니다. 기존 배포물의 DLL·런타임 설정·의존성은 함께 필요합니다. 사용자 설치 런타임용 DOTNET_ROOT 변수도 자식에 유지합니다.

- `evidence_list`: 파일 목록을 페이지로 조회합니다.
- `evidence_search`: 문자열을 검색합니다. `pathPrefix`(상대 폴더)·`extension`(예: `.cs`)으로 범위를 좁힙니다. 다음 페이지는 같은 검색어/범위와 `nextFileIndex`·`nextOffset`을 사용합니다. 한 페이지는 최대12개 hit·20개 skipped·256개 대상 파일 또는 약8MB 검사량에서 끝납니다. 실패1개마다 페이지를 끝내지 않습니다. `skipped`와 `incomplete`는 미검색 파일을 알리며 커서를 끝까지 따라가도 해당 누락은 남습니다.
- `evidence_read`: 파일을 최대 6,000자씩 읽고 다음 위치와 SHA-256을 반환합니다. maxChars(2~6,000)로 더 작게 요청할 수 있습니다. 한글과 긴 줄도 페이지로 읽습니다. Windows 경로의 대소문자 차이를 허용합니다.
- `evidence_git_history`: 원본 자료 루트가 저장소 최상위일 때 현재 허용 목록의 파일에 대해 최근20개 커밋 해시를 반환합니다. 첫 Git 조회의 HEAD에 고정되며 더 오래된 이력이 있으면 truncated=true입니다. 커밋 메시지·작성자·이전 이름 추적·삭제 파일은 제공하지 않습니다.
- `evidence_git_read`: 같은 실행의 history가 해당 경로에 반환한 커밋만 읽습니다. 일반 파일 blob만 최대2MB·엄격 UTF-8·NUL 없음 조건으로 읽고 문자 페이지·SHA-256·blob ID를 반환합니다. 임의 revision 표현식이나 다른 경로에 발급된 커밋은 받지 않습니다. 파일 도구와 같은 예산을 씁니다.

Git 조회는 디스크 허용 목록과 함께 고정 HEAD에서도 일반 파일인 경로만 받습니다. `git rm --cached` 뒤 디스크에 남은 파일은 현재 파일 읽기는 가능해도 이력 조회는 거절합니다. `--no-follow`를 명시해 저장소의 `log.follow` 설정을 무시합니다. 커밋 읽기 허용 목록은 history 응답이 문자 예산 검사를 통과한 뒤 갱신합니다. 과거 UTF-8 BOM은 본문에서 제거하되 SHA-256은 BOM을 포함한 원본 blob 바이트 기준입니다. 작업 트리의 CRLF 변환 때문에 현재 파일과 과거 blob의 해시·offset은 직접 비교하면 안 됩니다. UTF-16 Git blob은 지원하지 않습니다. Git 오류는 stderr 원문 없이 `git_ownership`·`git_not_repository`·`git_unavailable`·`git_failed`로 구분하며, 소유권 오류 때문에 safe.directory를 자동 허용하지 않습니다.

`Orchestration.Providers.codex.CodexEvidenceOriginalRoot=true`이면 자료 도구가 원본 프로젝트 루트를 읽습니다. 기본값은 false이고 소스 설정은 true입니다. 원본 루트는 ModeRunner가 정해 제공사로 전달하며 모델이 도구 인자로 바꿀 수 없습니다. 두 옵션을 모두 켜야 원본 도구가 연결됩니다. 저장소 사본을 만들지 못한 실행(git이 아님 · 상한 초과)은 원본 정책을 넘기지 않아 사본 자료 도구를 씁니다. 자료 도구 연결 시 exec 내부에 `-c features.shell_tool=false`를 전달해 명령 실행 도구를 끕니다. 그래도 실행 기록에 셸 명령(시작만 된 것 포함)이나 `hb_evidence` 밖 MCP 도구가 나오면 결과를 버리고 실패로 기록합니다 — 사후 검사라 이미 모델로 나간 출력은 되돌리지 못합니다. 자료 서버 시작 시간 상한은 60초입니다(원본 모드는 시작 때 git 목록을 만듦). `--ignore-user-config`는 유지하며 전역 config.toml에 의존하지 않습니다. CLI의 작업 위치는 기존 사본입니다. 원본 정책이 없으면 사본 자료 도구를 사용합니다.

원본 모드에서는 내장 민감 파일 패턴·사본 전용 인증 설정 패턴·`Context.DenyPatterns`를 목록·검색·읽기 전체에 적용합니다. 예를 들어 `company-auth/**`나 `*.keystore`를 프로젝트별 금지 목록에 넣습니다. 원본 목록은 사본과 같은 git 목록(추적 파일 + `.gitignore` 밖 새 파일)에서 시작합니다 — 폴더를 직접 훑지 않으므로 `.gitignore` 대상(개인 설정 · 산출물 · 사내 자료 폴더)은 보이지 않습니다. git 목록을 못 만들면 자료 서버가 시작하지 않습니다(종료 코드 3). 거기서 링크·지시 파일·계획/로그·지시서·`docs/preflight`(/preflight 단계 원문)와, 어느 깊이에 있든 빌드/Unity 캐시 이름의 폴더(`bin` · `obj` · `Library` · `Temp` · `Logs` 등 — 사본 모드는 이 이름 제외를 하지 않음)를 제외하고, 실제 읽을 때 SafePath로 다시 검사합니다. 지휘자가 `context`로 넘긴 메인 루트 경로는 `.gitignore` · 사본 제외 대상이어도 목록에 넣습니다(사본 모드와 같은 규칙, Codex 지시 · 금지 패턴은 그대로 막음 — 서버 인자 4번째 base64 JSON). 속성을 읽지 못해 건너뛴 항목 수(부모 폴더 접근 거부 등, 지워진 추적 파일은 세지 않음)는 응답의 `unreadableCount`입니다 — 파일 자체의 읽기 거부는 목록에 남고 읽을 때 오류 응답이 됩니다. Codex는 MCP 서버를 기본 허용 목록 환경으로 띄우므로, 원본 모드에서는 `XDG_CONFIG_HOME`(git 전역 무시 파일 위치)을 그 서버의 `env`로 따로 넘깁니다. 원본 목록은 최대 50,000개이며 상한에 도달하면 `inventoryTruncated=true`를 표시합니다. 목록은 시작 시 고정하므로 이후 새 파일은 다음 실행에서 보입니다. 파일 내용은 읽는 시점의 값이며 페이지 간 SHA-256이 바뀌면 같은 내용으로 간주하지 않습니다.

원본 옵션이 꺼져 있으면 기존 필터를 거친 작업 사본을 읽으며 Git 조회와 버전 실행은 거절합니다. 고정 버전 관측 외의 외부 환경·임의 진단 명령은 두 모드 모두 제공하지 않습니다. Git 읽기는 설치된 Git의 고정 log/ls-tree/cat-file/rev-parse만 사용하고 명령마다10초·출력 상한을 적용합니다 — 넘으면 git 프로세스 트리를 바로 끝냅니다. 글로벌·시스템 설정과 상속 Git 환경 변수를 제거하고 replace·hooks·fsmonitor·프로토콜·lazy fetch를 비활성화합니다. 로컬 Git 저장소 자체는 사용자가 신뢰하는 입력이라는 전제입니다. 이 도구는 별도 모델이 아니라 같은 Codex 실행이 사용하는 자료 서버입니다. 일반 서버 설정·API 키를 로드하지 않습니다. 파일명 패턴은 현재나 과거 본문에 박힌 비밀을 탐지하지 않습니다. 자료 도구가 연결되지 않는 기존 셸 실행 모드는 그대로이며 OS 권한 격리를 구현한 것이 아닙니다.

자료 도구는 실행당 48회·성공 응답 data의 JSON 합계 200,000자(UTF-16 단위)로 제한합니다. 오류·바깥 메타데이터는 문자 예산에서 제외하며 오류 호출도 횟수는 소모합니다. remainingChars는 이번 data까지 차감한 잔량입니다. 큰 응답 거절은 잔량을 없애지 않으므로 더 작게 읽을 수 있습니다. 이 제한은 기존 셸 호출에는 적용되지 않으며 전체 실행 시간 제한은 그대로입니다. 부족한 자료는 필요한 내용·판단이 막히는 이유·이미 확인한 경로를 `needsInfo`로 남깁니다. 자동 후속 리뷰는 시작하지 않습니다. 구독 사용량 감소나 자료 요청 제거를 보장하지 않습니다.

검색은 크기 상한(2MB)을 넘거나 앞 8KB에 NUL이 있는 파일을 본문을 읽기 전에 건너뛰며 `scannedBytes`에 넣지 않습니다. 검색의 형식/크기 실패는 실행 중 캐시합니다. 매번 경로 정책을 재검사하고 파일 크기·수정 시각이 같을 때만 실패 결과를 재사용하며 `cached=true`로 표시합니다. 파일이 바뀌면 다시 읽고, `retrySkipped=true`로 강제 재검사할 수 있습니다. 크기와 수정 시각까지 같은 내용 교체는 자동 감지하지 못합니다. 잠금·접근 오류 같은 일시 IO 실패는 캐시하지 않습니다. `cacheHits`·`filesExamined`·`scannedBytes`로 작업량을 확인합니다. 검색 기록에는 범위·작업량·실패 경로/캐시 여부도 남기며 검색어와 본문은 저장하지 않습니다.

파일 목록은 폴더별 링크 검사와 미리 컴파일한 금지 패턴으로 구성합니다. 실제 읽을 때는 SafePath로 다시 검사합니다. 사본 모드의 파일 수는 사본 생성기의 추적 파일 상한과 context 정책을 따르며 자료 서버가 context 추가분을 별도 2만 개 상한으로 거절하지 않습니다.

호출 기록에는 MCP 서버·도구·상태·호출 횟수와 선택된 읽기 메타데이터를 남깁니다. 상대 경로, 요청 offset/maxChars, 반환 offset·문자 수·끝 위치(끝 제외)·줄 범위·SHA-256·nextOffset·전체 문자 수로 이어 읽기를 대조할 수 있습니다. 검색은 커서와 hit의 경로/위치만, 목록은 커서와 반환 개수만 기록합니다. 본문·검색어·임의 인자·절대 경로는 저장하지 않습니다. `metadataAvailable=false`이면 CLI 결과 형식을 해석하지 못한 것이며, `outcome=error`이면 도구가 오류를 반환한 것입니다. MCP `status=completed`만으로 파일 읽기 성공으로 세지 않습니다. 기록은 최대 60건이고 넘으면 `mcp_calls_truncated=true`로 표시합니다. 도구 반환 기록은 모델의 실제 이해나 검토 완전성을 보증하지 않습니다. 작업 중 MCP 호출이 시작된 후 실패하면 전체 리뷰를 자동 재시도하지 않습니다.

도구가 켜진 입력에는 evidence_list/search/read, Git 조회 조건과 다음 페이지 커서 안내를 제공합니다. 기존 셸 읽기 안내는 도구를 연결하지 않은 실행에만 넣습니다. 감사 기록은 과거 본문도 경로·커밋·blob·SHA-256·반환 범위만 저장하며 본문·커밋 메시지는 저장하지 않습니다. 외부 CLI 실측은 별도입니다.

### 작업 폴더 (`ReviewWorkFolder` Codex 모양)

**루트가 git이면** `git ls-files --cached --others --exclude-standard`(추적 · intent-to-add · `.gitignore` 밖 새 파일)의 파일을 작업 트리 상태로 복사합니다.

- 빼는 것:
  - `.gitignore` 대상 파일 · 금지 패턴
  - Codex 지시 · 설정 자리: `AGENTS.md` · `AGENTS.override.md` · `.codex/` · `.agents/` (context로 넘겨도 뺍니다)
  - 링크 · 이진 · `MaxFileBytes` 초과
- 구현 메모: 금지 패턴은 한 번만 컴파일하고, 링크는 폴더마다 한 번 봅니다. git은 `core.fsmonitor=false`. 사본 만들기는 `Task.Run`에서 합니다.
- context 파일은 그 위에 덮어 복사합니다 (비추적 diff 포함).

**2만 파일 · 64MB를 넘거나 git이 아니면**(골든 사례 폴더 등) context 파일만 복사합니다.

**작업 폴더가 없는 호출**(골든 고정 프롬프트)은 빈 임시 폴더에서 돕니다.

프롬프트에 들어가는 것:

- context의 `.diff` · `.patch` **본문**
- 나머지 context의 "중심 (경로:줄)" 목록
- 정의 색인은 넣지 않습니다 (rg로 찾습니다).
- 읽는 법 안내: 파이프 없는 `rg -n '^' 경로`로 읽습니다. 샌드박스 PowerShell은 CP949로 내보내 `Get-Content` · 파이프를 거친 한글이 깨지고, Git Bash는 샌드박스에서 돌지 않습니다 (0.165.0 실측).

**주의**: 읽기 전용 샌드박스는 쓰기만 막습니다 — 디스크 전체를 읽을 수 있습니다. 셸 명령의 네트워크는 막힙니다.

작업 폴더의 `.codex/config.toml` · `.agents/skills`는 Codex 0.165.0에서는 적용되지 않지만, 사본에서도 뺍니다.

### 결과

- 마지막 `agent_message`가 응답입니다.
- `turn.completed` usage → 토큰 (입력 = 캐시 포함, 추론 따로).
- usageRaw = usage · thread_id · 명령 수 · 명령 목록(명령 · 종료 코드, 60개 · 300자까지, 출력 전문 없음) · `codex --version`.
- `turn.failed` · 답 없음 · usage 없음은 실패입니다.

실패 문구 분류:

| 문구 | 분류 |
|---|---|
| usage limit · usage_limit · credits_depleted | Quota |
| 429 · rate limit | RateLimit |
| not supported · invalid · 인자 오류 · 로그인 | Client |

프로세스:

- Job 객체로 자손(셸 명령)까지 묶습니다.
- 부모가 끝나고 3초 뒤 남은 자손을 끝냅니다 (파이프를 물고 남으면 읽기가 막힙니다).
- 시간 상한(`TimeoutSeconds`, 없으면 15분) · 취소면 모두 끝냅니다.

### 자료 방식 (`StepDefinition.CodexMaterial`)

codex-cli 단계가 자료를 받는 길입니다.

| 값 | 작업 폴더 | 프롬프트 | 쓰는 곳 |
|---|---|---|---|
| `Repository` (비우면 이것) | 저장소 추적 파일 사본 (+ 원본 자료 모드) | 요청 + 주목 범위 · diff 본문 | 코드 리뷰 — review_* · perf_* · sub_* · preflight_p1 |
| `Prompt` | 빈 폴더 | 요청 + 첨부 본문 (API 단계와 같음) | 문서를 다 읽어야 하는 판정 · 설계 — design_* · research · crash_check · parallel · work_order · preflight_p2 · p3 · perf |

- 입력을 보지 않는 단계(`Sees: "Previous"` 등)와 context 없는 실행도 빈 폴더입니다.
- 빈 폴더에도 자료 도구(`hb_evidence`)를 붙여 셸을 끄고 사후 검사를 겁니다 — 작업 폴더 없이 부르면 셸이 켜진 채 임시 폴더에서 돌기 때문입니다. 그래서 제공사 `CodexEvidenceTools`가 꺼져 있으면 빈 폴더 단계는 실행 전에 거절합니다. 원본 자료 정책은 넘기지 않습니다.
- 모드의 `RequireContext: true`(sub_*)는 context 없이 부를 수 없습니다.
- 다른 제공사 에이전트로 바꾼 실행에서는 이 값을 쓰지 않습니다.

### 그림 (`images`)

- user 메시지의 그림(png · jpeg)을 호출마다의 임시 폴더(작업 폴더 밖)에 쓰고 그림마다 `-i <파일>`을 되풀이합니다 (`-C` 뒤 · `-m` 앞 — `-i`는 값을 여러 개 받으므로 끝의 `-` 바로 앞에 두지 않습니다). 끝나면 지웁니다.
- 작업 폴더 밖 그림도 읽고, 2장을 순서대로 읽습니다 (codex-cli 0.170.0 실측).
- 글 · png · jpeg 밖의 내용은 거절합니다.

### followUp

- assistant 메시지를 받지 않으므로 앞 프롬프트 · 응답을 보충 글 앞에 붙여 한 user 글로 새로 부릅니다. 상한은 합친 글 길이로 잽니다.
- 보충 자료는 원래 단계의 자료 방식대로 — 저장소 방식이고 보충 context가 있으면 새 저장소 사본 + 주목 범위, 아니면 빈 폴더 + 본문 (메모만 보낼 때도 빈 폴더).
- 일반 실행과 같은 한도 소진 대기를 따릅니다 (대체 에이전트는 쓰지 않습니다).

### 한도 소진 대체 (`StepDefinition.FallbackAgent`)

2026-11-21부터 대체는 `sub_*`(→ `claude_cli_opus`)에만 있습니다. 다른 Codex 단계는 한도 소진이면 대체 없이 실패합니다 — 지휘자가 `agents`로 `codex_cli_sol=gpt_main_sol`을 골라 다시 부릅니다.

- Codex가 `[실패] Quota`면 같은 입력으로 대체 에이전트에 한 번 다시 보냅니다. context는 대체 에이전트의 길로 갑니다 (`claude_cli_opus`면 claude-cli 작업 폴더, API 에이전트면 첨부 본문).
- 최근 1시간 안에 Quota 기록이 있으면 Codex를 부르지 않고 바로 대체합니다.
- 결과 끝에 이유 줄 · 에이전트 교체 줄이 붙습니다. 실패한 호출도 기록에 남습니다.
- `agents`로 바꾼 실행에는 대체하지 않습니다.

## 재시도

SDK 자동 재시도(기본 3회, 기록에 안 남음)는 끄고 서버가 직접 재시도합니다.

| 오류 | 재시도 | 기록의 `ErrorKind` |
|---|---|---|
| 네트워크 타임아웃, 408 | O | `Timeout` |
| 429 요청 과다 | O (`Retry-After` · `retry-after-ms`를 따름, **30초를 넘으면 기다리지 않고 실패**) | `RateLimit` |
| 5xx | O | `Server` |
| 연결 실패 (응답 없음) | O | `Network` |
| 그 외 4xx (400 · 401 · 402 크레딧 부족 · 404 …) | X — 다시 보내도 같습니다 | `Client` |
| 사용자 취소 | X — 시도 기록을 남기고 중단 | `Canceled` |
| 프로세스 강제 종료 (작업 중지 · 세션 종료) | X | `Lost` (다음 정리 때, 아래 [끊긴 호출 비용 추정](#끊긴-호출-비용-추정)) |
| 빈 응답 | X — 원인이 출력 상한이라 같습니다 | — |

- 서버가 대기 시간을 알려 주지 않으면 2초 → 5초를 기다린 뒤 다시 보냅니다.
- **시도마다 calls.jsonl에 한 줄**씩 남습니다 (`Attempt` 1부터, 같은 `RunId` · `Step`). 대시보드 목록에 `시도 n/N` 배지가 붙습니다.
- `run_mode` 결과에는 `(재시도 1회 후 성공 · 1회차 Timeout)`처럼 한 줄로 알립니다.
- **한 단계의 최대 대기 ≈ 타임아웃 × 시도 횟수** (+ 시도 사이 대기). 예: 타임아웃 300초, MaxAttempts 2 → 최대 약 10분.

## 끊긴 호출 비용 추정

요청이 나간 뒤 끊긴 호출(`Timeout` · `Network` · `Canceled` · `Lost`)은 청구되지만, usage를 받지 못해 토큰이 비어 있습니다. 대시보드가 기록을 읽을 때 추정 사용량을 채웁니다 (`UsageEstimator`). 기록 파일은 그대로 둡니다.

**같은 `RunId` · `Step` · 에이전트에 성공한 시도가 있으면** 그 입력을 씁니다 (캐시 적중 0).

| 실패 종류 | 추정 |
|---|---|
| `Timeout` · `Network` | 입력 + 출력. 서버가 끝까지 생성해 청구했다고 봅니다 |
| `Canceled` · `Lost` | 입력만. 연결을 닫아 생성이 멈췄다고 봅니다 |

**성공한 시도가 없으면** 입력만 어림합니다: (프롬프트 + 지침 UTF-8 바이트) × 0.3.

- `Timeout` · `Network`은 "출력 미상"으로 표시합니다 (실제 청구는 더 클 수 있습니다).
- 웹검색 호출은 검색 결과가 입력에 붙으므로 어림이 하한이 됩니다.
- followUp · 이미지 호출의 바이트 어림은 "하한"으로 표시합니다.

**넣지 않는 것**: HTTP 상태로 거절된 실패(4xx · 5xx · `Quota` · `RateLimit`, 그리고 `Timeout`으로 분류되는 HTTP 408)는 청구되지 않는 것으로 봅니다.

- `Timeout` · `Network`에는 요청을 보내기 전 실패(연결 거부 · DNS)도 섞입니다. 기록으로는 구분할 수 없어 툴팁에 적습니다.

대시보드 표시:

- 추정 기록의 토큰 · 비용 앞에 `≈`
- 합계 옆에 "추정 $x 포함 (N건, 출력 미상 M건)"
- 청구 대조의 계산값 아래에 추정분
- 호출 상세에 근거

스트리밍(끊긴 시점까지 받은 출력을 세고, 끊으면 생성도 멈춤)은 쓰지 않습니다.

### 호출 중 표시 (`inflight/`)

프로세스가 응답 전에 죽은 호출을 `Lost`로 남기는 장치입니다.

- 요청을 보내기 직전에 `calls.jsonl` 옆 `inflight/<기록 Id>.json`(PID · 프로세스 시작 시각 · 기본 기록)을 쓰고, 시도 기록을 남긴 뒤 지웁니다.
- 정리 시점: 서버 · 골든의 매 단계 시작, 그리고 대시보드가 기록을 읽을 때. 남긴 프로세스가 끝난 표시를 `Lost` 기록으로 옮깁니다:
  ```
  [끊김] 프로세스가 응답 전에 종료됨 …
  ```
- 동시 정리: 여러 프로세스가 같이 정리해도, 표시 파일 이름을 먼저 바꾼 쪽만 옮깁니다 (`.claimed-<PID>-<시작 Ticks>-…`).
  - 차지한 채 죽은 파일은 되돌려 다시 정리합니다.
  - 주인이 죽은 쓰다 만 임시 파일(`.tmp-<PID>-<시작 Ticks>`)은 지웁니다.
- 기록 저장에 실패하면 표시를 남겨 둡니다.
- 기록 직후 죽어 같은 Id가 둘이 되면, 읽을 때 하나만 둡니다.
- 대시보드는 5초에 한 번 정리하고, 목록은 시각순으로 정렬합니다 (늦게 붙은 Lost 때문).
- 서버의 `ReadSince`는 Lost 줄을 멈출 기준으로 쓰지 않습니다.

## 응답 검사기

경고는 실패가 아닙니다 (빈 응답만 실패). 응답은 그대로 전달하고, `run_mode` 결과의 해당 단계 아래에 한 줄씩 붙입니다.

```
[경고] 응답 언어 이탈 감지 (가나 비율 10.7%, 308자)
[경고] 응답 언어 이탈 감지 (한자 비율 65.5%, 610자)
```

| 검사 | 처리 |
|---|---|
| 빈 응답 | **실패** `[빈 응답]`. 종료 이유가 길이 제한이면 MaxOutputTokens 안내 |
| 출력 상한에서 잘림 | 경고. 응답의 종료 이유가 길이 제한(`length`)일 때 |
| 언어 이탈 | 경고 (한 줄: 가나가 넘으면 가나, 아니면 한자) |
| 외국어 소량 섞임 | 경고 `[경고] 외국어 소량 섞임 (가나 63자 · 한자 26곳, 예: "…")` |
| 영어 문장 섞임 | 경고 `[경고] 영어 문장 섞임 (n줄, 예: "…")` |
| 출력 형식 절 빠짐 | 경고 `[경고] 출력 형식 절 빠짐 (3., 4. / 전체 7절)` |

검사마다 기준:

**언어 이탈**

- 본문 = 코드 블록(```` ``` ```` · `~~~`)과 인라인 코드를 뺀 것.
- 가나 비율 ≥ `ForeignScriptRatio`이고 가나 5자 이상이면 걸립니다.
- 가나가 기준 밑이면 한자(CJK 통합 · 확장 A · 호환)도 같은 기준으로 봅니다 (중국어).

**외국어 소량 섞임** — 언어 이탈 경고가 없을 때만 봅니다.

- 같은 본문에서 큰따옴표류(`"…"` · `“…”` · `「…」` · `『…』`) 안을 뺍니다.
- 걸리는 것:
  - 가나 2자 이상
  - 한글 · 영문자 · 가나에 바로 붙은 한자 덩어리 (`디렉터리를指定的하면` · `실제既存`)
- 보지 않는 것:
  - 괄호 안이 한자뿐인 한자 병기 (`주(州)` · `정적(靜的)`)
  - 띄어 쓴 한자 한 글자

**영어 문장 섞임**

- 같은 본문에서, 한글이 없고 영어 낱말 5개 이상인 줄이 2줄 이상이면 걸립니다.
- 낱말 = 첫 글자만 대문자일 수 있는 소문자 영어 낱말.
  - CamelCase · 대문자 약어 · 경로 · 밑줄 · 숫자가 든 토큰은 식별자로 보고 세지 않습니다.
- 보지 않는 줄: `>` 인용 줄 · `|` 표 줄 · 해석에 실패한 JSON 원문.

**출력 형식 절 빠짐**

- 역할에 `OutputSections`(N)가 있고 종료 이유가 길이 제한이 아닐 때 봅니다.
- 코드 밖에서 1..N 절 제목이 모두 있는지 봅니다.
- 제목 꼴: `#` · `**` · `__` 뒤 `N.` · `N)` (함께 와도 됨).
  - 이 꼴이 한 줄이라도 있으면 그 꼴만 보고, `1.` 제목과 같은 단계만 셉니다.
  - 없으면 맨 앞부터 쓴 `N. 제목`을 봅니다 (첫 `—` · `:` 앞 제목 부분 40자 이하).
- 상한 전에 모델이 스스로 멈춘 응답(종료 이유 `stop`)을 잡습니다.

그 밖:

- 경고는 기록(`Warnings`)에도 남고, 대시보드 목록과 상세 화면에 `경고 n` 배지로 보입니다.
- 검사기 자체가 오류를 내면 경고 없이 넘어가고 서버 로그만 남깁니다.
- `ExpectedLanguage`는 "비우면 기존 동작" 원칙의 **예외**로, 키가 없어도 검사가 켜집니다. 경고는 결과를 바꾸지 않고, 사람이 대시보드를 보기 전에는 모르는 이탈을 기본으로 잡기 위해서입니다. 끄려면 `""`.

## 호출 기록의 지침 · 설정 해시 (`Provenance`)

호출 기록만으로 "이 에이전트가 어떤 지침과 설정으로 실행됐나"를 확정하기 위해, 모든 기록 줄에 `provenance`를 남깁니다 (SHA-256 소문자 hex).

| 필드 | 무엇을 해시하나 | 원문 저장 |
|---|---|---|
| `instructionsSha256` · `instructionsBytes` | 에이전트에 넘긴 시스템 프롬프트 문자열 그대로의 UTF-8(BOM 없음) 바이트. 역할 + 공통 규칙 + 지침 (+ Debate 토론자는 토론 규칙) | O |
| `guidelines` | 붙였으면 `attached: true` + 지침 파일 경로 · 원본 바이트 해시(`sha256sum`과 같음). 안 붙였으면 `attached: false` + `reason` (`역할 UseGuidelines=false` / `지침 파일 없음`) | O |
| `modes` | 실행 시점 modes.json 원본 바이트 | O |
| `settings` | 적용 중인 `appsettings.json`을 읽을 때 함께 읽은 원본 바이트 + 키 패턴 검사(`secretScan`: `통과` / `의심 n건`) | **X** (기본, `Records.StoreSettingsText`) |

표 밖의 필드:

- `append`: 모델별 덧붙임 파일 경로 · 해시 ([modes.md](modes.md) "모델별 덧붙임")
- `blobFolder`: 원문을 저장한 폴더

원문 저장:

- 원문은 `blobs/<sha256>.txt`에 **해시별로 한 번만** 저장합니다. 같은 지침이면 새 파일이 생기지 않습니다.
- 여러 서버 프로세스가 동시에 써도 내용이 같아 안전합니다 (임시 파일 → 덮어쓰지 않는 이동).
- 저장에 실패해도 호출은 그대로 진행합니다. 실패는 서버 로그와 기록의 `storeErrors`에 남습니다 (없으면 필드 생략).
- 해시는 저장 실패와 관계없이 남습니다.

해시 범위:

- 서버가 에이전트(MAF)에 넘긴 문자열까지입니다. HTTP 요청 본문(JSON 이스케이프)은 해시하지 않습니다.
- `settings`의 해시는 실행 시점에 파일을 다시 읽은 값이 아니라 **지금 적용 중인 설정의 바이트**입니다.
  - 다시 읽기에 실패해 이전 설정이 적용 중이면, 이전 바이트의 해시와 `reloadError`가 남습니다.
  - 환경 변수(`Orchestration__…`)로 덮어쓴 값은 잡히지 않습니다.

그 밖:

- 지침 · modes.json을 읽다가 실패하면(다른 프로그램이 잠금 등) 실행 횟수 차감 없이 `[리뷰 지침 읽기 실패]` / `[모드 설정 오류]`로 거절합니다.
- provenance 기능이 생기기 전의 기록에는 `provenance`가 없습니다 (대시보드 "기록 없음").

## 데이터 폴더 (`%LOCALAPPDATA%\HB_Orchestration\`)

서버 · 골든 · 대시보드가 같은 폴더를 씁니다.

- `HB_ORCH_LOG_PATH`(calls.jsonl 경로)를 주면 그 파일의 폴더가 기준이 되고, 아래 하위 폴더도 함께 옮겨집니다.
- 단 `config-backup/`은 배치가 `%LOCALAPPDATA%\HB_Orchestration\`에 고정해 둡니다.

| 경로 | 내용 |
|---|---|
| `calls.jsonl` | 호출 기록. 한 줄 = 시도 1회 (UTF-8, camelCase). 여러 서버 프로세스가 같이 덧붙입니다 |
| `blobs/<sha256>.txt` | 시스템 프롬프트 · 지침 · modes.json · (선택) 설정 원문, 그리고 **4,096바이트 이상인 프롬프트**. `Records.BlobFolder`로 위치를 바꿀 수 있습니다 |
| `inflight/<기록 Id>.json` | 호출 중 표시 ([위](#호출-중-표시-inflight)) |
| `review_in/<임의 이름>/` | `claude-cli` · `codex-cli` 단계의 작업 폴더 (claude는 context 파일 전체 복사, codex는 저장소 추적 파일 사본 + context). 실행이 끝나면 지우고, 남은 것은 하루 뒤 다음 실행이 지웁니다 |
| `verdicts.jsonl` | `record_verdicts` 판정. 같은 키는 마지막 줄이 이깁니다. `HB_ORCH_VERDICTS_PATH`로 따로 둘 수 있습니다 |
| `sessions/<pid>.json` | 서버 프로세스별 모드 실행 횟수 |
| `subagents/<agentId>_<호출 id>.json` | 검토형 서브에이전트가 지휘자에게 넘긴 결과 원문의 보관본 |
| `dumps/` | `Debug.DumpToolResults`가 켜졌을 때만 |
| `config-backup/<시각>/` | 배치 publish 전 설정 백업 (최근 20개, [setup.md](setup.md#publish와-설정-파일)) |

- 큰 프롬프트는 기록에 앞 1,000자 + `promptSha256` · `promptBytes`만 남습니다. 원문은 대시보드 호출 상세가 blob에서 읽습니다.
- `subagents/`: self · perf · security · direction-reviewer의 결과입니다 ([dashboard.md](dashboard.md) "서브에이전트 결과").
  - 한 번 쓰면 바꾸지 않습니다.
  - `_state/scanned.json` = 보관을 마친 검토형 기록 (경로 → 크기:수정 시각, 지워진 기록은 빠집니다).

예전 기록의 큰 프롬프트를 blobs로 옮기려면 서버 없이 한 번 돌립니다.

```powershell
dotnet <publish 폴더>\HB.Orchestration.Mcp.dll --compact-log [calls.jsonl 경로]
```

- 원래 파일은 `calls.jsonl.bak-<시각>-<PID>`로 남깁니다.
- 파일이 없으면 예외로 끝납니다.

| 종료 코드 | 뜻 |
|---|---|
| 0 | 성공 |
| 1 | blob 저장 실패가 있었거나, 압축 중 파일 앞부분이 바뀌어 아무것도 바꾸지 않음. 이때도 백업은 남습니다 |

## 재시작이 필요한 경우

| 바꾼 것 | 필요한 동작 |
|---|---|
| modes.json (모드 · 역할 · 에이전트 배치) | 없음 — 다음 호출부터 반영 |
| appsettings.json (에이전트 · 모델 · 제공사 · 단가) | 없음 — 다음 호출부터 반영 |
| 서버 코드 (publish) | 배치가 MCP 서버만 종료 → Claude Code에서 `/mcp`로 재연결 ([setup.md](setup.md#publish와-실행-중인-claude-code)). Claude Code · 대화는 그대로 |
| **API 키 환경 변수** | **PC 재시작** (직접). 환경 변수는 프로그램이 시작될 때 물려받는 값이라, Unity Hub · Toolbox 같은 트레이 프로그램까지 새로 떠야 확실합니다 |
