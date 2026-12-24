---
description: Claude와 외부 에이전트가 독립적으로 리뷰한 뒤 결과를 종합한다
argument-hint: [main|high] [파일/커밋 범위, 비우면 현재 미커밋 변경]
disable-model-invocation: true
---

인자: $ARGUMENTS
- 모드는 `review_main`이다. 첫 단어가 `high`면 `second: true`를 함께 넣는다 (sol · neon(agy) 동시 — agy 단계는 HB_Chat에서 agy를 켠 방에서만). `main`이거나 없으면 sol만.
- sol은 Codex CLI(ChatGPT 구독, gpt-6.1-sol)로, 서버가 만든 저장소 사본에서 직접 찾아 읽는다 — context의 diff 본문만 프롬프트에 붙고 나머지 context는 "중심" 목록이 된다. 구독 한도 소진이면 대체 없이 `[실패] Quota`로 끝난다 — 사용자에게 알린다. 판정은 결과 맨 위 runId에 단다.
- 나머지가 대상. 비어 있으면 `git diff HEAD`의 미커밋 변경.

1. 대상 diff와 변경 의도를 파악한다. 의도가 불분명하면 커밋 메시지·주변 코드로 추론하고, 그래도 모르면 한 줄로 질문한다. / diff가 없으면(기존 코드 점검) 변경 의도 대신 "이 코드의 역할과 점검 목적"을 쓰고, 파일 전체가 아니라 핵심 클래스·메서드 위주로 추려서 넘긴다.
2. **자체 검토** — 순서를 바꾸지 않는다. 리뷰어는 **서브에이전트가 기본**이다 (`main` · `high` 모두) — Codex 리뷰(`sub_main`)는 외부 리뷰의 sol과 같은 모델이라 둘이 겹친다. 사용자가 Codex 리뷰를 고르면 아래 "Codex 갈래".
   - 2-1. **지휘자 검토를 먼저 저장**: REVIEW_GUIDELINES.md 기준으로 너의 리뷰를 완성해 작업 로그에 다 쓴다. 리뷰어 결과를 본 뒤에 고치지 않는다 ("지휘자 추가"가 끌려가지 않도록).
   - 2-2. **보안 영역이면 묻는다**: 변경이 훅 · 경로 · 비밀 값 · 외부 전송 · 권한 검사 · 게임 클라이언트 신뢰(재화 · 세이브 · 패킷)에 걸리면 사용자에게 "security-reviewer도 함께 돌릴지" 한 줄로 묻는다 (자동으로 돌리지 않는다).
   - 2-3. **자료 준비 · 호출**: `.claude/commands/subagent-rules.md`를 읽고, `/self-review` 2-2의 명령으로 `python -I .claude/scripts/review_prep.py <주제> [--path …]… [--copy …]… --sub self-reviewer`(함께 돌리면 `--sub self-reviewer+security-reviewer`)를 돌린 뒤 `/self-review` 2-3대로 부른다. 둘이면 같은 폴더로 **각자 따로** 호출한다.
   - 2-4. **형식 검사**: `/self-review` 2-4와 같다. 어겼으면 **여기서 멈추고** 사용자에게 알린다. 둘이면 둘 다 본다.
   - **Codex 갈래**: 2-3의 준비 명령은 `--sub` 없이 돌리고, 부르는 것만 `/self-review` "Codex 리뷰"대로 `run_mode("sub_main", kind: "self")`(보안도 돌리면 `kind: "security"`로 따로).
     - `[실패] Quota`면 묻지 않고 서브에이전트로 하고 "한도 소진으로 서브에이전트 사용"을 적는다. 둘을 돌리면 둘 다 서브에이전트로 한다 (태그에 섞으면 H4가 막는다).
     - 그 결과는 `sub_main` 실행(runId)으로도 남지만 판정은 외부 실행(`review_main`)에만 단다 — 같은 지적을 두 번 세지 않게. `sub_main` 실행은 대시보드에 "판정 없는 실행"으로 보인다.
