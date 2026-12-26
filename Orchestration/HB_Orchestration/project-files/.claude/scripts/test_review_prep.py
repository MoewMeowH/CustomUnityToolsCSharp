"""review_prep.py 시험 — 임시 git 저장소에서 diff 만들기 · 인덱스 안 건드리기 · 빼기 · 서브에이전트 입력을 본다.
사용: python -I .claude/scripts/test_review_prep.py → 마지막 줄 'ALL True'면 통과 (exit 0)."""
import json
import os
import shutil
import subprocess
import sys
import tempfile

sys.stdout.reconfigure(encoding='utf-8')
sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from temp_tree import remove_tree  # noqa: E402

ok = True
tmp = tempfile.mkdtemp(prefix='hb-reviewprep-')
proj = os.path.join(tmp, 'proj')        # 명령을 돌리는 프로젝트 (review_tmp · subagent_in이 생기는 곳)
repo = os.path.join(tmp, 'repo')        # 대상 저장소
mistakes = os.path.join(tmp, 'mistakes')


def expect(name, cond, detail=''):
    global ok
    ok &= bool(cond)
    print('PASS' if cond else 'FAIL', name, '' if cond else detail.strip()[:900])


def git(*args, at=repo):
    base = ['git', '-c', 'commit.gpgsign=false', '-c', 'core.hooksPath=', '-c', 'core.autocrlf=false', '-c', 'core.quotePath=false',
            '-c', 'user.email=t@t', '-c', 'user.name=t', '-C', at]
    return subprocess.run(base + list(args), check=True, capture_output=True).stdout.decode('utf-8')


def write(root, rel, data):
    p = os.path.join(root, *rel.split('/'))
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, 'wb') as f:
        f.write(data if isinstance(data, bytes) else data.encode('utf-8'))


def run(*args, root=repo):
    r = subprocess.run([sys.executable, '-I', os.path.join(HERE, 'review_prep.py'), *args, *(['--root', root] if root else [])],
                       capture_output=True, cwd=proj, env=dict(os.environ, HB_SUBAGENT_MISTAKES_DIR=mistakes))
    return r.returncode, (r.stdout + r.stderr).decode('utf-8', 'replace')


def run_patched(patch, *args, root=repo):
    """review_prep을 불러 patch(파이썬 글, 모듈은 r)를 먼저 돌린 뒤 main을 부른다 — 겹친 실행 · 모르는 예외를 흉내 낸다."""
    body = f'import os, sys; sys.dont_write_bytecode = True; sys.path.insert(0, {HERE!r}); import review_prep as r\n{patch}\nsys.argv = ["review_prep.py", *sys.argv[1:]]; r.main()'
    p = subprocess.run([sys.executable, '-I', '-c', body, *args, '--root', root], capture_output=True, cwd=proj,
                       env=dict(os.environ, HB_SUBAGENT_MISTAKES_DIR=mistakes))
    return p.returncode, (p.stdout + p.stderr).decode('utf-8', 'replace')


def find(folder, topic):
    d = os.path.join(proj, folder)
    names = [n for n in os.listdir(d) if n.split('_', 1)[1] in (topic, topic + '.diff')] if os.path.isdir(d) else []
    return os.path.join(d, names[0]) if names else None


def read(path):
    with open(path, encoding='utf-8', newline='') as f:
        return f.read()


def has(base, rel):
    return os.path.isfile(os.path.join(base, *rel.split('/')))


