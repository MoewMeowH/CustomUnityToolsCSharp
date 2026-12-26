"""add_hooks.py 시험 (임시 폴더만 씀). 사용: python -I tools/test_add_hooks.py → 마지막 줄 'ALL True'면 통과."""
import json
import os
import shutil
import subprocess
import sys
import tempfile

sys.stdout.reconfigure(encoding='utf-8')
HERE = os.path.dirname(os.path.abspath(__file__))
ORIGINAL = os.path.join(HERE, '..', 'project-files', '.claude')
sys.path.insert(0, os.path.join(ORIGINAL, 'scripts'))
sys.dont_write_bytecode = True
from temp_tree import remove_tree  # noqa: E402

ok = True


def expect(name: str, cond: bool, detail: str = '') -> None:
    global ok
    ok &= cond
    print(('PASS' if cond else 'FAIL'), name, detail.strip()[:200])


def git(*args: str) -> None:
    subprocess.run(['git', '-C', source, '-c', 'user.email=t@example.com', '-c', 'user.name=t', '-c', 'core.autocrlf=false', *args],
                   check=True, capture_output=True)


def run_code(*args: str, tool: str = os.path.join(HERE, 'add_hooks.py')) -> tuple[int, str]:
    r = subprocess.run([sys.executable, '-I', tool, '--example', os.path.join(source, 'settings.example.json'), *args], capture_output=True)
    return r.returncode, (r.stdout + r.stderr).decode('utf-8', 'replace')


def run(*args: str) -> str:
    return run_code(*args)[1]


def project(name: str, settings: dict | None, with_scripts: bool = True) -> str:
    p = os.path.join(tmp, name)
    os.makedirs(os.path.join(p, '.claude', 'scripts'))
    if settings is not None:
        with open(os.path.join(p, '.claude', 'settings.json'), 'w', encoding='utf-8') as f:
            json.dump(settings, f)
    if with_scripts:
        for n in os.listdir(os.path.join(source, 'scripts')):
            shutil.copyfile(os.path.join(source, 'scripts', n), os.path.join(p, '.claude', 'scripts', n))
    return p


def settings_of(p: str) -> dict:
    with open(os.path.join(p, '.claude', 'settings.json'), encoding='utf-8') as f:
        return json.load(f)


def backups(p: str) -> list[str]:
    return [n for n in os.listdir(os.path.join(p, '.claude')) if n.startswith('settings.json.bak-')]


def hook(name: str, **more) -> dict:
    return {'type': 'command', 'command': f'python -I "$CLAUDE_PROJECT_DIR/.claude/scripts/{name}"', **more}


