"""PreToolUse 훅 H2 (Bash · PowerShell의 git push): 공개 저장소로 나가기 전에 비밀 값과 무시해야 할 폴더를 막는다
(사용자 제약 "공개 저장소에 푸시하기 전에 비밀 값을 검사한다", /cross-review 10bfc8de41 반영).

- 형식 제한: push는 **단독 명령**으로 `git [-C 경로] push [--dry-run|-n] [-u|--set-upstream] [-v|-q] [원격 [소스[:대상]]]`만 받는다.
  다른 명령과 묶음(훅은 실행 전에 돌아 같은 명령의 commit을 못 본다) · cd류 · 명령 치환 · git 전역 옵션 · --all·--tags·강제 푸시 등은
  해석하지 않고 막는다 → "단순 형식으로 따로" 다시 하게 한다. heredoc · here-string 본문에 git push가 있으면 받는 명령이
  데이터 전용(cat · tee · git commit 등, hook_common.data_only)일 때만 통과.
  2026-11-07 오탐 완화: push 앞의 git log · status · diff · show, 뒤의 tail · head · Select-Object · grep(파이프 · 리다이렉트 없이),
  push의 2>&1 · 2>/dev/null은 받는다 (조각 이름은 경로 없는 이름만, --output · 파일 리다이렉트 · 괄호 없이).
  git stash push는 토큰의 하위 명령으로 가려 push가 아니다. 따옴표 속 'git push' 글자는 묶음이 git add · commit ·
  읽기 · cd류뿐이면 받는다 (커밋 메시지).
- 범위: 대상 원격에 없는 커밋 `<소스> --not --remotes=<원격>` (소스 기본 HEAD, 원격 기본 upstream → origin).
  merge 커밋은 첫 부모 기준 diff까지 본다. 경로는 -z(한글 경로가 인용·이스케이프되지 않게).
- 비밀 패턴: BUILT_IN(맞은 값에 FAKE_MARKERS가 있으면 시험용 가짜로 건너뜀) + 개인 값 파일 `$CLAUDE_PROJECT_DIR/.claude/push_guard.local.txt`
  (한 줄에 정규식 하나, #은 주석, 'allow: 정규식'은 예외). 개인 값 파일이 저장소에 추적되면 그 자체로 막는다. 한 줄의 모든 일치를 본다.
  커밋이 추가한 줄과 커밋 메시지를 본다.
- 무시 폴더: 커밋이 docs/image/ · GoldenSet/ · subagent_in/ · review_tmp/ 아래 파일을 추가하면 막는다.
- 커밋이 MAX_COMMITS(기본 300, 환경 변수 PUSH_GUARD_MAX_COMMITS)를 넘으면 막고 사람이 확인하게 한다 (첫 푸시 등, 훅 시간 초과 방지).
- 올릴 커밋의 시험(H14 commit_gate)이 실패했거나 끝나지 않았거나 기록이 없으면 한 번 막고 알린다. 같은 세션이 같은 상태로 다시 부르면 지나간다
  (--dry-run은 보지 않는다. 이 확인이 오류 나면 막지 않는다).
- 실패하면 막는다: git 정보를 못 얻으면 exit 2.

outbound_hits는 run_mode_guard(run_mode input)와 subagent_input_guard(web-searcher 위임 · SendMessage)가 불러 쓴다.

입력: stdin JSON {"session_id": ..., "tool_name": ..., "tool_input": {"command": ...}, "cwd": ...}.
"""
import os
import re
import subprocess
import sys

sys.dont_write_bytecode = True  # 훅 폴더에 __pycache__를 남기지 않는다 (저장소에 섞이지 않게)
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # -I는 스크립트 폴더를 경로에 넣지 않는다
from hook_common import CD, CHAIN, NESTED, NEUTRAL, chain_pieces, data_only, has_substitution, join_continuations, lex, log_warning, native_path, read_input, scan, shell_of, strip_bodies, tokenize  # noqa: E402

