"""리뷰 준비를 한 줄로: diff 파일 만들기 + (서브에이전트를 쓰면) subagent_in/<날짜>_<주제>/에 입력 복사 · SHA-256 확인.

사용 (프로젝트 루트에서):
  python -I .claude/scripts/review_prep.py <주제> [--root <저장소>] [--path <파일 · 폴더>]... [--base <커밋> | --range <A..B> | --no-diff]
         [--sub <서브에이전트>[+<서브에이전트>] [--copy <폴더>]… [--mode auto|code|text]]

만드는 것
- review_tmp/<날짜>_<주제>.diff — 지금 작업 트리와 --base(기본 HEAD)의 차이, --range면 두 커밋의 차이. --no-diff면 만들지 않는다 (기존 코드 점검).
  - 새 파일은 --path 안에 든 것만 넣는다. --path가 없으면 넣지 않고 이름을 알린다 (남의 새 파일이 외부 리뷰어에게 가지 않게).
  - 진짜 .git은 건드리지 않는다 — 임시 폴더의 인덱스 사본에만 git add -N을 한다 (같은 저장소를 쓰는 다른 세션의 커밋에 섞이지 않게).
  - 비밀 모양 이름 · 계획서 · 작업 로그 · 리뷰 임시 폴더, 이진이거나 2MB 넘는 새 파일은 빼고 알린다. 이름이 바뀐 파일은 삭제와 추가로 나눠 각각 이름을 본다.
  - --path · --copy가 작업 트리에도 diff에도 없는 이름이면(오타 · 대소문자) 실패한다.
- --sub면 subagent_in/<날짜>_<주제>/ 에
  - diff, REVIEW_GUIDELINES.md (대상 저장소 것, 없으면 지금 프로젝트 것. evidence-collector만 부르면 안 넣는다)
  - _SUBAGENT_MISTAKES.md (.claude/mistakes/<이름>.md에 항목이 있을 때. 둘이면 '## <이름>'으로 이어 붙인다)
  - repo/ — 저장소 사본 (subagent_copy_tracked.py와 같은 규칙). 범위는 --root 전체이고, --copy를 주면 그 폴더들과 --path만이다
    (--path만으로 좁히지 않는다 — 리뷰어가 diff 밖의 호출부 · 정의를 찾아야 한다). 빠진 것 가운데 지시 · 규칙 파일은 target/에 이름을 바꿔 둔다.
  - direction-reviewer는 코드를 받지 않으므로 여기서 다루지 않는다 (subagent_copy.py).

출력: context에 그대로 넣을 diff 항목, 뺀 것 · 주의할 것, 만든 폴더, 끝나면 지울 것. 이미 있는 이름이면 덮지 않고 실패한다 (exit 1).
"""
import argparse
import datetime
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import subagent_copy as flat  # noqa: E402
import subagent_copy_tracked as tracked  # noqa: E402
from temp_tree import remove_tree  # noqa: E402

SUBS = ('self-reviewer', 'perf-reviewer', 'security-reviewer', 'evidence-collector')
GUIDE = 'REVIEW_GUIDELINES.md'
TEMP_DIRS = ('review_tmp', 'subagent_in')
SPLIT_LINES = 1500  # 이보다 길면 서브에이전트 리뷰를 범위로 나누라고 알린다


def fail(message: str):
    raise SystemExit('[실패] ' + message)


class Repo:
    """대상 저장소. 인덱스 사본을 쓰는 git 실행을 모은다."""

    def __init__(self, root: str, tmp: str):
        self.git = tracked.git_exe()
        self.lfs = os.path.join(tmp, 'lfs')  # git lfs가 고친 파일을 비교하면서 .git/lfs에 객체를 쓰지 않게
        self.root = os.path.abspath(root)
        self.top = self.run('rev-parse', '--show-toplevel').decode('utf-8').strip()
        index = os.path.join(self.root, self.run('rev-parse', '--git-path', 'index').decode('utf-8').strip())  # GIT_INDEX_FILE을 주기 전에 묻는다
        objects = os.path.join(self.root, self.run('rev-parse', '--git-path', 'objects').decode('utf-8').strip())
        # add -N이 쓰는 빈 객체도 임시 폴더에 둔다 — Codex 샌드박스에서는 .git이 읽기 전용이다
        self.env = dict(os.environ, GIT_INDEX_FILE=os.path.join(tmp, 'index'), GIT_OBJECT_DIRECTORY=os.path.join(tmp, 'objects'),
                        GIT_ALTERNATE_OBJECT_DIRECTORIES=objects)
        os.mkdir(self.env['GIT_OBJECT_DIRECTORY'])
        if os.path.isfile(index):
            shutil.copy2(index, self.env['GIT_INDEX_FILE'])  # 시각까지 — git은 인덱스 시각과 같은 때 고친 파일만 내용을 다시 본다

    def run(self, *args: str, cwd: str | None = None, stdin: bytes | None = None) -> bytes:
        cmd = [self.git, '-c', 'core.fsmonitor=false', '-c', 'core.quotePath=false', '-c', f'lfs.storage={self.lfs}', '-C', cwd or self.root, *args]
        return subprocess.run(cmd, input=stdin, capture_output=True, check=True, env=getattr(self, 'env', None)).stdout

    def names(self, *args: str, cwd: str | None = None) -> list[str]:
        return [p for p in self.run(*args, cwd=cwd).decode('utf-8').split('\0') if p]


