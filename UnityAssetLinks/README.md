# UnityAssetLinks (실험 시제품)

Unity 프로젝트의 코드 밖 연결(씬 · 프리팹 · 애니 이벤트 · OnClick · 테이블 CSV · 스트링 키 · define)을 SQLite로 색인하고,
AI 코딩 도구가 MCP로 찾아보게 하는 실험 도구. CodeGraph(npm `@colbymchenry/codegraph`)와 같이 쓴다.

## 폴더 배치

실험 폴더(git 밖, 예: `%TEMP%\cg-exp3`) 하나에 아래처럼 둔다. `runner.py`가 이 이름들을 그대로 쓴다.

```
<exp>/pm/      Unity 프로젝트 사본 (원본은 건드리지 않음, 비밀 파일은 빼고 복사)
<exp>/tool/    npm i --prefix <exp>/tool --ignore-scripts @colbymchenry/codegraph
<exp>/uidx/    이 폴더의 uidx/*.py
<exp>/cfg/     이 폴더의 cfg/*.py + questions.py (회사 질문이라 저장소에 없음)
```

CodeGraph 환경 변수: `CODEGRAPH_TELEMETRY=0 DO_NOT_TRACK=1 CODEGRAPH_NO_DAEMON=1 CODEGRAPH_NO_DOWNLOAD=1`. `codegraph install`은 쓰지 않는다.

## uidx — 색인 · MCP

| 파일 | 하는 일 |
|---|---|
| `index.py <pm> <links.db>` | 색인 만들기: meta GUID, C# 클래스 · enum · 메서드 · 상수(보간 · 연결 계산), YAML 부착 · 중첩 · 참조 · UnityEvent(프리팹 오버라이드 포함) · 애니 이벤트, CSV 테이블 연결 열, 문자열 값 매칭, define |
| `server.py <links.db>` | stdio MCP 서버, 도구 `unity_links(name)` |
| `ulinks.py` | 클래스 · 메서드 요약 (inject · wrap이 씀) |
| `inject.py <links.db> <codegraph.db>` | (A) CodeGraph 노드 docstring에 에셋 연결 요약을 넣고 FTS 재구성 |
| `wrap.py <links.db> node <npm-shim.js>` | (B) CodeGraph MCP 중계 — `codegraph_explore` 결과 뒤에 에셋 연결 요약을 붙임 |
| `generic_gap.py <codegraph.db>` | CodeGraph가 못 푼 제네릭 인자 참조(`Foo<Bar>`) 세기 |
| `generic_edges.py <codegraph.db>` | 못 푼 제네릭 인자를 이름으로 맞춰 references 엣지 추가 |

`inject.py` · `generic_edges.py`는 CodeGraph DB를 고치므로 먼저 `codegraph.db`를 백업하고 끝나면 되돌린다.

## cfg — 비교 실행

- `runner.py <exp> [q,q] [reps]` — `claude -p`(sonnet)로 질문마다 팔(none · cg · cgu · cguh · cgab · cgabg)을 돌려 `runs/`에 stream-json을 남긴다. `ARMS_ONLY=cg,cgab`처럼 팔을 고른다. CodeGraph 팔은 한 번에 하나만 돈다.
- `stats.py <exp>` — 팔별 도구 호출 · 토큰 · 비용 · 시간 중앙값.
- `peek.py` — 실행 한 개의 도구 단계와 답 보기.
- `questions.py`(없음) — `Q = {번호: 질문}`, `SUF = 답 형식 꼬리`. 정답 대조(`check.py`)와 함께 프로젝트마다 따로 만든다.

## 다음 할 일

Roslyn으로 C# 참조를 타입 해석해서 뽑기 (제네릭 인자 · var · 오버로드 · 인터페이스 · 확장 메서드 · 필드 읽기/쓰기 · SerializeField) → CodeGraph가 놓친 것과 비교 → DB에 넣고 같은 질문으로 다시 비교.