BUILT_IN = [
    r'sk-[A-Za-z0-9_-]{16,}',                 # OpenAI 등
    r'AIza[0-9A-Za-z_-]{20,}',                # Google API 키
    r'gh[pousr]_[A-Za-z0-9]{20,}',            # GitHub 토큰
    r'xox[abpr]-[A-Za-z0-9-]{10,}',           # Slack
    r'-----BEGIN [A-Z ]*PRIVATE KEY-----',
    r'(?i)(?:api[_-]?key|secret|password|token)\s*[:=]\s*["\'][^"\'\s]{12,}["\']',
]
# 시험용 가짜 값 (키 패턴 검출기 테스트 등): 맞은 값에 이 연속 문자열이 있으면 비밀로 보지 않는다 (내장 패턴만).
FAKE_MARKERS = ('abcdefghijklmnop', '1234567890abcdef', 'xxxxxxxxxxxxxxxx', 'example')
IGNORED_DIRS = [('docs', 'image'), ('GoldenSet',), ('subagent_in',), ('review_tmp',)]
LOCAL_FILE = os.path.join('.claude', 'push_guard.local.txt')
SHARE_FILE = os.path.join('.claude', 'share_guard.local.txt')  # 밖으로 나가는 글에서만 막는 프로젝트 패턴 (형식은 LOCAL_FILE과 같다)
# 펼친 사용자 폴더 경로 (C:\Users\<이름> · /c/Users/<이름> · /home/<이름>) — 계정 이름이 드러난다. %LOCALAPPDATA% · ~ 같은 변수 꼴은 아니다
# WSL /mnt/c/Users/<이름> · UNC \\host\c$\Users\<이름>도 (/cross-review 2cb5d051ff)
USER_DIRS = re.compile(r'(?i)(?<![A-Za-z0-9])[A-Z]:[\\/]+Users[\\/]+[^\\/\s"\'`<>|]+|(?<![\w.~-])/(?:[a-z]/|mnt/[a-z]/)?(?:Users|home)/[^/\s"\'`]+'
                       r'|\\\\[^\\\s]+\\[A-Z]\$\\Users\\[^\\\s"\'`<>|]+')
ALLOWED_PUSH_OPTIONS = {'--dry-run', '-n', '-u', '--set-upstream', '-v', '--verbose', '-q', '--quiet', '--porcelain'}

ROUGH = re.compile(r'\bgit(?:\.exe)?\b[^\n;&|]*?\bpush\b', re.IGNORECASE)
PUSH_WORD = re.compile(r'\bpush\b', re.IGNORECASE)
XARGS_GIT = re.compile(r'\bxargs\b[^\n;&|]*?\bgit(?:\.exe)?(?=[\s;&|)}]|$)', re.IGNORECASE)
# 명령 자리의 변수 확장 ($c · ${c} · PowerShell & $c) — 대입($x = …)은 아니다
DYNAMIC_NAME = re.compile(r'(?:^|[;&|(){}\n])\s*(?:&\s*|\.\s+)?\$\{?[A-Za-z_]\w*\}?(?=[ \t]+[^\s=])')
STATEMENT = re.compile(r'&&|\|\||;|\n')  # 파이프(|)는 나누지 않는다 — xargs 입력이 앞 조각에서 온다
# push와 묶어도 되는 조각: 앞에는 저장소를 바꾸지 않는 git 읽기, 뒤에는 출력 줄이기 (2026-11-07 집계: 묶음 오탐 5건이 이 모양)
GIT_LOOK = {'log', 'status', 'diff', 'show'}
AFTER_PUSH = {'tail', 'head', 'select-object', 'select', 'grep', 'select-string', 'sls'}
# 따옴표 속 'git push' 글자가 실행되지 않는 git 조각 (커밋 메시지)
TEXT_GIT = GIT_LOOK | {'add', 'commit'}
OUT_REDIRECT = re.compile(r'2>(?:&1|/dev/null|\$null)')
BUNDLED = ('git push가 다른 명령과 묶여 있다 — 훅은 명령이 실행되기 전에 돌아서, 같은 명령 안의 commit은 검사하지 못한다 '
           '(앞에 git log · status · diff · show, 뒤에 tail · head · Select-Object 같은 출력 줄이기만 받는다). ')


