---
description: Unity CLI로 변경 관련 테스트를 돌리고 실패를 분석한다
argument-hint: [EditMode|PlayMode] [필터, 비우면 미커밋 변경에서 추론]
---

인자: $ARGUMENTS
- 첫 단어가 EditMode/PlayMode면 그 모드, 아니면 EditMode.
- 나머지는 `--filter` 값. 비어 있으면 `git diff HEAD`로 바뀐 코드를 보고 관련 테스트 클래스·네임스페이스를 추론한다. 관련 테스트가 없으면 그렇게 알리고, 테스트 작성을 제안한 뒤 멈춘다.

`unity` CLI로 직접 테스트를 돌릴 수 있다. 명령 형식이 불확실하면 `unity <명령> --help` · `unity command <그룹>`으로 확인한다.

## 실측 전용 프로젝트와 상주 에디터

* 테스트는 사람이 여는 프로젝트가 아니라 **실측 전용 프로젝트** — HB_Chat 설정에서 '실측 전용'으로 표시한 Unity 프로젝트(버전마다) — 에서 돌린다. 앱 방은 방 규칙의 실측 전용 목록(이름 · 경로 · 에디터 판, 연결 없이도 보임)에서 판이 맞는 것을 고르고, 명령 방은 "실측 전용이다"가 있는 연결을 쓴다. 목록 · 연결이 없으면(HB_Chat 밖 세션 등) 사용자에게 묻는다.
  * 이유: 사람 확인용 프로젝트를 같이 쓰면 manifest · Define · embedded 패키지가 중간에 바뀌고, 에디터를 켜고 꺼 달라는 요청이 필요해진다.
  * 이 프로젝트는 사람이 열지 않는다. Test Framework·`com.unity.pipeline`만 있고 Define을 바꾸는 패키지가 없다 (스모크 테스트 `AITest.Smoke.Editor`가 확인).
  * 테스트할 패키지는 그 프로젝트의 `Packages/manifest.json`에 `file:` 경로로 넣고, 패키지 안 테스트가 보이게 `"testables": ["<패키지 이름>"]`에도 넣는다. 필요한 Define은 줄 전체를 바꾸지 말고 해당 심볼만 덧붙이거나 뺀다.
  * 서버 설정의 추가 루트 이름은 `@unity_ai_test`다.
* 지휘자가 그 프로젝트에 **창 없는 상주 에디터**를 직접 띄워(`unity open --batchmode`) 컴파일 · 테스트를 `unity command`로 하고, 작업이 끝나면 직접 닫는다. 사람에게 에디터를 켜거나 꺼 달라고 하지 않는다.
* 사람이 직접 확인할 때만 기존 프로젝트(예: ToolTest6.3)를 쓴다.

## 순서

아래 `<프로젝트>`는 위 실측 전용 프로젝트 경로, `U`는 `unity command --project-path <프로젝트> --no-banner --format json`이다. Git Bash에서는 `MSYS_NO_PATHCONV=1`을 둔다 (`/이름` 같은 계층 경로가 윈도 경로로 바뀐다).

1. **준비** (띄우기 전에): 바뀐 패키지의 Unity 버전에 맞는 `<프로젝트>`를 고르고, `git status --short -- <프로젝트>`가 깨끗한지 본다 (아니면 묻는다). 위 절대로 `manifest.json`에 `file:` 경로 · 필요한 Define을 넣는다.
   * 바뀐 코드가 패키지가 아니면(프로젝트 `Assets` 안) 실측 전용 프로젝트에 넣을 수 없다. 사용자에게 알리고 어디서 돌릴지 묻는다.
2. **띄우기**: `unity status --format json --project-path <프로젝트>`
   * 창 있는 에디터(`batchmode: false`)가 떠 있으면 사람이 연 것이다. 알리고 멈춰 묻는다.
   * 상주 에디터(`batchmode: true`)가 이미 떠 있으면 그대로 쓴다.
   * 없으면 `unity open <프로젝트> --batchmode --until-ready --timeout 400 --no-banner`.
     * `OPEN_EDITOR_EXITED_BEFORE_READY`(몇 초 만에 꺼짐)면 컴파일 에러부터 본다 — batchmode는 Safe Mode 없이 리턴 코드 1로 끝난다. 에디터 로그(5단계와 같은 자리)에서 `error CS` · `Scripts have compiler errors` 줄만 골라 파일 · 줄 · 코드를 보고하고 멈춘다. 로그를 통째로 읽지 않는다.
   * 띄운 뒤 `manifest.json` · Define을 바꿔야 하면 닫고(`unity close <프로젝트>`) 바꾼 뒤 다시 띄운다.
