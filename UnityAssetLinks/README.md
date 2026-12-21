# UnityAssetLinks (실험 시제품)

Unity 프로젝트의 코드 밖 연결(씬 · 프리팹 · 애니 이벤트 · OnClick · 테이블 CSV · 스트링 키 · define)과
타입을 해석한 C# 참조(Roslyn)를 SQLite로 색인하고, CodeGraph(npm `@colbymchenry/codegraph`)의 `codegraph_explore` 결과 뒤에
붙여 주는 MCP 중계 서버. 모델에게 보이는 도구는 explore 하나다.

## 폴더 배치

실험 폴더 하나에 아래처럼 둔다. `runner.py`가 이 이름들을 그대로 쓴다.
**`%TEMP%` 아래에 두지 않는다** — 복사본 파일이 원본 날짜를 유지해서 Windows 임시 파일 정리에 지워진 적이 있다.

```
<exp>/pm/        Unity 프로젝트 사본 (원본은 건드리지 않음, 비밀 파일은 빼고 복사)
<exp>/tool/      npm i --prefix <exp>/tool --ignore-scripts @colbymchenry/codegraph@1.6.7
<exp>/uidx/      이 폴더의 uidx/*.py  (+ 만든 links.db)
<exp>/uidx_v1/   비교용 옛 중계(cgab1) — 1차 uidx 사본 + links_v1.db
<exp>/cfg/       이 폴더의 cfg/*.py + questions.py · check.py (프로젝트마다 따로, 저장소에 없음)
<exp>/refx/      roslyn 빌드 출력
<exp>/runs/      실행 결과
```

## 처음부터 순서대로

Git Bash 기준. `E=<exp>`, `U="C:/Program Files/Unity/Hub/Editor/<버전>/Editor/Data"`.

```bash
export CODEGRAPH_TELEMETRY=0 DO_NOT_TRACK=1 CODEGRAPH_NO_DAEMON=1 CODEGRAPH_NO_DOWNLOAD=1   # codegraph install은 쓰지 않는다

# 1. CodeGraph 설치 · 색인 (pm 안에 .codegraph/ 생김)
npm i --prefix $E/tool --ignore-scripts @colbymchenry/codegraph@1.6.7
( cd $E/pm && node $E/tool/node_modules/@colbymchenry/codegraph/npm-shim.js init -y $E/pm )
cp $E/pm/.codegraph/codegraph.db $E/cfg/codegraph.pristine.db          # 원본 백업

# 2. 에셋 · 데이터 색인 (1~2분)
python -I $E/uidx/index.py $E/pm $E/uidx/links.db

# 3. (A) CodeGraph docstring에 에셋 요약 넣기 — 검색에 걸리게
python -I $E/uidx/inject.py $E/uidx/links.db $E/pm/.codegraph/codegraph.db

# 4. Roslyn 참조 (선택, cgxr용)
dotnet build <repo>/UnityAssetLinks/roslyn/RefExtract.csproj -c Release -o $E/refx
dotnet $E/refx/RefExtract.dll $E/pm $E/refout "$U" "$(python -I $E/uidx/defines.py $E/uidx/links.db)" \
    --exclude <DLL을 참조하지 않을 폴더,...> <원본프로젝트>/Assets
python -I $E/uidx/import_roslyn.py $E/refout $E/uidx/links.db

# 5. 비교 실행 (질문 15개 × 2회)
ARMS_ONLY=none,cgx,cgxr python -I $E/cfg/runner.py $E 1,2,3,4,5,6,7,8,9,11,12,13,14,15,16 2
python -I $E/cfg/stats.py $E ; python -I $E/cfg/check.py $E ; python -I $E/cfg/perq.py $E none,cgx,cgxr

# 끝나면 CodeGraph DB 되돌리기
cp $E/cfg/codegraph.pristine.db $E/pm/.codegraph/codegraph.db
```

- 마지막 인자 `<원본프로젝트>/Assets`는 플러그인 DLL을 찾을 곳이다 (사본에는 DLL을 복사하지 않으므로). 읽기만 한다.
- Library 폴더가 없는 사본에서는 패키지(TMP · Addressables 등) 타입을 해석하지 못해 컴파일 오류가 수백 개 남는다. 우리 코드끼리의 참조는 영향이 적다.