def hidden_push(text: str) -> bool:
    """실행되는 하위 명령을 볼 수 없는 꼴에 push가 있는지: 한 파이프라인 안의 xargs git + push 낱말(입력은 앞 조각에서 온다),
    한 명령 안의 변수 명령 이름 + push 낱말. 다른 명령 조각의 push는 엮지 않는다 (오탐 — 리뷰 f17e01ce58 · 지휘자 O2)."""
    for stmt in STATEMENT.split(text):
        if XARGS_GIT.search(stmt) and PUSH_WORD.search(stmt):
            return True
        if any(DYNAMIC_NAME.search(part) and PUSH_WORD.search(part) for part in stmt.split('|')):
            return True
    return False


def deny(reason: str) -> None:
    print(f'[푸시 차단] {reason}', file=sys.stderr)
    sys.exit(2)


SIMPLE = '단순 형식으로 따로 실행하라: `git [-C 경로] push [--dry-run] [-u] [원격 [브랜치]]` (커밋은 앞 호출에서 끝내 둔다).'


def git(repo: str, *args: str) -> str:
    r = subprocess.run(['git', '-C', repo, '-c', 'core.quotePath=false', *args], capture_output=True,
                       text=True, encoding='utf-8', errors='replace')
    if r.returncode != 0:
        raise RuntimeError(f'git {" ".join(args[:2])} 실패: {r.stderr.strip()[:200]}')
    return r.stdout


def read_patterns(path: str) -> tuple[list[re.Pattern], list[re.Pattern]]:
    """패턴 파일의 (막을 패턴, 예외 패턴). 'allow:'로 시작하는 줄은 예외 패턴(맞은 값에 적용). 파일이 없으면 빈 목록."""
    pats: list[re.Pattern] = []
    allows: list[re.Pattern] = []
    if not os.path.isfile(path):
        return pats, allows
    for line in open(path, encoding='utf-8-sig'):
        line = line.strip()
        if not line or line.startswith('#'):
            continue
        if line.startswith('allow:'):
            allows.append(re.compile(line[len('allow:'):].strip()))
        else:
            pats.append(re.compile(line))
    return pats, allows


def load_patterns(project_dir: str) -> tuple[list[re.Pattern], list[re.Pattern], str | None]:
    """(막을 패턴, 예외 패턴, 개인 값 파일 경로)."""
    local = os.path.join(project_dir, LOCAL_FILE)
    pats, allows = read_patterns(local)
    return [re.compile(p) for p in BUILT_IN] + pats, allows, local if os.path.isfile(local) else None


def outbound_hits(text: str, project_dir: str) -> list[str]:
    """외부 모델 · 웹 검색으로 나가는 글(run_mode input · web-searcher 위임 메시지)의 비밀 · 개인 값 · 프로젝트 패턴 · 펼친 사용자 폴더 경로.
    가짜 값 표식은 봐주지 않는다. 작업 경로(드라이브 경로) · 무시 폴더 언급은 받는다 (사용자 결정 2026-11-07 "비밀 값 + 사용자 폴더 경로")."""
    secret_pats, allows, _ = load_patterns(project_dir)
    local_pats, local_allows = read_patterns(os.path.join(project_dir, SHARE_FILE))
    allows += local_allows
    rules = [(p, '비밀 · 개인 값') for p in secret_pats] + [(p, '프로젝트 패턴') for p in local_pats] + [(USER_DIRS, '사용자 폴더 경로')]
    hits = []
    for no, line in enumerate(text.splitlines() or [''], 1):
        for pat, name in rules:
            for found in pat.finditer(line):
                token = re.match(r'\s*\S*', line[found.start():]).group(0).strip()
                if any(a.search(token) for a in allows):
                    continue
                hits.append(f'{no}줄 {name} ({mask(token)})')
    return hits


def is_fake(value: str, allows: list[re.Pattern], builtin: bool) -> bool:
    if any(a.search(value) for a in allows):
        return True
    return builtin and any(m in value.lower() for m in FAKE_MARKERS)