3. **컴파일**: 코드를 고칠 때마다 `unity recompile --project-path <프로젝트> --no-banner --format json`.
   * 에러가 있으면 파일 · 줄 · 코드(`raw`)를 짧게 보고하고 멈춘다. 고친 뒤 다시 recompile.
4. **씬 확인**: `$U scene list_open`. `isDirty: true`면 `$U scene save`를 하고 넘어간다.
   * dirty 씬으로 테스트를 시작하면 테스트 러너의 저장 확인 대화창에 에디터 메인 스레드가 멈춘다 (`test cancel`도 듣지 않는다).
5. **테스트 실행**: 전체가 아니라 **변경과 관련된 테스트만** 고른다.
   * EditMode: `$U test run --mode editor --filter "<필터>"` (어셈블리로 고르면 `--filter-type Assembly`). 결과는 테스트마다 JSON 한 줄.
   * PlayMode: `$U test run --mode playmode --async-tests true --filter "<필터>"` → `$U test status --detail summary`를 몇 초 간격으로 `running`이 아닐 때까지 본다.
   * 판단: 실패 0이면 통과 보고(테스트 수만). 실패가 있으면 6단계.
   * `--timeout`(기본 600초)이 지나도 `running`이면 대화창 멈춤을 의심한다. 에디터 로그 끝에서 `DisplayDialog`를 찾는다 — 6.x는 `%LOCALAPPDATA%\Unity\Editor\Editor.log`, 7.x는 `<프로젝트>/Logs/Editor.log`. 멈춤이면 `unity close <프로젝트> --force`로 닫고 보고한다.
6. **실패 시**: 실패한 테스트만 읽는다 (EditMode는 `status`가 `Passed`가 아닌 줄, PlayMode는 `$U test status --detail failures`).
   * 원인이 명확하면 수정안을 제시하고, 승인하면 고친 뒤 3단계부터 같은 필터로 다시 한다. 원인이 불분명하면 `/cross-review`를 제안한다(사용자에게 묻는다) — 고르면 "실패한 테스트 메시지 + 관련 diff"를 넘긴다.
7. **전체 테스트** (마지막 한 번): 상주 에디터를 닫고(`unity close <프로젝트>`) 따로 띄우는 실행으로 돌린다 — 상주 에디터가 떠 있으면 프로젝트 잠금으로 실패한다(exit 6).
   `unity test <프로젝트> --mode <모드> --report-format junit --output <프로젝트>/Temp/claude-tests.xml --timeout 600 --quiet --no-banner`
   * 종료 코드: `0` 통과 / `8` 테스트 실패(리포트에서 `<failure`만 골라 읽는다) / 그 외 실행 자체 실패(컴파일 에러, 라이선스, 타임아웃 — 원인을 짧게 보고하고 멈춘다).
8. **끝**: 상주 에디터가 떠 있으면 닫는다 (`unity close <프로젝트>` — 다음 작업까지 남겨 두지 않는다). 그 뒤 **그 프로젝트 폴더만** 되돌린다 — 같은 저장소의 다른 버전 폴더는 건드리지 않는다.
   * `git -C <프로젝트> checkout -- .` → `git -C <프로젝트> clean -fd -- .` (테스트가 만든 미추적 파일, 예: `ProjectSettings/SceneTemplateSettings.json`)
   * `git -C <프로젝트> status --short -- .`가 비었는지 본다. `ProjectSettings.asset`은 줄바꿈만 바뀌어 M으로 뜰 수 있다 — checkout으로 같이 되돌린다.

## 기존 프로젝트에서 돌릴 때

사용자가 기존 프로젝트에서 돌려 달라고 했을 때만. 상주 에디터를 띄우지 않고, 되돌리기(8단계)도 하지 않는다.
* 그 프로젝트를 연 에디터가 있으면 그 에디터에 `unity command --project-path <그 프로젝트> test run`으로 돌린다 (4단계 씬 확인은 저장하지 말고 사용자에게 묻는다 — 사람의 씬이다).
* 에디터가 없으면 7단계 `unity test`로 돌린다.
* 그 에디터에 `unity command`가 붙지 않으면 `unity status --format json --project-path <그 프로젝트>`를 본다. `STATUS_SAFE_MODE`면 `safeMode.compileErrors`를, `STATUS_BLOCKED_BY_DIALOG_SAFE_MODE`면 "Enter Safe Mode?" 창에 멈춘 것이니 에러만 보고하고 멈춘다 — 창의 답은 사람이 한다.