def left_out(rel: str) -> str | None:
    """diff에 넣지 않는 이유. 지시 · 규칙 파일(.claude · CLAUDE.md 등)은 리뷰 대상일 수 있어 넣는다."""
    if tracked.SECRET.search(rel):
        return '비밀 모양 이름'
    if tracked.SKIP_DOCS.search(rel) or any(p in TEMP_DIRS for p in rel.split('/')[:-1]):
        return '계획서 · 작업 로그 · 리뷰 임시 파일'
    return None


def new_file_problem(full: str) -> str | None:
    if full.endswith(os.sep):  # git은 안에 다른 저장소가 있는 폴더를 '폴더/' 하나로 준다
        return '중첩 저장소'
    if os.path.islink(full):
        return '링크'
    if os.path.getsize(full) > tracked.MAX_FILE:
        return '2MB 넘음'
    with open(full, 'rb') as f:
        return '이진' if b'\0' in f.read(8192) else None


def shown(title: str, names: list[str], limit: int = 20) -> list[str]:
    more = [f'  … 외 {len(names) - limit}개'] if len(names) > limit else []
    return [title, *(f'  {n}' for n in names[:limit]), *more]


def check_paths(repo: Repo, option: str, paths: list[str], revs: list[str]) -> None:
    """작업 트리에도, revs의 차이(지운 파일)에도 없는 경로면 SystemExit — git은 맞는 것이 없는 경로를 조용히 넘긴다."""
    for p in paths:
        if not (repo.names('ls-files', '-z', '--cached', '--others', '--exclude-standard', '--', f':(literal){p}')
                or repo.names('diff', '--name-only', '--no-renames', '-z', *revs, '--', f':(literal){p}')):
            fail(f'{option}에 맞는 파일이 없다 (--root 기준, 대소문자 구분, .gitignore 대상은 뺌): {p}')


def make_diff(repo: Repo, paths: list[str], base: str, rng: str | None) -> tuple[bytes, list[str]]:
    """(diff 내용, 알릴 줄). 바뀐 것이 없으면 SystemExit."""
    notes: list[str] = []
    scope = [f':(literal){p}' for p in paths] or ['.']
    skipped: list[str] = []
    if rng:
        revs = [rng]
    else:
        revs = [base]
        fresh = repo.names('ls-files', '-z', '--others', '--exclude-standard', '--full-name', '--', *scope)
        fresh = [p for p in fresh if not left_out(p)]
        if paths:
            add = []
            for rel in fresh:
                if why := new_file_problem(os.path.join(repo.top, *rel.split('/'))):
                    skipped.append(f'{rel} (새 파일, {why})')
                else:
                    add.append(rel)
            if add:
                repo.run('--literal-pathspecs', 'add', '-N', '--pathspec-from-file=-', '--pathspec-file-nul',
                         cwd=repo.top, stdin='\0'.join(add).encode('utf-8'))
        elif fresh:
            notes += shown(f'[주의] 새 파일 {len(fresh)}개는 diff에 없다 — 리뷰 대상이면 --path로 넣어 다시 만든다:', fresh)
    # --no-renames: 이름이 바뀐 파일은 --name-only가 새 이름만 준다 — 옛 이름이 빼는 이름이면 그 내용이 diff에 남는다
    changed = repo.names('diff', '--name-only', '--no-renames', '-z', *revs, '--', *scope)
    drop = [p for p in changed if left_out(p)]
    skipped += [f'{p} ({left_out(p)})' for p in drop]
    if skipped:
        notes += shown(f'뺀 것 {len(skipped)}개:', skipped)
    if len(drop) == len(changed):
        fail('\n'.join(['바뀐 것이 없다 (기존 코드 점검이면 --no-diff).', *notes]))
    body = repo.run('diff', '--no-renames', '--no-color', '--no-ext-diff', '--no-textconv', '--src-prefix=a/', '--dst-prefix=b/', *revs, '--',
                    *scope, *(f':(exclude,top,literal){p}' for p in drop))
    if rng:
        end = re.split(r'\.{2,3}', rng)[1] or 'HEAD'
        moved = set(repo.names('diff', '--name-only', '--no-renames', '-z', end, '--', *scope)) & set(changed)
        if moved:
            notes += shown(f'[주의] 작업 트리가 {end}와 다른 파일 {len(moved)}개 — repo/ 사본 · 첨부 코드는 지금 작업 트리 내용이다:', sorted(moved))
    notes.insert(0, f'  바뀐 파일 {len(changed) - len(drop)}개')
    return body, notes


