"""PreToolUse 훅 H3·H4 (mcp__hb-orchestration__run_mode)

- H3: 외부 코드 리뷰(review_main, kind=perf · followUp은 제외)인데 프로젝트 안 docs/plans/에 최근 7일 안의 날짜 이름이거나 7일 안에 고친 계획서(.md)가 없으면 막는다.
  reason에 [plan:<계획서 파일 이름>]이 있으면 날짜 대신 그 파일이 docs/plans/에 있는지 본다 — 사용자가 며칠에 걸쳐 직접 짠 코드의
  리뷰가 "오늘 계획서"에 막히던 것.
  CLAUDE.md "외부 코드 리뷰(review_main(code))를 부르는 작업은 계획서. 없던 작업이면 리뷰 전에 만들고 '사후 작성' 표시".
  docs/plans/는 프로젝트 루트에서 깊이 4까지만 찾는다 (느려지지 않게). 루트가 git 워크트리면 원래 저장소의 같은 폴더도 본다
  (docs/가 git 밖이라 워크트리에는 계획서가 없다).
- H4: reason이 [ownReview:<서브에이전트>]로 시작하면 ownReview는 그 서브에이전트 결과 원문이어야 한다
  (/cross-review 3단계 · mode-steps.md "성능 리뷰"). 서브에이전트는 self-reviewer · perf-reviewer · security-reviewer, 둘 이상은
  '+'로 잇고(예: [ownReview:self-reviewer+security-reviewer]) 결과도 이어 붙인다 — '## 지적' 절이 서브에이전트 수만큼 있어야 한다.
  모르는 이름 · 겹친 이름 · 성능 리뷰어 태그인데 kind=perf가 아니면 막는다. '## 지적'·'## 읽은 파일' 절이 있고, 읽은 파일 줄이 모두 subagent_in/ 안이어야 통과.
  2026-10-19: 첫 호출이 거절된 뒤 재호출 때 원문 대신 요약을 넣은 적이 있다.
  '## 읽은 파일' 절이 여러 개면 모두 검사한다. '## 비고' 등 다른 절은 경로 검사를 하지 않는다 — 설명 줄은 '## 비고'에 쓰고
  '## 읽은 파일'의 설명 줄은 계속 막는다 (느슨하게 만들지 않는다는 사용자 결정).
  '## 읽은 파일'에 '- '로 시작하지 않는 줄이 있어도 막는다. 태그가 없어도: review_main(kind=perf 제외)에 ownReview가 있거나, ownReview에
  '## 읽은 파일' 절이 있으면 막는다 — 태그를 빼면 검사를 건너뛰던 빈틈.
  Codex 리뷰(run_mode sub_main — 서버 작업 폴더에서 읽음)는 태그에 모드:종류를 쓴다: [ownReview:sub_main:self]
  · [ownReview:sub_main:self+sub_main:security] · [ownReview:sub_main:perf]. 형식 검사는 같고, 읽은 파일은 subagent_in/ 대신 작업 폴더 기준 상대 경로(절대 경로 · 드라이브 · '~' · '..' 없음)인지 본다.
  서브에이전트 이름과 섞지 않는다 (2차 리뷰 9ea51e562a 뒤 결정).
- 나가는 글 (모든 모드): input에 비밀 패턴 · push_guard.local.txt 개인 값 · share_guard.local.txt 프로젝트 패턴 · 펼친 사용자 폴더 경로가
  있으면 막는다 (push_guard.outbound_hits). 작업 경로(F:\\AI\\…) · %LOCALAPPDATA% 같은 변수 꼴은 통과.
- diff는 파일로 (review_main · direction이 아닌 sub_main): input에 diff 덩어리(줄 머리 'diff --git ' · '@@ -n +m')가 있거나,
  context에 .diff 파일이 있는데 첫 항목이 아니면 막는다.
- 결함 리뷰 원문 (위와 같은 모드): context에 docs/plans/ · docs/worklog/ · request.md가 있으면
  **경고만** (hook_warnings.jsonl에 기록 · additionalContext). preflight_* · design_* · sub_main(direction) 등은 원문을 정당하게 넣으므로 보지 않는다.
- 합친 모드의 옛 이름(sub_self · perf_main …)은 서버가 새 이름 · 종류로 바꿔 실행하므로 훅도 바꿔서 본다 (MERGED).
- 실패하면 막는다: 통과 판정일 때만 exit 0.

입력: stdin JSON {"tool_name": "mcp__hb-orchestration__run_mode", "tool_input": {"mode", "kind", "reason", "ownReview", "input", "context", ...}}.
"""
import datetime
import json
import os
import re
import subprocess
import sys
import unicodedata