def ignored(path: str) -> str | None:
    parts = path.replace('\\', '/').split('/')[:-1]  # 폴더 부분만
    for rule in IGNORED_DIRS:
        n = len(rule)
        for i in range(len(parts) - n + 1):
            if tuple(parts[i:i + n]) == rule:
                return '/'.join(rule) + '/'
    return None


def mask(s: str) -> str:
    return s[:4] + '…' if len(s) > 4 else '…'


def parse_push(toks: list[str]) -> tuple[str | None, str | None, str | None]:
    """(-C 경로, 원격, 소스). 허용 형식이 아니면 deny."""
    if not toks or re.sub(r'\.exe$', '', toks[0].replace('\\', '/').rsplit('/', 1)[-1].lower()) != 'git':
        deny('git push 앞에 다른 명령이 있다. ' + SIMPLE)
    i, repo = 1, None
    while i < len(toks) and toks[i] != 'push':
        if toks[i] == '-C' and i + 1 < len(toks) and repo is None:
            repo, i = toks[i + 1], i + 2
            continue
        deny(f"git 전역 옵션 '{toks[i]}'은(는) 받지 않는다 (-C 하나만). " + SIMPLE)
    if i >= len(toks):
        deny('push를 찾지 못했다. ' + SIMPLE)
    positional = []
    for t in toks[i + 1:]:
        if t.startswith('-'):
            if t not in ALLOWED_PUSH_OPTIONS:
                deny(f"push 옵션 '{t}'은(는) 받지 않는다 (--all·--tags·--mirror·강제 푸시 등은 검사 범위를 정할 수 없다). " + SIMPLE)
            continue
        positional.append(t)
    if len(positional) > 2:
        deny('refspec은 하나만 받는다. ' + SIMPLE)
    remote = positional[0] if positional else None
    source = None
    if len(positional) == 2:
        spec = positional[1]
        if spec.startswith('+') or spec.startswith(':'):
            deny(f"refspec '{spec}' — 강제 푸시·원격 삭제는 받지 않는다. " + SIMPLE)
        source = spec.split(':', 1)[0]
    return repo, remote, source


def resolve_remote(top: str, remote: str | None) -> str:
    remotes = git(top, 'remote').split()
    if remote is not None:
        if remote not in remotes:
            deny(f"원격 '{remote}'이(가) 없다 (URL 직접 지정은 받지 않는다). 있는 원격: {', '.join(remotes) or '없음'}.")
        return remote
    try:
        upstream = git(top, 'rev-parse', '--abbrev-ref', '--symbolic-full-name', '@{u}').strip()
        if '/' in upstream and upstream.split('/', 1)[0] in remotes:
            return upstream.split('/', 1)[0]
    except RuntimeError:
        pass
    if 'origin' in remotes:
        return 'origin'
    deny('대상 원격을 정하지 못했다 (upstream·origin 없음). 원격 이름을 적어라.')
    return ''


def scan_names(top: str, rng: list[str]) -> None:
    # -z: 경로를 인용·이스케이프하지 않고 NUL로 구분 ("A\0path\0", "R100\0old\0new\0")
    out = git(top, 'log', '-z', '--name-status', '--format=', '--diff-merges=first-parent', *rng)
    fields = [f for f in out.split('\0')]
    i = 0
    while i < len(fields):
        status = fields[i].strip('\n')
        if not status:
            i += 1
            continue
        if status[:1] in 'RC':
            path, i = fields[i + 2] if i + 2 < len(fields) else '', i + 3
        else:
            path, i = fields[i + 1] if i + 1 < len(fields) else '', i + 2
        if status[:1] in 'ACR' and (rule := ignored(path)) is not None:
            deny(f"'{path}' — {rule} 아래 파일은 저장소에 올리지 않는다 (사내 시안·평가 입력·리뷰 사본). .gitignore를 확인하라.")


def secrets(line: str, where: str, pats: list[re.Pattern], allows: list[re.Pattern]) -> list[str]:
    """한 줄의 모든 일치 (앞의 가짜 값 뒤에 진짜 값이 있어도)."""
    return [f'{where}: {mask(found.group(0))} (패턴 {p.pattern[:30]})' for k, p in enumerate(pats) for found in p.finditer(line)
            if not is_fake(found.group(0), allows, builtin=k < len(BUILT_IN))]