def copy_checked(src: str, dst: str) -> None:
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    shutil.copyfile(src, dst)
    if flat.sha256(src) != flat.sha256(dst):
        fail(f'SHA-256이 다르다: {src} → {dst}')


def sub_input(repo: Repo, out: str, subs: list[str], scope: list[str], mode: str, diff_file: str | None) -> list[str]:
    lines = []
    if diff_file:
        copy_checked(diff_file, os.path.join(out, os.path.basename(diff_file)))
    if subs != ['evidence-collector']:
        guide = next((g for g in (os.path.join(repo.top, GUIDE), GUIDE) if os.path.isfile(g)), None)
        if not guide:
            fail(f'{GUIDE}가 대상 저장소에도 지금 프로젝트에도 없다')
        copy_checked(guide, os.path.join(out, GUIDE))
        lines.append(f'  {GUIDE} ← {guide}')
    lists = [(s, m) for s in subs if (m := flat.mistakes_file(s))]
    if len(lists) == 1:
        copy_checked(lists[0][1], os.path.join(out, '_SUBAGENT_MISTAKES.md'))
    elif lists:
        with open(os.path.join(out, '_SUBAGENT_MISTAKES.md'), 'w', encoding='utf-8', newline='\n') as f:
            for name, path in lists:
                with open(path, encoding='utf-8') as src:
                    f.write(f'## {name}\n\n{src.read().strip()}\n\n')
    if lists:
        lines.append('  _SUBAGENT_MISTAKES.md ← ' + ' · '.join(name for name, _ in lists))
    try:
        summary, missing = tracked.copy_files(repo.root, os.path.join(out, 'repo'), scope, mode, diff_file)
    except SystemExit as ex:  # 상한 넘음 — diff와 지침은 두고, 대상 파일은 지휘자가 고른다
        return [*lines, f'[주의] repo/ 사본을 못 만들었다: {ex.code}',
                '  --copy로 폴더를 좁혀 다시 만들거나,', f'  대상 파일(정의 · 호출부 · 설정 · 시험 포함)을 골라 subagent_copy.py --out {out} 로 넣는다 (--agent 없이 — 실수 목록은 이미 넣었다).']
    lines.append('  repo/: ' + summary)
    left, folders = [], set()
    for rel, why in sorted(missing.items()):
        if left_out(rel) or why in ('링크', '큼', '이진'):
            left.append(f'{rel} ({why})')
            continue
        if any(d.lower() in flat.RENAME_DIRS for d in rel.split('/')[:-1]):
            folders.add(f"{repo.top}/{rel.rsplit('/', 1)[0]}")  # 다른 워크트리를 볼 때 지금 폴더의 것을 복사하지 않게 전체 경로로
        name = 'target/' + flat.safe_name(rel)
        copy_checked(os.path.join(repo.top, *rel.split('/')), os.path.join(out, *name.split('/')))
        lines.append(f'  {name} ← {rel}')
    if left:
        lines += shown('[주의] diff에 있지만 사본에 없는 파일:', left)
    if folders:
        lines += shown(f'[주의] 이 폴더의 바뀌지 않은 파일은 repo/에 없다 — 호출부 · 시험을 봐야 하면 subagent_copy.py --out {out} <폴더> 로 넣는다 (--agent 없이):', sorted(folders))
    return lines