sys.dont_write_bytecode = True  # 훅 폴더에 __pycache__를 남기지 않는다 (저장소에 섞이지 않게)
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # -I는 스크립트 폴더를 경로에 넣지 않는다
from push_guard import outbound_hits  # noqa: E402
from hook_common import warn  # noqa: E402

# 합친 모드의 옛 이름 → (모드, 종류). 서버(ModeNames.Merged)와 같다
MERGED = {'review_high': ('review_main', 'code'), 'perf_main': ('review_main', 'perf'), 'perf_high': ('review_main', 'perf'),
          'sub_self': ('sub_main', 'self'), 'sub_perf': ('sub_main', 'perf'), 'sub_security': ('sub_main', 'security'),
          'sub_direction': ('sub_main', 'direction')}
DEFAULT_KIND = {'review_main': 'code', 'sub_main': 'self'}  # kind를 비웠을 때 (modes.json Steps의 역할)
# ownReview를 쓸 수 있는 검토형 서브에이전트. 둘 이상이면 '+'로 잇고, 결과 원문도 이어 붙인다.
REVIEWERS = {'self-reviewer', 'perf-reviewer', 'security-reviewer'}
# 같은 자리의 Codex 리뷰 — 모드:종류 (direction은 ownReview에 쓰지 않는다)
CODEX_REVIEWERS = {'sub_main:self', 'sub_main:perf', 'sub_main:security'}
# 접두어 · 이름 모두 대소문자를 무시한다 — [ownreview:…]로 쓰면 검사를 건너뛰던 빈틈 (/self-review fffbc4440a C5)
OWN_REVIEW_TAG = re.compile(r'^\[ownReview:([^\]]*)\]', re.IGNORECASE)
# '## 읽은 파일 (추가)' · 앞 공백 · '###' · 탭 같은 변형 제목도 읽은 파일 절이다 (/cross-review 8722c947f7 security C9,
# /self-review security C9). 절의 끝은 Markdown 제목 모양 줄(ANY_HEAD)로 정한다.
READ_HEAD = re.compile(r'(?m)^[ \t]{0,3}#{2,}[ \t]+읽은[ \t]*파일')
ANY_HEAD = re.compile(r'^[ \t]{0,3}#{1,6}[ \t]')
FINDINGS_HEAD = re.compile(r'(?m)^[ \t]{0,3}#{1,6}[ \t]+지적')  # '# 지적'도 (/self-review security ddb47044d1 C6)
MAX_DEPTH = 4
PLAN_DAYS = 7
# reason 안 어디든 [plan:<파일 이름>.md] — 경로 구분자 · ':' · 앞뒤 공백은 받지 않는다 (docs/plans/ 안의 이름만)
PLAN_TAG = re.compile(r'\[plan:([^\]\\/:\s][^\]\\/:]*?\.md)\]', re.IGNORECASE)
# 형식이 틀린 태그(.md 빠짐 · 경로 · 공백)를 조용히 무시하면 날짜 검사로 통과해, 지정한 계획서가 확인된 줄 알게 된다 (40a070a849 C5)
PLAN_TAG_START = re.compile(r'\[plan:', re.IGNORECASE)
# input에 붙인 diff 덩어리 (줄 머리)
DIFF_BODY = re.compile(r'(?m)^(?:diff --git |@@ -\d+(?:,\d+)? \+\d+)')
# 결함 리뷰 context의 요청 · 계획서 · 작업 로그 경로 (경고만 — 오탐을 센 뒤 막기로 올린다)
ORIGIN_PATH = re.compile(r'(?:^|/)docs/(?:plans|worklog)/|(?:^|/)request\.md(?::|$)', re.IGNORECASE)


def deny(reason: str) -> None:
    print(f'[run_mode 차단] {reason}', file=sys.stderr)
    sys.exit(2)