def scan_messages(top: str, rng: list[str], pats: list[re.Pattern], allows: list[re.Pattern]) -> list[str]:
    hits = []
    for entry in filter(None, git(top, 'log', '-z', '--format=%h%n%B', *rng).split('\0')):
        commit, _, body = entry.partition('\n')
        for line in body.splitlines():
            hits += secrets(line, f'{commit} 커밋 메시지', pats, allows)
    return hits


def scan_lines(top: str, rng: list[str], pats: list[re.Pattern], allows: list[re.Pattern]) -> list[str]:
    patch = git(top, 'log', '-p', '--no-color', '--format=commit %h', '--diff-merges=first-parent', *rng)
    hits, commit, file, in_hunk = [], '?', '?', False
    for line in patch.splitlines():
        # hunk 안의 줄은 ' ' · '+' · '-' · '\'로만 시작한다 — 내용이 '++ '로 시작하는 추가 줄('+++ …')도 머리글로 보지 않는다.
        if in_hunk and line[:1] in (' ', '+', '-', '\\'):
            if line.startswith('+'):
                hits += secrets(line[1:], f'{commit} {file}', pats, allows)
            continue
        in_hunk = False
        if line.startswith('commit '):
            commit = line[7:]
        elif line.startswith('+++ '):
            file = line[6:] if line.startswith('+++ b/') else line[4:]
        elif line.startswith('@@'):
            in_hunk = True
    return hits


def git_sub(toks: list[str]) -> str:
    """git [-C 경로] <하위 명령> — 하위 명령 이름 (git이 아니면 '')."""
    if not toks or re.sub(r'\.exe$', '', toks[0].replace('\\', '/').rsplit('/', 1)[-1].lower()) != 'git':
        return ''
    rest = toks[1:]
    while len(rest) > 1 and rest[0] == '-C':
        rest = rest[2:]
    return rest[0].lower() if rest else ''


def redirected(visible_toks: list[str]) -> bool:
    """파일로 쓰는 리다이렉트 (낱말에 붙여 쓴 echo ok>f 포함 · 2>&1 · 2>/dev/null · 2>$null 빼고). 보이는 글 토큰으로 본다 — 따옴표 속 '>'는 글자."""
    return '>' in OUT_REDIRECT.sub(' ', ' '.join(visible_toks))


def plain_name(toks: list[str]) -> str:
    """조각의 명령 이름 — 경로가 붙은 실행 파일(./ls · tools/cat)은 이름만 같은 다른 프로그램일 수 있어 ''."""
    return '' if not toks or re.search(r'[\\/]', toks[0]) else re.sub(r'\.exe$', '', toks[0].lower())


def git_only(stripped: str, shell: str) -> bool:
    """묶음의 모든 조각이 git add · commit · 읽기 명령 · cd류뿐인가 — 커밋 메시지 따옴표 속 'git push' 글자는 실행되지 않는다."""
    for seg in CHAIN.split(stripped):
        toks = tokenize(seg.strip(), shell)
        if not toks:
            continue
        if toks[0].lower() in NEUTRAL:
            continue
        if plain_name(toks) != 'git' or git_sub(toks) not in TEXT_GIT or redirected(toks) or writes_file(toks):
            return False
    return True


def writes_file(toks: list[str]) -> bool:
    """git log · diff · show의 --output(줄임 --ou… 포함) — 검사 뒤 같은 명령 안에서 브랜치 ref 등 파일을 바꿀 수 있다 (/cross-review 2cb5d051ff 1-F1)."""
    return any(t.lower().startswith('--ou') for t in toks[1:])


