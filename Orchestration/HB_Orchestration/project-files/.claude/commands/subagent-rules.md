---
description: 서브에이전트(Agent)를 부르기 전에 읽는 공통 규칙 (정의 · 입력 폴더 · 실수 목록 · 결과 검사). 직접 부르지 않는다 — /self-review · /cross-review · /mode · /preflight가 읽는다
disable-model-invocation: true
user-invocable: false
---

# 서브에이전트 공통 규칙

서브에이전트(Claude Code `Agent`)를 부르는 모든 경우(`/self-review` · `/cross-review` · `/mode`의 성능 리뷰 · research · `/preflight`)에 적용한다.

## 정의 (`.claude/agents/`)

* 검토형(Opus, `subagent_in/` 격리 · 같은 출력 형식): `self-reviewer`(코드 리뷰 — `/self-review` · `/cross-review` 2단계), `perf-reviewer`(성능 — `/mode` 성능 리뷰의 ownReview · `/self-review perf`), `security-reviewer`(보안 — `/self-review security` · 보안 영역 `/cross-review`는 사용자에게 묻고 self-reviewer와 함께), `direction-reviewer`(요청 원문 대 계획서 방향 — `/self-review direction`).
* 검토형은 기본이 Codex 리뷰(모드 `sub_main`, `/self-review` "Codex 리뷰")다. 서브에이전트는 `/self-review sub …`로 고르거나 `[실패] Quota` 때, `/cross-review`(main · high)와 `/mode`의 성능 리뷰에서 쓴다.
* 수집형: `web-searcher`(Sonnet, WebSearch · WebFetch만 — research 2단계 · crash 사전 조사 검색), `evidence-collector`(Opus, `/preflight` P4 근거 수집 · `/self-review trace` 지시서 대조).
* 모델: 맥락 편향 없이 봐야 하는 자리는 `opus`, 지휘자 컨텍스트 보호·반복 작업(조사·수집·추출)은 `sonnet`.
* 정의 파일에는 `tools` 허용 목록이 반드시 있어야 한다 (생략하면 MCP 도구까지 상속 → `run_mode`를 부를 수 있음). `python -I .claude/scripts/check_agents.py`로 검사한다. `permissionMode` bypass 계열 금지.

## 입력

* **명령으로 만든다** — 손으로 복사하지 않는다. 두 명령 모두 SHA-256을 확인하고, 실수 목록(`.claude/mistakes/<이름>.md`의 주석 밖 `- ` 줄)이 있으면 `_SUBAGENT_MISTAKES.md`로 함께 넣고, 훅이 막는 이름(`CLAUDE.md` · `.claude/`)을 바꾼다.
  * diff + 저장소 사본: `python -I .claude/scripts/review_prep.py <주제> --sub <이름>[+<이름>] [--path <폴더 · 파일>]… [--copy <폴더>]…` (self · perf · security · evidence-collector의 trace)
  * 고른 파일 · 폴더만: `python -I .claude/scripts/subagent_copy.py --out subagent_in/<날짜>_<주제> --agent <이름> <파일 · 폴더>…` (direction · `/preflight` P4). 폴더 안의 비밀 모양 이름 · `.git`은 빼고 알린다. 저장소 사본을 못 만들었거나 준비 명령이 `[주의]`로 알린 폴더를 더 넣을 때는 준비 명령이 만든 같은 폴더에 `--agent` 없이 (실수 목록은 이미 있다)
* 저장소 사본에서는 지휘자 지시 · 실수 · 프로젝트 규칙 파일, `.claude` 등(바뀐 파일만 준비 명령이 `target/`에 이름을 바꿔 넣는다), 리뷰 임시 폴더, 계획서 · 작업 로그, 비밀 모양 · 이진 · 큰 파일 · 링크가 빠진다. 유니티 저장소는 코드 파일만 + diff에 든 파일이다.
* 상한(2만 개 · 64MB)을 넘으면 `--copy`로 좁힌다. 그래도 안 되면 대상 파일(판단에 필요한 정의 · 호출부 · 설정 · 시험 포함)을 골라 넣는다.
* **diff가 크면**(1,500줄 넘으면 준비 명령이 알린다) `/self-review sub`에서는 처음부터 `--path`로 범위를 나눠(예: Runtime / Editor) 준비 명령을 범위마다 돌리고(사본 범위는 그대로) 서브에이전트를 범위마다 따로 부른다 — 판정(`record_verdicts` `selfReview`)도 실행마다 따로. `/cross-review`는 H4가 같은 서브에이전트를 두 번 이어 붙이는 것을 막으므로 나누지 않는다.
* 이전 리뷰·작업 로그·호출 기록은 넣지 않는다. 읽기 차단 훅(`subagent_read_guard.py`)이 `subagent_in/` 밖을 막는다. `omitClaudeMd`라 CLAUDE.md · 리뷰 지침은 자동으로 들어가지 않는다.
* 부르기 전에 준비를 끝내고, 서브에이전트가 도는 동안에는 `subagent_in/`에 복사하지 않는다 (H6은 부르는 순간만 본다).
* web-searcher는 파일을 못 읽으므로 `.claude/mistakes/web-searcher.md`의 주석 밖 `- ` 줄만 위임 메시지 끝 `## 자주 하는 실수` 절로 붙인다.
* `subagent_in/` · `review_tmp/`는 프로젝트마다 `.gitignore`에 등록한다. 끝나면 준비 명령이 알려 준 것을 지운다 (정리는 다른 명령과 묶지 않는다).

## 부르기 · 결과

* 위임 메시지에는 대상 · 의도 · 제약만 쓴다. 너의 결론 · 의심 지점 · 검증 결과는 넣지 않는다 (CLAUDE.md "input — 독립성").
* 훅 H6이 부르는 순간 본다: 검토형(self · perf · security)은 위임 메시지에 실제 `subagent_in/<폴더>`와 그 안의 `REVIEW_GUIDELINES.md`, 실수 목록에 항목이 있는 서브에이전트는 `_SUBAGENT_MISTAKES.md`. web-searcher 위임 메시지와 SendMessage 글(받는 쪽을 몰라 늘)의 비밀 값 · 사용자 폴더 경로도 막는다.
* 결과가 정해진 형식을 어겼거나, 중단됐거나, `## 읽은 파일`에 폴더 밖 경로가 있으면 그 단계에서 멈추고 사용자에게 알린다. 다시 부르거나 대신 쓸지는 사용자가 정한다. 턴 한도에 걸린 중단이면 추천 선택지는 '범위를 나눠 다시 부르기'(`/self-review sub`)다.
* 결과를 판정 · 승인으로 쓰지 않는다.