def plan_dirs(root: str):
    for cur, dirs, _ in os.walk(root):
        depth = os.path.relpath(cur, root).count(os.sep) + (0 if cur == root else 1)
        # 무거운 폴더는 들어가지 않는다
        dirs[:] = [d for d in dirs if not d.startswith('.') and d not in ('node_modules', 'Library', 'bin', 'obj', 'Temp', 'Logs')]
        if os.path.basename(cur) == 'plans' and os.path.basename(os.path.dirname(cur)) == 'docs':
            yield cur
        if depth >= MAX_DEPTH:
            dirs[:] = []


def main_checkout(root: str) -> str | None:
    """root가 git 워크트리(또는 그 안 폴더)면 원래 저장소의 같은 폴더, 아니면 None."""
    r = subprocess.run(['git', '-C', root, 'rev-parse', '--path-format=absolute', '--git-common-dir', '--git-dir', '--show-prefix'],
                       capture_output=True, timeout=20)
    if r.returncode != 0:
        return None
    common, own, prefix = (r.stdout.decode('utf-8').split('\n') + [''])[:3]
    return os.path.join(os.path.dirname(common), prefix) if common != own and os.path.basename(common) == '.git' else None


def recent(day: datetime.date, today: datetime.date) -> bool:
    return 0 <= (today - day).days < PLAN_DAYS


def has_recent_plan(root: str, today: datetime.date) -> bool:
    """docs/plans/에 이름 앞 날짜나 고친 날이 최근 PLAN_DAYS일 안인 계획서가 있는지."""
    for d in plan_dirs(root):
        for name in os.listdir(d):
            if not name.endswith('.md'):
                continue
            try:
                if recent(datetime.date.fromisoformat(name[:10]), today):
                    return True
            except ValueError:
                pass
            if recent(datetime.date.fromtimestamp(os.path.getmtime(os.path.join(d, name))), today):
                return True
    return False


def norm(name: str) -> str:
    """한글 이름은 NFC로 맞춰 비교한다 — 파일 시스템이 NFD로 주면 있는 계획서도 '없다'로 막혔다 (40a070a849 C7)."""
    return unicodedata.normalize('NFC', name).lower()


def has_named_plan(root: str, name: str) -> bool:
    """[plan:이름] 태그의 계획서가 docs/plans/ 중 한 곳에 있는지 (대소문자 · NFC/NFD 무시)."""
    want = norm(name)
    return any(want in (norm(n) for n in os.listdir(d)) for d in plan_dirs(root))


def inside_subagent_in(item: str) -> bool:
    """'경로:줄 범위 (설명)' 항목의 경로가 subagent_in/ 폴더 안인지. 부분 문자열이 아니라 경로 구성 요소로 본다
    (not_subagent_in/ · subagent_in/../docs 거절, /cross-review 10bfc8de41 1-F10)."""
    path = item.split(' (', 1)[0].strip().strip('`')
    path = re.sub(r':\d+(?:-\d+)?(?:,\s*\d+(?:-\d+)?)*$', '', path)  # 끝의 :줄 범위
    parts = [p for p in path.replace('\\', '/').split('/') if p not in ('', '.')]
    if 'subagent_in' not in parts:
        return False
    after = parts[parts.index('subagent_in') + 1:]
    depth = 0
    for p in after:
        depth += -1 if p == '..' else 1
        if depth < 0:
            return False
    return bool(after)


def inside_work_folder(item: str) -> bool:
    """Codex 리뷰(sub_main)의 항목: 서버 작업 폴더 기준 상대 경로인지. 절대 경로 · 드라이브 · UNC · '~' · '..' 구성 요소는 거절."""
    path = item.split(' (', 1)[0].strip().strip('`')
    path = re.sub(r':\d+(?:-\d+)?(?:,\s*\d+(?:-\d+)?)*$', '', path)
    if not path or path[0] in '/\\~' or re.match(r'^[A-Za-z]:', path):
        return False
    parts = [p for p in path.replace('\\', '/').split('/') if p not in ('', '.')]
    return bool(parts) and '..' not in parts


SEARCH_LINE = re.compile(r'^(grep|glob)\s*:', re.IGNORECASE)


