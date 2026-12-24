---
description: /self-review direction에서 바뀌는 단계 (요청 원문과 계획서의 방향만 검토). 직접 부르지 않는다 — /self-review가 읽는다
disable-model-invocation: true
user-invocable: false
---

# 방향 검토 (`/self-review direction <계획서>`)

계획서를 쓴 뒤 사용자 승인 **전**에 지휘자가 제안하고, 사용자가 이 명령을 입력했을 때 돈다 (자동으로 부르지 않는다). `/self-review`의 단계에서 아래만 바뀐다.

- **2-1 지휘자 검토 · 3 종합의 기준**: 요청 누락 · 범위 확장 · 더 단순한 길 · 되돌리기 어려운 결정 · 사용자에게 물을 것.
- **2-2 자료 준비**: `review_prep.py`를 쓰지 않는다 (diff · 저장소 사본 없음). 코드는 넣지 않는다 — 필요하면 판단에 쓰인 자료만.
  1. `python -I .claude/scripts/subagent_copy.py --out subagent_in/<날짜>_<주제> --agent direction-reviewer <계획서>`
  2. 같은 폴더에 `request.md`를 만든다 — 이 작업에 대한 사용자 메시지 **원문 그대로**, 지휘자 요약 없이.
- **2-3 호출**:
  - Codex 리뷰(`sub_main`(direction))도 이 폴더의 `request.md`와 계획서를 context(파일 전체 범위)로 넘긴다 — 요청 원문을 input에 다시 쓰지 않는다.
  - 서브에이전트는 **direction-reviewer** (`.claude/commands/subagent-rules.md` 먼저). Codex 리뷰가 `[실패] Quota`면 자료를 다시 만들지 않고 이 폴더 그대로 부른다 (실수 목록은 1에서 이미 들어 있다).
- **3**: 채택한 지적은 계획서 본문을 고치지 않고 사용자에게 보고해 `## 결정`으로 반영한다. 끝나면 `subagent_in/<날짜>_<주제>/`를 지운다.