def main() -> None:
    sys.stdout.reconfigure(encoding='utf-8')
    sys.stderr.reconfigure(encoding='utf-8')
    ap = argparse.ArgumentParser()
    ap.add_argument('topic')
    ap.add_argument('--root', default='.')
    ap.add_argument('--path', action='append', default=[])
    ap.add_argument('--sub', default='')
    ap.add_argument('--copy', action='append', default=[])
    ap.add_argument('--mode', choices=['auto', 'code', 'text'], default='auto')
    what = ap.add_mutually_exclusive_group()
    what.add_argument('--base', default='HEAD')
    what.add_argument('--range', dest='rng')
    what.add_argument('--no-diff', action='store_true')
    a = ap.parse_args()

    made: list[str] = []
    tmp = tempfile.mkdtemp(prefix='hb-review-')
    try:
        if not re.fullmatch(r'\w[\w.-]*', a.topic):
            fail(f'주제에는 글자 · 숫자 · . _ - 만 쓴다: {a.topic}')
        subs = [s for s in a.sub.split('+') if s]
        if unknown := [s for s in subs if s not in SUBS]:
            fail(f'--sub에 쓸 수 없는 이름: {", ".join(unknown)} (쓸 수 있는 것: {" · ".join(SUBS)}. direction-reviewer는 subagent_copy.py)')
        if a.rng and not re.fullmatch(r'[^.\s-]\S*?\.{2,3}\S*', a.rng):
            fail(f'--range는 A..B 꼴이다: {a.rng}')
        if a.base.startswith('-'):
            fail(f'--base가 이상하다: {a.base}')
        if a.no_diff and not subs:
            fail('--no-diff는 --sub와 함께 쓴다 (만들 것이 없다)')
        name = f'{datetime.date.today():%Y-%m-%d}_{a.topic}'
        diff_file = None if a.no_diff else f'review_tmp/{name}.diff'
        out = f'subagent_in/{name}'
        for p in (diff_file, out if subs else None):
            if p and os.path.exists(p):
                fail(f'이미 있다 (덮지 않음) — 지우거나 다른 주제 이름을 쓴다: {p}')
        repo = Repo(a.root, tmp)
        revs = [a.rng or a.base]
        check_paths(repo, '--path', a.path, revs)
        check_paths(repo, '--copy', a.copy, revs)
        lines = []
        if diff_file:
            body, notes = make_diff(repo, a.path, a.base, a.rng)
            os.makedirs('review_tmp', exist_ok=True)
            with open(diff_file, 'xb') as f:  # 위 검사 뒤에 다른 실행이 만들었으면 실패 (made에는 내가 만든 것만)
                made.append(diff_file)
                f.write(body)
            with open(diff_file, encoding='utf-8', errors='replace') as f:  # 서버(StreamReader.ReadLine)와 같은 줄 세기
                count = sum(1 for _ in f)
            item = json.dumps({'path': diff_file, 'startLine': 1, 'endLine': count}, ensure_ascii=False)
            lines += [f'diff: {diff_file} ({count:,}줄)', f'  context 첫 항목: {item}', *notes]
            if subs and count > SPLIT_LINES:
                lines.append(f'[주의] diff가 {SPLIT_LINES:,}줄을 넘는다 — /self-review sub면 --path로 범위를 나눠 따로 부른다.')
        if subs:
            os.makedirs(out)
            made.append(out)
            lines += [f'서브에이전트 입력: {out}/ ({" · ".join(subs)}, SHA-256 확인함)', *sub_input(repo, out, subs, a.copy + a.path if a.copy else [], a.mode, diff_file)]
        lines.append('끝나면 지울 것: ' + ' · '.join(os.path.abspath(p).replace('\\', '/') for p in made))
        print('\n'.join(lines))
    except BaseException as ex:
        for p in made:  # 반쪽 자료를 남기지 않는다 (이번에 만든 것만 — 이미 있던 이름은 위에서 거절한다)
            shutil.rmtree(p, ignore_errors=True) if os.path.isdir(p) else os.remove(p)
        if not isinstance(ex, (SystemExit, OSError, subprocess.CalledProcessError)):
            raise
        if isinstance(ex, subprocess.CalledProcessError):
            message = '[실패] git: ' + (ex.stderr or b'').decode('utf-8', 'replace').strip()
        else:
            message = str(ex.code) if isinstance(ex, SystemExit) else f'[실패] {type(ex).__name__}: {ex}'
        print(message, file=sys.stderr)
        sys.exit(1)
    finally:
        remove_tree(tmp)


if __name__ == '__main__':
    main()