def read_item_ok(item: str, codex: bool = False) -> bool:
    """읽은 파일 항목 하나. 'Grep: …'·'Glob: …' 검색 기록 줄은 경로 모양 토큰(/·\\ 포함)이 있으면 모두 subagent_in/ 안이어야 하고,
    없으면 통과 (검색 기록은 폴더 밖 접근의 증거가 아님 — 읽기 차단 훅이 Grep·Glob path도 막는다).
    codex면 subagent_in/ 대신 작업 폴더 기준 상대 경로인지 본다."""
    inside = inside_work_folder if codex else inside_subagent_in
    if not SEARCH_LINE.match(item):
        return inside(item)
    paths = [t.strip('`\'",;()') for t in re.split(r'\s+', SEARCH_LINE.sub('', item)) if '/' in t or '\\' in t]
    return all(inside(p) for p in paths)


def self_review_problem(own: str, codex: bool = False) -> str | None:
    lines = own.replace('\r\n', '\n').split('\n')
    heads = [i for i, l in enumerate(lines) if l.startswith('## ')]
    if not any(lines[i].strip() == '## 지적' for i in heads):
        return "'## 지적' 절이 없다"
    read = [i for i, l in enumerate(lines) if READ_HEAD.match(l)]
    if not read:
        return "'## 읽은 파일' 절이 없다 (요약이 아니라 결과 원문을 넣어야 한다)"
    any_heads = [i for i, l in enumerate(lines) if ANY_HEAD.match(l)]
    items = []
    for head in read:  # 절이 여러 개여도 모두 검사 (두 번째 절에 숨은 폴더 밖 경로)
        end = next((i for i in any_heads if i > head), len(lines))
        body = [l.strip() for l in lines[head + 1:end] if l.strip()]
        # '- '가 아닌 줄(1. 경로 · * 경로 · 맨 경로)은 검사에서 빠지던 빈틈 (security-reviewer 7282089076 C11) — 경로 줄만 받는다
        if odd := [l for l in body if not l.startswith('- ')]:
            return f"'## 읽은 파일'에 '- '로 시작하지 않는 줄이 있다: {odd[0][:120]} (경로 줄만 쓰고 설명은 '## 비고'에)"
        items += [l[2:].strip() for l in body]
    if not items:
        return "'## 읽은 파일'에 항목이 없다"
    outside = [p for p in items if not read_item_ok(p, codex)]
    if outside and codex:
        return f"읽은 파일에 작업 폴더 기준 상대 경로가 아닌 줄이 있다: {outside[0][:120]} (결과를 그대로 쓰지 말고 사용자에게 알린다)"
    if outside:
        return f"읽은 파일 중 subagent_in/ 밖이 있다: {outside[0][:120]} (서브에이전트 결과를 그대로 쓰지 말고 사용자에게 알린다)"
    return None


def blocks_problem(own: str, agents: int, codex: bool = False) -> str | None:
    """이어 붙인 결과를 '## 지적' 절 제목(줄 맨 앞)마다 서브에이전트 블록으로 나눠, 블록마다 원문 형식을 검사한다
    (둘째 결과를 요약으로 바꿔도 통과하던 빈틈, /self-review fffbc4440a C1). 같은 원문을 두 번 붙인 것은 내용 비교 없이는 못 막는다."""
    lines = own.replace('\r\n', '\n').split('\n')
    starts = [i for i, l in enumerate(lines) if l.startswith('## ') and l.strip() == '## 지적']
    if len(starts) < agents:
        return f"태그의 서브에이전트 {agents}개인데 '## 지적' 절이 {len(starts)}개다 (결과 원문을 모두 이어 붙인다)"
    if agents < 2:
        return None
    for n, start in enumerate(starts):
        end = starts[n + 1] if n + 1 < len(starts) else len(lines)
        if (problem := self_review_problem('\n'.join(lines[start:end]), codex)) is not None:
            return f'{n + 1}번째 결과: {problem}'
    return None