def push_piece(cmd: str, stripped: str, shell: str) -> list[str] | None:
    """git push가 묶인 명령: 앞에는 git 읽기 명령(log · status · diff · show)만, 뒤에는 출력 줄이기(tail · head · Select-Object 등)만 받고
    push 조각의 원문 토큰을 돌려준다 (git stash push만 있으면 None). add · commit 등 저장소를 바꾸는 명령과 묶이면 막는다
    (훅은 실행 전에 돌아 같은 명령의 commit을 못 본다). 조각 이름은 경로 없는 이름만, 파일 쓰기 · 괄호 · 중괄호가 있으면 막는다."""
    pieces = chain_pieces(cmd, stripped, shell)
    if pieces is None:
        deny(BUNDLED + SIMPLE)
    # git stash push는 push가 아니다 — 정규식이 아니라 토큰의 하위 명령으로 가린다 (경로 · 값이 stash로 끝나는 진짜 push를 놓치지 않게)
    pushes = [i for i, (v, r) in enumerate(pieces) if ROUGH.search(' '.join(v)) and git_sub(r) != 'stash']
    if not pushes:
        return None
    if len(pushes) != 1:
        deny(BUNDLED + SIMPLE)
    at = pushes[0]
    for i, (v, toks) in enumerate(pieces):
        if i == at:
            continue
        name = plain_name(toks)
        ok = (name == 'git' and git_sub(toks) in GIT_LOOK and not writes_file(toks)) if i < at else name in AFTER_PUSH
        if not ok or redirected(v) or NESTED.search(' '.join(v)):
            deny(BUNDLED + SIMPLE)
    return pieces[at][1]