try:
    os.makedirs(proj)
    os.makedirs(repo)
    write(proj, 'REVIEW_GUIDELINES.md', '# 프로젝트 지침\n')
    write(mistakes, 'self-reviewer.md', '# 실수\n\n- 하나 (시험)\n')
    write(mistakes, 'security-reviewer.md', '# 실수\n\n- 둘 (시험)\n')
    write(mistakes, 'perf-reviewer.md', '# 실수\n\n<!--\n- 주석\n-->\n')
    git('init', '-q', '-b', 'main')
    for rel, data in (('src/a.cs', 'a1\na2\n'), ('src/한글 이름.cs', 'h1\n'), ('other/b.cs', 'b1\n'), ('.claude/rules.md', 'r1\n'),
                      ('CLAUDE.md', 'c1\n'), ('docs/plans/p.md', 'p1\n'), ('.env', 'K=1\n'), ('.gitignore', 'ignored/\n')):
        write(repo, rel, data)
    git('add', '-A')
    git('commit', '-q', '-m', '1')
    code, out = run('none')
    expect('바뀐 것이 없으면 실패 · 아무것도 안 남김', code == 1 and '바뀐 것이 없다' in out and not find('review_tmp', 'none'), out)

    for rel, data in (('src/a.cs', 'a1\r\nA2\r\n'), ('src/한글 이름.cs', 'h2\n'), ('.claude/rules.md', 'r2\n'), ('CLAUDE.md', 'c2\n'),
                      ('docs/plans/p.md', '비밀 계획\n'), ('.env', 'K=2\n'),
                      ('src/new.cs', 'n1\n'), ('src/pic.bin', b'\0\1\2'), ('src/big.txt', b'x' * 2_000_001), ('src/key.pem', 'KEY\n'),
                      ('other/new.cs', 'on\n'), ('ignored/i.cs', 'i\n')):
        write(repo, rel, data)
    before, index = git('status', '--porcelain'), open(os.path.join(repo, '.git', 'index'), 'rb').read()
    objects = sorted(os.listdir(os.path.join(repo, '.git', 'objects')))

    code, out = run('all')
    diff = read(find('review_tmp', 'all'))
    expect('--path 없으면 추적 변경만', code == 0 and '+A2' in diff and '+h2' in diff and 'new.cs' not in diff, out)
    expect('빠진 새 파일을 이름으로 알림', '새 파일' in out and 'src/new.cs' in out and 'other/new.cs' in out and 'ignored/' not in out and 'key.pem' not in out, out)
    expect('비밀 · 계획서는 diff에서 빼고 알림', 'K=2' not in diff and '비밀 계획' not in diff and '.env (비밀' in out and 'docs/plans/p.md (계획서' in out, out)
    expect('지시 파일은 리뷰 대상일 수 있어 넣음', '+r2' in diff and '+c2' in diff)
    item = json.loads(out.split('context 첫 항목: ', 1)[1].splitlines()[0])
    with open(find('review_tmp', 'all'), encoding='utf-8') as f:
        lines = len(f.read().splitlines())
    expect('context 항목의 끝 줄이 실제 줄 수', item['path'].startswith('review_tmp/') and item['endLine'] == lines, str(item))
    expect('--sub가 없으면 subagent_in을 안 만듦', not os.path.exists(os.path.join(proj, 'subagent_in')))

    code, out = run('scope', '--path', 'src')
    diff = read(find('review_tmp', 'scope'))
    expect('--path 안의 새 파일은 넣음', code == 0 and '+n1' in diff and '+A2' in diff and 'other/' not in diff and '.claude' not in diff, out)
    expect('이진 · 큰 새 파일은 빼고 알림', 'pic.bin (새 파일, 이진)' in out and 'big.txt (새 파일, 2MB 넘음)' in out and 'KEY' not in diff, out)
    expect('진짜 인덱스는 그대로', git('status', '--porcelain') == before and open(os.path.join(repo, '.git', 'index'), 'rb').read() == index)
    expect('객체 폴더에도 쓰지 않음 (.git이 읽기 전용인 샌드박스)', sorted(os.listdir(os.path.join(repo, '.git', 'objects'))) == objects)
    expect('이미 있으면 덮지 않음', run('scope', '--path', 'src')[0] == 1 and read(find('review_tmp', 'scope')) == diff)

    code, out = run('sub', '--path', 'src', '--path', '.claude', '--path', 'CLAUDE.md', '--sub', 'self-reviewer+security-reviewer', '--mode', 'text')
    box = find('subagent_in', 'sub') or tmp
    expect('서브에이전트 입력 한 벌', code == 0 and has(box, os.path.basename(find('review_tmp', 'sub') or 'x')) and has(box, 'repo/src/a.cs')
           and has(box, 'repo/src/new.cs') and read(os.path.join(box, 'REVIEW_GUIDELINES.md')) == '# 프로젝트 지침\n', out)
    expect('사본에서 빠진 지시 파일은 target/에 이름 바꿔', has(box, 'target/.claude-files/rules.md') and has(box, 'target/CLAUDE.md.txt')
           and 'target/.claude-files/rules.md ← .claude/rules.md' in out and not has(box, 'repo/CLAUDE.md'), out)
    expect('지시 폴더의 바뀌지 않은 이웃 파일이 빠진 것을 알림', '바뀌지 않은 파일' in out and '/repo/.claude\n' in out.replace('\r', '') and 'subagent_copy.py --out subagent_in/' in out, out)
    text = read(os.path.join(box, '_SUBAGENT_MISTAKES.md'))
    expect('실수 목록 둘은 제목으로 이어 붙임', '## self-reviewer' in text and '- 하나' in text and '## security-reviewer' in text and '- 둘' in text, text)
    expect('사본은 --path로 좁히지 않음 (호출부를 찾게)', has(box, 'repo/other/b.cs'))
    code, out = run('copy', '--path', 'src/a.cs', '--copy', 'other', '--sub', 'self-reviewer')
    box = find('subagent_in', 'copy') or tmp
    expect('--copy면 그 폴더와 --path만', code == 0 and has(box, 'repo/other/b.cs') and has(box, 'repo/src/a.cs') and not has(box, 'repo/src/한글 이름.cs'), out)

    write(repo, 'REVIEW_GUIDELINES.md', '# 대상 저장소 지침\n')
    code, out = run('perf', '--sub', 'perf-reviewer')
    box = find('subagent_in', 'perf') or tmp
    expect('대상 저장소 지침이 먼저 · 항목 없는 실수 목록은 안 넣음', code == 0 and '대상 저장소' in read(os.path.join(box, 'REVIEW_GUIDELINES.md'))
           and not has(box, '_SUBAGENT_MISTAKES.md'), out)
    code, out = run('trace', '--sub', 'evidence-collector')
    expect('evidence-collector만이면 지침을 안 넣음', code == 0 and not has(find('subagent_in', 'trace') or tmp, 'REVIEW_GUIDELINES.md'), out)
    code, out = run('nodiff', '--no-diff', '--sub', 'self-reviewer', '--path', 'src')
    expect('--no-diff면 사본만', code == 0 and not find('review_tmp', 'nodiff') and has(find('subagent_in', 'nodiff') or tmp, 'repo/src/a.cs'), out)

    git('add', 'src/a.cs')
    git('commit', '-q', '-m', '2')
    code, out = run('range', '--range', 'HEAD~1..HEAD')
    diff = read(find('review_tmp', 'range'))
    expect('--range는 두 커밋의 차이만', code == 0 and '+A2' in diff and '+h2' not in diff and '작업 트리가' not in out, out)
    write(repo, 'src/a.cs', 'a1\nA3\n')
    code, out = run('range2', '--range', 'HEAD~1..HEAD', '--sub', 'self-reviewer')
    expect('작업 트리가 다르면 주의', code == 0 and '작업 트리가 HEAD와 다른 파일 1개' in out, out)
    code, out = run('base', '--base', 'HEAD~1', '--path', 'src/a.cs')
    expect('--base와 작업 트리의 차이', code == 0 and '+A3' in read(find('review_tmp', 'base')), out)
    code, out = run('이름_ok', '--path', 'src/a.cs', root=os.path.join(repo, 'src'))
    expect('--path는 --root 기준', code == 1, out)
    code, out = run('한글', '--path', 'a.cs', root=os.path.join(repo, 'src'))
    expect('--root가 하위 폴더여도 됨 · 한글 주제', code == 0 and '+++ b/src/a.cs' in read(find('review_tmp', '한글')), out)

    # 이름이 바뀐 파일: 옛 이름 · 새 이름 어느 쪽이 빼는 이름이어도 그쪽 내용이 나가지 않는다
    moved = os.path.join(tmp, 'moved')
    os.makedirs(moved)
    git('init', '-q', '-b', 'main', at=moved)
    keep = ''.join(f'LINE{i}=v{i}\n' for i in range(12))
    for rel, data in (('.env', keep + 'KEY=old-secret\n'), ('conf.txt', keep + 'NOTE=1\n'), ('docs/plans/a.md', keep + '옛 결론\n'), ('x.cs', 'x1\n')):
        write(moved, rel, data)
    git('add', '-A', at=moved)
    git('commit', '-q', '-m', '1', at=moved)
    git('mv', '.env', 'dev.txt', at=moved)
    git('mv', 'conf.txt', '.env.local', at=moved)
    git('mv', 'docs/plans/a.md', 'a.md', at=moved)
    for rel, data in (('dev.txt', keep + 'KEY=none\n'), ('.env.local', keep + 'KEY=new-secret\n'), ('a.md', keep + '새 글\n'), ('x.cs', 'x2\n')):
        write(moved, rel, data)
    code, out = run('moved', root=moved)
    diff = read(find('review_tmp', 'moved') or os.devnull)
    expect('이름 바꾼 파일의 옛 비밀 · 새 비밀 · 옛 계획서 내용이 diff에 없음', code == 0 and '+x2' in diff and '+KEY=none' in diff and '+새 글' in diff
           and not any(s in diff for s in ('old-secret', 'new-secret', '옛 결론')), out + diff)
    expect('이름 바꾼 파일도 뺀 것으로 알림', all(f'{p} (' in out for p in ('.env', '.env.local', 'docs/plans/a.md')), out)

    # 같은 시각 · 같은 크기로 고친 파일 (git은 인덱스 파일의 시각으로 다시 본다 — 인덱스 사본도 그 시각이어야 한다)
    racy = os.path.join(tmp, 'racy')
    os.makedirs(racy)
    git('init', '-q', '-b', 'main', at=racy)
    write(racy, 'x.txt', 'aaa\n')
    write(racy, 'y.txt', 'y1\n')
    stamp = os.stat(os.path.join(racy, 'x.txt')).st_mtime_ns - 10_000_000_000  # 사본이 같은 초에 만들어지면 결함이 가려진다
    os.utime(os.path.join(racy, 'x.txt'), ns=(stamp, stamp))
    git('add', '-A', at=racy)
    git('commit', '-q', '-m', '1', at=racy)
    write(racy, 'x.txt', 'bbb\n')
    write(racy, 'y.txt', 'y22\n')
    os.utime(os.path.join(racy, 'x.txt'), ns=(stamp, stamp))
    os.utime(os.path.join(racy, '.git', 'index'), ns=(stamp, stamp))
    code, out = run('racy', root=racy)
    expect('인덱스와 같은 시각에 같은 크기로 고친 파일도 넣음', code == 0 and '+bbb' in read(find('review_tmp', 'racy') or os.devnull), out)

    # 중첩 저장소 · 없는 경로
    inner = os.path.join(racy, 'inner')
    os.makedirs(inner)
    git('init', '-q', '-b', 'main', at=inner)
    write(inner, 'i.txt', 'i\n')
    git('add', '-A', at=inner)
    git('commit', '-q', '-m', '1', at=inner)
    write(racy, 'fresh.txt', 'f1\n')
    code, out = run('inner', '--path', '.', root=racy)
    expect('중첩 저장소는 빼고 알림', code == 0 and 'inner/ (새 파일, 중첩 저장소)' in out and '+f1' in read(find('review_tmp', 'inner') or os.devnull), out)
    os.remove(os.path.join(racy, 'y.txt'))
    code, out = run('gone', '--path', 'y.txt', root=racy)
    expect('지운 파일도 --path로 됨', code == 0 and '-y1' in read(find('review_tmp', 'gone') or os.devnull), out)
    for label, args in (('오타', ['--path', 'x.txt', '--path', 'fresk.txt']), ('대소문자', ['--path', 'x.txt', '--path', 'Fresh.txt']),
                        ('--copy 오타', ['--path', 'x.txt', '--copy', 'innr', '--sub', 'self-reviewer'])):
        code, out = run('typo', *args, root=racy)
        expect(f'없는 경로는 실패: {label}', code == 1 and args[args.index('--copy') + 1 if '--copy' in args else 3] in out and not find('review_tmp', 'typo'), out)
        for d in ('review_tmp', 'subagent_in'):
            if p := find(d, 'typo'):
                shutil.rmtree(p) if os.path.isdir(p) else os.remove(p)

    # git lfs: 고친 LFS 파일을 비교해도 저장소의 .git/lfs에 객체를 쓰지 않는다
    if subprocess.run(['git', 'lfs', 'version'], capture_output=True).returncode == 0:
        lfs = os.path.join(tmp, 'lfs')
        os.makedirs(lfs)
        git('init', '-q', '-b', 'main', at=lfs)
        git('lfs', 'install', '--local', at=lfs)
        write(lfs, '.gitattributes', '*.dat filter=lfs diff=lfs merge=lfs -text\n')
        write(lfs, 'a.dat', 'one\n')
        git('add', '-A', at=lfs)
        git('commit', '-q', '-m', '1', at=lfs)
        stored = lambda: sorted(n for _, _, names in os.walk(os.path.join(lfs, '.git', 'lfs')) for n in names)  # noqa: E731
        old = stored()
        write(lfs, 'a.dat', 'two!\n')
        code, out = run('lfs', root=lfs)
        expect('LFS 객체도 저장소에 쓰지 않음', code == 0 and '+oid sha256' in read(find('review_tmp', 'lfs') or os.devnull) and stored() == old, out + str(stored()))
    else:
        print('SKIP git lfs 없음')

    # 겹친 실행: '이미 있다' 검사 뒤에 다른 실행이 같은 이름을 만들었어도 남의 것을 지우지 않는다
    seen = "real = os.path.exists\nos.path.exists = lambda p: False if 'race' in str(p) else real(p)"
    code, out = run('race', '--path', 'src/a.cs')
    mine = find('review_tmp', 'race')
    before = read(mine)
    code, out = run_patched(seen, 'race', '--path', 'src/a.cs')
    expect('먼저 만든 diff를 덮거나 지우지 않음', code == 1 and os.path.isfile(mine) and read(mine) == before, out)
    os.remove(mine)
    other = os.path.join(proj, 'subagent_in', os.path.basename(mine)[:-len('.diff')])
    write(other, 'keep.txt', 'k')
    code, out = run_patched(seen, 'race', '--path', 'src/a.cs', '--sub', 'self-reviewer')
    expect('먼저 만든 입력 폴더를 지우지 않음 · 내 diff는 지움', code == 1 and has(other, 'keep.txt') and not find('review_tmp', 'race'), out)
    code, out = run_patched('def boom(*a, **k): raise KeyError("모르는 예외")\nr.sub_input = boom', 'boom', '--path', 'src/a.cs', '--sub', 'self-reviewer')
    expect('모르는 예외여도 만든 것을 지우고 그대로 알림', code == 1 and 'KeyError' in out and not find('review_tmp', 'boom') and not find('subagent_in', 'boom'), out)

    for name, args in (('direction-reviewer', ['x1', '--sub', 'direction-reviewer']), ('이상한 주제', ['../x']), ('범위 꼴', ['x2', '--range', 'HEAD']),
                       ('옵션처럼 보이는 커밋', ['x3', '--base=--output=x']), ('만들 것이 없음', ['x4', '--no-diff']), ('없는 커밋', ['x5', '--base', 'nope'])):
        code, out = run(*args)
        expect(f'거절: {name}', code == 1 and '[실패]' in out and not os.path.exists(os.path.join(repo, 'x')), out)
    code, out = run('x6', root=proj)
    expect('git 저장소가 아니면 실패', code == 1 and '[실패] git' in out, out)
    expect('실패는 아무것도 안 남김', not any(find(d, f'x{i}') for d in ('review_tmp', 'subagent_in') for i in range(1, 7)))
finally:
    remove_tree(tmp)

print('ALL', ok)
sys.exit(0 if ok else 1)