def check(data: dict, today: datetime.date | None = None) -> None:
    if data.get('tool_name') != 'mcp__hb-orchestration__run_mode':
        return
    ti = data.get('tool_input') or {}
    # 키 이름은 대소문자·밑줄을 무시하고 찾는다 (MCP 클라이언트가 이름을 바꿔 넘겨도 검사가 빠지지 않게).
    by_key = {k.replace('_', '').lower(): v for k, v in ti.items()}
    mode = (by_key.get('mode') or '').strip().lower()
    kind = (by_key.get('kind') or '').strip().lower()
    mode, kind = MERGED.get(mode) or (mode, kind or DEFAULT_KIND.get(mode, ''))
    perf = mode == 'review_main' and kind == 'perf'
    code_review = mode == 'review_main' and not perf  # 모르는 kind도 코드 리뷰로 본다 (서버가 거절한다)
    defects = mode == 'review_main' or (mode == 'sub_main' and kind != 'direction')
    reason = (by_key.get('reason') or '').strip()
    own = by_key.get('ownreview') or ''
    # 자료 보충 재질문은 앞 실행에 이어 묻는 것이라 새 리뷰가 아니다. 서버가 kind를 받지 않아 성능 리뷰인지도 여기서는 모른다
    new_review = code_review and not by_key.get('followup')

    if tag := OWN_REVIEW_TAG.match(reason):
        agents = [a.strip().lower() for a in tag.group(1).split('+')]
        if unknown := [a for a in agents if a not in REVIEWERS | CODEX_REVIEWERS]:
            deny(f"reason 태그 '{tag.group(0)}'의 서브에이전트 '{unknown[0]}'를 모른다: {', '.join(sorted(REVIEWERS))} "
                 f"(Codex 리뷰면 {', '.join(sorted(CODEX_REVIEWERS))}) 중에서 '+'로 잇는다.")
        if len(set(agents)) != len(agents):
            deny(f"reason 태그 '{tag.group(0)}'에 같은 서브에이전트가 두 번 있다: 서브에이전트마다 한 번씩만 쓴다.")
        codex = all(a in CODEX_REVIEWERS for a in agents)
        if not codex and any(a in CODEX_REVIEWERS for a in agents):
            deny(f"reason 태그 '{tag.group(0)}'에 서브에이전트와 Codex 리뷰(sub_main)가 섞였다: 한쪽으로만 쓴다 "
                 "(한도 소진으로 서브에이전트로 넘어갔으면 둘 다 서브에이전트로).")
        # kind를 빠뜨리면 외부 리뷰어는 말없이 코드 리뷰를 한다
        if new_review and any(a in ('perf-reviewer', 'sub_main:perf') for a in agents):
            deny(f"reason 태그 '{tag.group(0)}'는 성능 리뷰인데 kind가 perf가 아니다: kind에 \"perf\"를 넣는다 (mode-steps.md \"성능 리뷰\").")
        problem = self_review_problem(own, codex) or blocks_problem(own, len(agents), codex)
        if problem is not None:
            keys = '' if own else f" (받은 입력 키: {', '.join(sorted(ti))})"
            deny(f'ownReview가 {"+".join(agents)} 결과 원문이 아니다: {problem}{keys}. /cross-review 3단계 · mode-steps.md "성능 리뷰": ownReview에는 리뷰어 결과 원문만 넣는다'
                 + (" (Codex 리뷰면 응답 본문 '## 지적'부터 끝까지, runId · '### 단계' 머리 줄과 '[경고]' 줄은 빼고)." if codex else '.'))
    # 태그가 빠지면 검사를 건너뛰던 빈틈 (security-reviewer 7282089076 C10).
    # 코드 리뷰는 /cross-review로만 부르고 ownReview는 늘 리뷰어 원문이다. 성능 리뷰는 설계안뿐이면 태그 없는 지휘자 의견 (mode-steps.md).
    elif code_review and own.strip():
        deny("review_main의 ownReview는 서브에이전트 결과 원문이다 — reason 맨 앞에 [ownReview:self-reviewer](둘이면 "
             "[ownReview:self-reviewer+security-reviewer])를 붙인다 (/cross-review 3단계).")
    elif READ_HEAD.search(own):
        deny("ownReview에 서브에이전트 결과 형식('## 읽은 파일')이 있는데 reason에 [ownReview:<서브에이전트>] 태그가 없다 — "
             '태그를 붙여 훅이 원문을 검사하게 한다 (/cross-review 3단계 · mode-steps.md "성능 리뷰").')
    # 성능 리뷰는 대상이 설계안뿐이면 태그 없는 지휘자 의견('## 지휘자 의견')을 쓴다. 서브에이전트 결과를 요약해 '## 지적'만 남긴 것은 막는다
    # (2026-10-19 사고 유형)
    elif perf and FINDINGS_HEAD.search(own):
        deny("태그 없는 성능 리뷰 ownReview에 '## 지적' 절이 있다 — perf-reviewer 결과면 원문 그대로 넣고 reason 맨 앞에 [ownReview:perf-reviewer], "
             "설계안에 대한 지휘자 의견이면 '## 지휘자 의견' 제목으로 쓴다 (mode-steps.md '성능 리뷰').")

    root = os.environ.get('CLAUDE_PROJECT_DIR') or data.get('cwd') or os.getcwd()
    text = by_key.get('input') or ''
    if hits := outbound_hits(text, root):
        deny('input에 밖(외부 모델)으로 내보내면 안 되는 값이 있다: ' + ', '.join(hits[:5])
             + ' — 비밀 값은 빼고, 경로는 프로젝트 루트 기준 상대 경로 · @이름/… 으로 쓴다 (crash 조사: 파일 경로 · 계정 · 키는 뺀다).')
    origin = []
    if defects:
        if DIFF_BODY.search(text):
            deny('input에 diff 본문이 있다 — CLAUDE.md "diff는 파일로": python -I .claude/scripts/review_prep.py <주제>로 만들고 그 출력의 항목을 context 맨 앞에 넣는다.')
        ctx = by_key.get('context') or []
        if isinstance(ctx, str):
            ctx = json.loads(ctx)
        paths = [str(c.get('path') or '') for c in ctx if isinstance(c, dict)]
        if any(p.lower().endswith('.diff') for p in paths) and not paths[0].lower().endswith('.diff'):
            deny('context에 .diff 파일이 있는데 첫 항목이 아니다 — diff 파일을 context 첫 항목으로 둔다 (CLAUDE.md "diff는 파일로").')
        origin = [p for p in paths if ORIGIN_PATH.search(p.replace('\\', '/'))]

    if new_review:
        plan = PLAN_TAG.search(reason)
        if plan is None and PLAN_TAG_START.search(reason):
            deny("reason의 [plan:…] 태그 형식이 틀렸다 — [plan:<계획서 파일 이름>.md] (docs/plans/ 안의 파일 이름만, 경로 · 앞뒤 공백 없이, .md 포함).")
        found = (lambda d: has_named_plan(d, plan.group(1))) if plan else (lambda d: has_recent_plan(d, today or datetime.date.today()))
        good = found(root) or ((main := main_checkout(root)) is not None and found(main))
        if plan:
            if not good:
                deny(f"reason의 [plan:{plan.group(1)}] 계획서가 프로젝트 안 docs/plans/에 없다 — 파일 이름(확장자 .md 포함)을 확인한다.")
        elif not good:
            deny(f"review_main 전에 계획서가 필요하다: 프로젝트 안 docs/plans/에 최근 {PLAN_DAYS}일 안의 날짜 이름이거나 {PLAN_DAYS}일 안에 고친 계획서가 없다. "
                 "그보다 오래된 작업이면 reason에 [plan:<계획서 파일 이름>.md]를 붙인다. "
                 "CLAUDE.md '계획서와 작업 로그': 계획서 없이 진행하던 작업이면 리뷰 전에 만들고 맨 위에 '사후 작성'이라고 표시한다.")

    if origin:
        try:  # 경고만 한다 — 알리다 실패해도(UTF-8로 못 쓰는 경로 등) 막지 않는다
            warn('H3', 'review-origin-context', f"결함 리뷰 {mode}({kind})의 context에 요청 · 계획서 · 작업 로그가 있다: {', '.join(origin[:3])} — "
                 'CLAUDE.md "input — 독립성": 결함 리뷰에는 요청 · 계획서 원문을 넣지 않는다 (원문 자료는 방향 리뷰에만). '
                 '꼭 함께 줘야 하면 input 첫 줄에 "코드 결함 찾기가 먼저, 원문은 결함인가 의도인가를 가를 때만 참고"를 쓴다.', 'PreToolUse')
        except Exception:
            pass


def main() -> None:
    try:
        sys.stderr.reconfigure(encoding='utf-8')
        # stdin은 바이트로 읽어 UTF-8로 푼다: Windows에서 파이프 stdin의 기본 인코딩은 cp949라
        # json.load(sys.stdin)이면 한글이 깨져 '## 지적'을 못 찾았다 (2026-10-19 실사용 오탐).
        check(json.loads(sys.stdin.buffer.read().decode('utf-8-sig')))
    except SystemExit:
        raise
    except Exception as ex:  # 실패하면 막는다
        deny(f'검사 중 오류 ({type(ex).__name__}: {ex}).')
    sys.exit(0)


if __name__ == '__main__':
    main()