def check(data: dict) -> None:
    tool = data.get('tool_name', '')
    if tool not in ('Bash', 'PowerShell'):
        return
    shell = shell_of(tool)
    raw = join_continuations((data.get('tool_input') or {}).get('command') or '', shell)
    cmd = strip_bodies(raw, shell)
    stripped, inner = scan(cmd, shell)
    # 본문을 셸 · 실행기에 넘기면 본문이 곧 명령이다 — 본문(따옴표 있든 없든)에 git push가 있으면 데이터 전용 명령만 받는다
    lx = lex(raw, shell)
    # 따옴표를 지운 판도 본다 (쪼갠 이름 gi""t push)
    if any(ROUGH.search(body) or ROUGH.search(re.sub(r'[\'"`]', '', body)) or hidden_push(body)
           for body in lx.bodies) and not data_only(stripped, inner, shell):
        deny('heredoc · here-string 본문에 git push가 있는데 받는 명령이 데이터 전용(cat · tee · git commit · Set-Content 등)이 아니다 — '
             '훅이 그 본문을 명령으로 검사하지 못한다. ' + SIMPLE)
    # 실행 대상을 훅이 볼 수 없는 꼴 (셸 퍼징이 찾음): 하위 명령이 xargs 입력으로 들어가는 git, 변수에 담은 명령 이름.
    # 따옴표를 지운 글 어디든 push 낱말이 있으면 막는다 (push 없는 xargs git log · $c status는 받는다)
    # 글을 실행하지 않는 명령(echo 'xargs git push' · git commit -m …)은 받는다 (리뷰 f17e01ce58 C2)
    if hidden_push(lx.unquoted(raw)) and not data_only(stripped, inner, shell, readers=True):
        deny('xargs로 git을 돌리거나 명령 이름을 변수($c · ${c})로 쓰면 실제로 실행되는 하위 명령을 훅이 볼 수 없다 — git push를 직접 적어라. ' + SIMPLE)
    rough = ROUGH.search(stripped + '\n' + '\n'.join(inner))
    if rough and has_substitution(stripped, inner, shell):  # 따옴표 검사보다 먼저 — 이쪽 안내가 더 정확하다
        deny('git push가 명령 치환($( ) · 백틱) 안이나 함께 있다. ' + SIMPLE)
    # 따옴표 문자열 속 git push (bash -c "…" · iex "…" 등): 글을 실행하지 않는 명령만 받는다
    # 따옴표 · 백틱을 지운 글 전체도 본다 — 겹친 따옴표(bash -c "git -C "$R" push") · 쪼갠 이름(gi""t push) (/self-review security ddb47044d1 C1 · C5)
    joined = not rough and ROUGH.search(lx.unquoted(raw))
    if (joined or any(ROUGH.search(re.sub(r'[\'"`]', ' ', q)) for q in lx.quoted)) and not data_only(stripped, inner, shell, readers=True) \
            and not git_only(stripped, shell):
        deny('따옴표 문자열 안에 git push가 있는데 받는 명령이 글을 실행하지 않는 명령(grep · echo · git commit 등)이 아니다 — '
             '셸에 명령 문자열을 넘기지 말고 직접 실행하라. ' + SIMPLE)
    if not rough:
        return
    if CD.search(stripped):
        deny('git push와 cd가 함께 있다 (검사할 저장소가 달라진다). -C로 저장소를 지정하라. ' + SIMPLE)
    toks = push_piece(cmd, stripped, shell) if CHAIN.search(stripped.strip()) else tokenize(cmd.strip(), shell)
    if toks is None or git_sub(toks) == 'stash':
        return  # git stash push (로컬)

    repo, remote, source = parse_push([t for t in toks if not OUT_REDIRECT.fullmatch(t)])
    cwd = data.get('cwd') or os.getcwd()
    repo = native_path(repo) if repo else cwd
    if not os.path.isabs(repo):
        repo = os.path.join(cwd, repo)
    top = git(repo, 'rev-parse', '--show-toplevel').strip()
    remote = resolve_remote(top, remote)
    source = source or 'HEAD'
    git(top, 'rev-parse', '--verify', '--quiet', f'{source}^{{commit}}')
    rng = [source, '--not', f'--remotes={remote}']

    project_dir = os.environ.get('CLAUDE_PROJECT_DIR') or cwd
    pats, allows, local = load_patterns(project_dir)
    # 개인 값 파일이 이 저장소에 들어 있으면 그 자체가 유출이다.
    if local is not None and os.path.normcase(os.path.realpath(local)).startswith(os.path.normcase(os.path.realpath(top)) + os.sep):
        rel = os.path.relpath(local, top).replace('\\', '/')
        if git(top, 'ls-files', rel).strip():
            deny(f'개인 패턴 파일 {rel}이(가) 저장소에 추적되고 있다. git rm --cached 후 .gitignore에 넣어라.')

    limit = int(os.environ.get('PUSH_GUARD_MAX_COMMITS') or 300)
    count = int(git(top, 'rev-list', '--count', *rng).strip() or 0)
    if count > limit:
        deny(f"'{remote}'에 없는 커밋이 {count}개다 (상한 {limit}) — 첫 푸시 등은 사람이 확인하고 직접 푸시하라 (! 명령).")
    if count == 0:
        return

    scan_names(top, rng)
    hits = scan_messages(top, rng, pats, allows) + scan_lines(top, rng, pats, allows)
    if hits:
        shown = '; '.join(hits[:5]) + (f' 외 {len(hits) - 5}건' if len(hits) > 5 else '')
        deny(f"'{remote}'에 없는 커밋에 비밀 값 모양이 {len(hits)}건 있다: {shown}. 지우고 커밋을 고친 뒤(공개 저장소면 키도 교체) 다시 푸시하라.")
    if not {'--dry-run', '-n'} & set(toks) and (problem := untested(top, rng, data.get('session_id') or '')) is not None:
        deny(problem)


def untested(top: str, rng: list[str], session: str) -> str | None:
    """올릴 커밋의 시험이 통과로 끝나지 않았으면 알릴 글 (commit_gate.push_problem). 확인이 오류 나면 막지 않는다."""
    try:
        from commit_gate import push_problem
        return push_problem(top, rng, session)
    except Exception as ex:
        log_warning('H14', 'commit-gate-error', f'push 확인: {type(ex).__name__}: {ex}')
        return None


def main() -> None:
    try:
        sys.stderr.reconfigure(encoding='utf-8')
        check(read_input())
    except SystemExit:
        raise
    except Exception as ex:  # 실패하면 막는다
        deny(f'검사 중 오류 ({type(ex).__name__}: {ex}). 검사가 돌지 않았으므로 막는다.')
    sys.exit(0)


if __name__ == '__main__':
    main()