tmp = tempfile.mkdtemp(prefix='hb-addhooks-')
source = os.path.join(tmp, 'source')
try:
    # 원본: 지금 견본 + 이력에서 지운 스크립트 하나 (gone_guard.py)
    os.makedirs(os.path.join(source, 'scripts'))
    shutil.copyfile(os.path.join(ORIGINAL, 'settings.example.json'), os.path.join(source, 'settings.example.json'))
    for n in os.listdir(os.path.join(ORIGINAL, 'scripts')):
        if n.endswith('.py'):
            shutil.copyfile(os.path.join(ORIGINAL, 'scripts', n), os.path.join(source, 'scripts', n))
    with open(os.path.join(source, 'scripts', 'gone_guard.py'), 'w', encoding='utf-8') as f:
        f.write('pass\n')
    git('init', '-q')
    git('add', '.')
    git('commit', '-q', '-m', 'v1')
    git('rm', '-q', 'scripts/gone_guard.py')
    git('commit', '-q', '-m', 'v2')
    with open(os.path.join(source, 'settings.example.json'), encoding='utf-8') as f:
        example = json.load(f)

    # 옛 등록: 견본 훅 하나(내용이 조금 다름) · 원본에서 지운 훅 · 견본에 없는 사건에 걸린 원본 훅 · 대상에만 있는 훅
    first = example['hooks']['PreToolUse'][0]['hooks'][0]
    old = {'permissions': {'allow': ['Bash(x)', example['permissions']['allow'][0]]},
           'hooks': {'PreToolUse': [{'matcher': 'Bash|PowerShell', 'hooks': [dict(first, timeout=7), hook('gone_guard.py'), hook('my_own.py')]}],
                     'Notification': [{'hooks': [hook('stop_check.py')]}]}}
    a = project('a', old)
    out = run('--check', a)
    name = first['command'].split('scripts/')[1].split('"')[0]
    expect('확인: 내용이 바뀐 훅', f'changed-hook|PreToolUse {name} (Bash|PowerShell)' in out, out)
    expect('확인: 빠진 훅', 'missing-hook|Stop stop_check.py (*)' in out, out)
    expect('확인: 지운 스크립트의 훅 · 자리가 바뀐 훅', 'stale-hook|PreToolUse gone_guard.py (Bash|PowerShell)' in out and 'stale-hook|Notification stop_check.py (*)' in out, out)
    expect('확인: 대상에만 있는 훅은 말하지 않음', 'my_own.py' not in out, out)
    expect('확인: 빠진 허용 줄', f"missing-allow|{example['permissions']['allow'][1]}" in out and f"missing-allow|{example['permissions']['allow'][0]}\n" not in out, out)
    expect('확인은 아무것도 바꾸지 않음', settings_of(a) == old and not backups(a))

    out = run(a)
    expect('맞춤', '[맞춤]' in out and '더한 훅' in out and 'text_guard.py' in out and '뺀 훅' in out and 'gone_guard.py' in out and '더한 허용' in out, out)
    data = settings_of(a)
    expect('있던 허용 줄은 남고 견본 줄이 더해짐', data['permissions']['allow'][:2] == old['permissions']['allow'] and set(example['permissions']['allow']) <= set(data['permissions']['allow']))
    bash = next(e for e in data['hooks']['PreToolUse'] if e['matcher'] == 'Bash|PowerShell')
    expect('대상에만 있던 훅은 남음', hook('my_own.py') in bash['hooks'])
    expect('지운 스크립트의 훅은 빠짐', hook('gone_guard.py') not in bash['hooks'])
    expect('내용이 바뀐 훅은 견본대로 하나만', [h for h in bash['hooks'] if name in h['command']] == [first])
    expect('빈 사건은 지움 · 견본의 모든 사건이 생김', 'Notification' not in data['hooks'] and set(example['hooks']) <= set(data['hooks']), str(sorted(data['hooks'])))
    expect('백업을 남김', len(backups(a)) == 1)
    expect('두 번째는 같음', '[같음]' in run(a) and run('--check', a).strip() == '' and len(backups(a)) == 1)

    b = project('b', old, with_scripts=False)
    out = run(b)
    expect('스크립트가 없으면 건너뜀', '[건너뜀]' in out and '스크립트가 아직 없음' in out, out)
    expect('건너뛴 대상은 그대로', settings_of(b) == old)

    expect('settings.json이 없으면 건너뜀', '[건너뜀]' in run(project('c', None)))
    d = project('d', json.loads(json.dumps(example)))
    expect('이미 같으면 같음 · 백업 없음', '[같음]' in run(d) and not backups(d))

    # 같은 등록이 두 번 들어 있어도 모두 뺀다
    e = project('e', {'permissions': example['permissions'], 'hooks': dict(example['hooks'], Notification=[{'hooks': [hook('gone_guard.py')]}, {'hooks': [hook('gone_guard.py')]}])})
    code, out = run_code(e)
    expect('같은 남은 훅 둘', code == 0 and '[맞춤]' in out and settings_of(e)['hooks'] == example['hooks'], out)

    # 한 대상을 읽지 못해도 나머지는 맞추고, 끝난 값은 오류다. -All은 대상 줄의 상대 경로를 목록 파일 폴더 기준으로 푼다
    f_bad, g = project('f', None), project('g', old)
    with open(os.path.join(f_bad, '.claude', 'settings.json'), 'w', encoding='utf-8') as f:
        f.write('{ 깨짐')
    copy = os.path.join(tmp, 'tools')
    os.makedirs(copy)
    shutil.copyfile(os.path.join(HERE, 'add_hooks.py'), os.path.join(copy, 'add_hooks.py'))
    with open(os.path.join(copy, 'sync-targets.local.txt'), 'w', encoding='utf-8') as f:
        f.write('# 대상\n../f\n../g/\n')
    code, out = run_code('-All', tool=os.path.join(copy, 'add_hooks.py'))
    expect('-All: 깨진 대상은 오류로 알리고 다음 대상을 맞춤', code == 1 and f'[오류] {f_bad}: ' in out and f'[맞춤] {g}: ' in out, out)
    expect('깨진 대상은 그대로 · 백업 없음', not backups(f_bad))
    code, out = run_code('--check', f_bad)
    expect('확인도 읽지 못하면 오류', code == 1, out)

    # 쓰다가 실패해도 settings.json은 온전하다
    sys.path.insert(0, HERE)
    import add_hooks
    h = project('h', old)

    def broken(data, f, **kw):
        f.write('{ ')
        raise OSError('디스크 참')
    add_hooks.json.dump, real = broken, add_hooks.json.dump
    try:
        add_hooks.merge(h, example, {'gone_guard.py'}, 'x')
        failed = False
    except OSError:
        failed = True
    finally:
        add_hooks.json.dump = real
    expect('쓰기 실패는 settings.json을 망가뜨리지 않음', failed and settings_of(h) == old)
finally:
    remove_tree(tmp)

print('ALL', ok)
sys.exit(0 if ok else 1)