## 비교 조합 (runner.py `ARMS_ONLY`)

| 조합 | 내용 |
|---|---|
| `none` | 도구 없음 (Read · Grep · Glob) |
| `sk` | 도구 없음 + Unity YAML 찾는 요령을 시스템 프롬프트로 (스킬만 쓸 때) |
| `cg` | CodeGraph만 |
| `cgu` · `cguh` | CodeGraph + `unity_links` 따로 (cguh는 힌트 프롬프트) |
| `cgab1` | 1차 중계 (`uidx_v1/wrap.py`, links_v1.db) |
| `cgx` | 2차 중계: unity_links를 explore에 합침 + 오브젝트 경로 + 에셋 필드 값 |
| `cgxr` | cgx + Roslyn 코드 사용처 (`wrap.py … --code`) |

CodeGraph 조합은 한 번에 하나만 돈다 (같은 색인을 서버 둘이 열면 두 번째가 실패).

## uidx

| 파일 | 하는 일 |
|---|---|
| `index.py <pm> <links.db>` | 색인: meta GUID, C# 클래스 · enum · 메서드 · 상수(보간 · 연결 계산), YAML 부착 · 중첩 · 참조 · UnityEvent(오버라이드 포함) · 애니 이벤트 · 오브젝트 계층 경로 · 직렬화 필드 값(`ser_field`), CSV 테이블 연결 열, 문자열 값 매칭, define |
| `server.py <links.db>` | 단독 MCP 서버 `unity_links(name)` — `lookup()`은 wrap.py도 씀 |
| `wrap.py <links.db> <node> <npm-shim.js> [--code]` | CodeGraph MCP 중계 — explore 설명을 늘리고, 결과 뒤에 클래스 요약 · 질의에 나온 에셋/키/define/OnClick 메서드 조회 결과(`--code`면 Roslyn 사용처)를 붙임 |
| `ulinks.py` | 클래스 · 메서드 · 코드 사용처 요약 |
| `inject.py <links.db> <codegraph.db>` | CodeGraph 노드 docstring에 에셋 요약을 넣고 FTS 재구성 |
| `import_roslyn.py <refout> <links.db>` | RefExtract TSV → `code_ref` · `code_impl` · `ser_decl` 표 |
| `defines.py <links.db>` | Android define 기호 출력 (RefExtract 인자용) |
| `compare_refs.py <codegraph.db> <links.db> <Class…>` | 클래스별 들어오는 참조 수 CodeGraph vs Roslyn |
| `generic_gap.py` · `generic_edges.py` | CodeGraph가 못 푼 제네릭 인자 세기 / 이름으로 엣지 추가 (실험용) |
| `try_wrap.py <exp> [--code] <질의…>` + `fake_cg.py` | 실제 CodeGraph 없이 중계가 붙이는 글 보기 |

## roslyn

`RefExtract` (.NET 10, Microsoft.CodeAnalysis.CSharp 4.14): Assets 아래 C# 전체 + 내장 ugui 패키지 소스를 한 Compilation으로 묶어
참조(call · read · write · readwrite · type · generic-arg · new · inherit · typeof · attribute · subscribe)와 override · 구현 · 직렬화 필드 선언을 TSV로 뽑는다.
asmdef 경계는 무시한다.

## cfg

- `runner.py <exp> [q,q] [reps]` — `claude -p`(sonnet)로 질문마다 조합을 돌려 `runs/`에 stream-json을 남긴다.
- `stats.py <exp>` — 조합별 도구 호출 · 토큰 · 비용 · 시간 중앙값. `perq.py <exp> <arm,…>` — 질문별 호출 · 토큰.
- `peek.py <exp> <glob>` — 실행 한 개의 도구 단계와 답.
- `questions.py`(없음) — `Q = {번호: 질문}`, `SUF = 답 형식 꼬리`. 정답 대조 `check.py`(없음)와 함께 프로젝트마다 만든다.

## 다음 후보

문자열로 부르는 연결(Invoke · SetTrigger · Load · LoadScene · 래퍼 한 단계 · enum→문자열), 엔진 메서드 · 실행 순서, 컴포넌트 의존,
검증(없는 OnClick 메서드 · Missing Script · 테이블에 없는 키), 플러그인 API 사용처, CodeGraph 없이 단독 도구로 만들기.