3. `run_mode`를 호출한다. input: 변경 의도 · 제약(CLAUDE.md "독립성" — 검증 결과 · 결론 · 요청/계획서 원문은 넣지 않는다). context: 준비 명령이 낸 diff 항목을 첫 항목으로 + 바뀐 파일 가운데 중심이 되는 것 (주변은 Codex가 찾는다). `high`면 판단에 필요한 정의 · 호출부 · 설정 · 시험도 넣는다 — neon은 붙인 것만 본다. 리뷰는 input에 넣지 않는다.
   - `ownReview`: **리뷰어 결과 원문만**. 서브에이전트가 둘이면 self-reviewer 결과 뒤에 security-reviewer 결과를 그대로 이어 붙인다 (사이에 구분 줄 · 제목을 넣지 않는다 — H4가 '## 읽은 파일' 절의 '- ' 아닌 줄을 막는다). Codex 갈래면 그 **응답 본문**(`## 지적`부터 끝까지, 서버가 붙인 `runId:` · `### 1.` 머리 줄과 `[경고]` 줄은 뺀다).
   - `reason`: 맨 앞에 태그를 붙이고 부른 이유 한 줄. 태그는 `[ownReview:self-reviewer]` · `[ownReview:self-reviewer+security-reviewer]`, Codex 갈래면 `[ownReview:sub_main:self]` · `[ownReview:sub_main:self+sub_main:security]`.
     - 그 작업의 계획서가 7일보다 오래됐으면(직접 짠 코드 등) 이유 뒤에 `[plan:<계획서 파일 이름>.md]`를 붙인다 — H3가 날짜 대신 그 파일이 docs/plans/에 있는지 본다. 형식이 틀리면(.md 빠짐 · 경로 · 공백) 막힌다.
   - **`run_mode`가 실행되지 않았으면** (응답이 안전 필터에 막힘 · `[`로 시작하는 실패 · 사용자가 외부 없이 종합을 고름) 판정을 달 외부 실행이 없다. 종합 뒤 이렇게 남긴다:
     - 서브에이전트였으면 서브에이전트마다 `record_verdicts`를 `selfReview`(`agent`에 그 이름, `review`에 그 결과 원문)로 **따로** 부르고, `selfReview.reason` 맨 앞에 `[외부 미실행]`을 붙인다. 판정은 그 서브에이전트가 낸 지적만 그 실행에 단다 (`steps` [1]). 지휘자 추가는 self-reviewer 실행에 `steps` 없이.
     - Codex 갈래였으면 `selfReview`를 새로 만들지 말고 그 `sub_main` runId에 단다 (그 리뷰어의 지적은 `steps: [1]`, 지휘자 추가는 `steps` 없이).
     - 원문이 막혀 못 넣으면 고쳐 쓰지 말고 멈추고 보고한다 — 대시보드 '서브에이전트 결과'에 원문이 "기록 없음"으로 남아 있다.
4. `/mode` "결과 종합" 형식으로 최종 리뷰를 출력한다.
   - "Claude만 지적"은 리뷰어(서브에이전트 · Codex 갈래)가 찾고 외부가 놓친 것이다. 너만 찾은 것은 **"지휘자 추가"**로 따로 묶는다.
   - 작업 로그에 남긴다: 리뷰어마다 지적 수 · 오탐(이미 정한 것을 문제로 지적) 수 · 어느 리뷰어의 지적인지 · 대상 코드를 다시 전부 읽었는지.
   - 준비 명령이 알려 준 "끝나면 지울 것"을 지운다.
5. `record_verdicts`로 지적마다 판정을 남긴다 (`/mode` "결과 종합" 5번).
   - `claudeAlsoFound`는 **리뷰어 결과에 있었는지**로 정한다. 지휘자 추가 항목은 `steps` 없이 남기고 `reason` 맨 앞에 `[지휘자 추가]`를 붙인다.
6. 바로 고칠 수 있는 항목을 묻고, 승인하면 수정한다.
