"""대상 프로젝트의 .claude/settings.json을 원본 견본(project-files/.claude/settings.example.json)의 훅 등록 · 허용 줄에 맞춘다.

사용: python -I tools/add_hooks.py [--check] [--example <견본>] <프로젝트 폴더>...
      python -I tools/add_hooks.py [--check] -All   (옆의 sync-targets.local.txt 대상 모두 — 상대 경로는 그 파일의 폴더 기준)

- Sync-ProjectFiles.ps1은 settings.json을 덮지 않으므로, 훅 등록이 바뀌면 대상마다 이것으로 맞춘다. Sync는 --check로 다른 것의 이름을 보인다.
- 순서: Sync로 스크립트를 먼저 맞춘 뒤 돌린다. 견본에 등록된 스크립트가 대상 .claude/scripts/에 아직 없으면 그 대상은 건너뛴다
  (막는 훅은 '|| exit 2'라 스크립트가 없으면 모든 도구 호출이 막힌다).
- 더함: 견본에 있는데 대상에 없는 훅 등록(사건 · matcher · 내용이 같아야 있는 것) · 허용 줄.
- 뺌: 대상에 있는데 견본에 없는 훅 등록 중 원본의 스크립트를 부르는 것만 (원본에서 지운 스크립트는 git 이력에서 찾는다).
  대상에만 있는 훅 · 허용 줄은 건드리지 않는다.
- 바꾸기 전 settings.json을 settings.json.bak-<시각>으로 남긴다. settings.json이 없으면 건너뛴다.
- 한 대상을 읽거나 쓰지 못하면 '[오류] …'를 내고 다음 대상으로 간다 (종료 코드 1).
- --check는 아무것도 바꾸지 않고 다른 것을 한 줄에 하나씩 '<부호>|<이름>'으로 낸다: missing-hook · stale-hook · changed-hook · missing-allow.
"""
import datetime
import json
import os
import re
import shutil
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
EXAMPLE = os.path.join(HERE, '..', 'project-files', '.claude', 'settings.example.json')
TARGETS = os.path.join(HERE, 'sync-targets.local.txt')
SCRIPT = re.compile(r'\.claude/scripts/([A-Za-z0-9_]+\.py)')


def registrations(hooks: dict) -> list[tuple[str, str, str, dict]]:
    """(사건, matcher, 스크립트 이름, 훅) — .claude/scripts의 스크립트를 부르는 등록만."""
    return [(event, e.get('matcher') or '*', m[1], h) for event, entries in hooks.items() for e in entries
            for h in e.get('hooks') or [] if (m := SCRIPT.search(h.get('command') or ''))]


def source_scripts(example_path: str) -> set[str]:
    """원본의 스크립트 이름 — 지금 있는 것과 git 이력에서 지운 것."""
    folder = os.path.join(os.path.dirname(os.path.abspath(example_path)), 'scripts')
    names = set(os.listdir(folder))
    r = subprocess.run(['git', '-C', folder, 'log', '--format=', '--name-only', '--diff-filter=D', '--no-renames', '--relative', '--', '.'],
                       capture_output=True)
    return names | set(r.stdout.decode('utf-8', 'replace').split())


def compare(data: dict, example: dict, ours: set[str]) -> tuple[list, list, list[str]]:
    """(빠진 훅, 남은 훅, 빠진 허용 줄)."""
    want, have = registrations(example['hooks']), registrations(data.get('hooks') or {})
    allow = (data.get('permissions') or {}).get('allow') or []
    return ([r for r in want if r not in have], [r for r in have if r[2] in ours and r not in want],
            [a for a in example['permissions']['allow'] if a not in allow])


def label(r: tuple[str, str, str, dict]) -> str:
    return f'{r[0]} {r[2]} ({r[1]})'


def check(project: str, example: dict, ours: set[str]) -> list[str]:
    with open(os.path.join(project, '.claude', 'settings.json'), encoding='utf-8-sig') as f:
        missing, stale, allow = compare(json.load(f), example, ours)
    new, old = [label(r) for r in missing], [label(r) for r in stale]
    return ([f'changed-hook|{n}' for n in new if n in old] + [f'missing-hook|{n}' for n in new if n not in old]
            + [f'stale-hook|{n}' for n in old if n not in new] + [f'missing-allow|{a}' for a in allow])


def merge(project: str, example: dict, ours: set[str], stamp: str) -> str:
    path = os.path.join(project, '.claude', 'settings.json')
    if not os.path.isfile(path):
        return f'[건너뜀] {project}: settings.json 없음'
    absent = sorted({r[2] for r in registrations(example['hooks'])
                     if not os.path.isfile(os.path.join(project, '.claude', 'scripts', r[2]))})
    if absent:
        return f'[건너뜀] {project}: 스크립트가 아직 없음 ({", ".join(absent)}) — Sync로 먼저 맞춘다'
    with open(path, encoding='utf-8-sig') as f:
        data = json.load(f)
    missing, stale, allow = compare(data, example, ours)
    if not (missing or stale or allow):
        return f'[같음] {project}'
    hooks = data.setdefault('hooks', {})
    for event, matcher, _, hook in stale:
        for e in hooks[event]:
            if (e.get('matcher') or '*') == matcher:
                e['hooks'] = [h for h in e.get('hooks') or [] if h != hook]
    for event in {r[0] for r in stale}:
        hooks[event] = [e for e in hooks[event] if e.get('hooks')]
        if not hooks[event]:
            del hooks[event]
    for event, matcher, _, hook in missing:
        entries = hooks.setdefault(event, [])
        same = next((e for e in entries if (e.get('matcher') or '*') == matcher), None)
        if same is None:
            same = {'hooks': []} if matcher == '*' else {'matcher': matcher, 'hooks': []}
            entries.append(same)
        same.setdefault('hooks', []).append(hook)
    if allow:
        permissions = data.setdefault('permissions', {})
        permissions['allow'] = (permissions.get('allow') or []) + allow
    shutil.copyfile(path, f'{path}.bak-{stamp}')
    with open(f'{path}.tmp', 'w', encoding='utf-8', newline='\n') as f:  # 쓰다가 끊겨도 있던 설정은 온전하게
        json.dump(data, f, ensure_ascii=False, indent=2)
        f.write('\n')
    os.replace(f'{path}.tmp', path)
    parts = [('더한 훅', [label(r) for r in missing]), ('뺀 훅', [label(r) for r in stale]), ('더한 허용', allow)]
    return f'[맞춤] {project}: ' + ' / '.join(f'{k} {", ".join(v)}' for k, v in parts if v) + f' (백업 settings.json.bak-{stamp})'


def main() -> int:
    sys.stdout.reconfigure(encoding='utf-8')
    args = sys.argv[1:]
    only_check = '--check' in args
    args = [a for a in args if a != '--check']
    example_path = EXAMPLE
    if '--example' in args[:-1]:
        i = args.index('--example')
        example_path = args[i + 1]
        del args[i:i + 2]
    if not args:
        print(__doc__)
        return 2
    if args == ['-All']:
        with open(TARGETS, encoding='utf-8-sig') as f:
            args = [os.path.normpath(os.path.join(HERE, l.strip())) for l in f if l.strip() and not l.lstrip().startswith('#')]
    with open(example_path, encoding='utf-8') as f:
        example = json.load(f)
    ours = source_scripts(example_path)
    stamp = datetime.datetime.now().strftime('%Y%m%d-%H%M%S')
    failed = False
    for project in args:
        try:
            print('\n'.join(check(project, example, ours)) if only_check else merge(project, example, ours, stamp))
        except Exception as ex:  # 한 대상의 settings.json이 깨졌거나 못 쓰게 돼 있어도 나머지는 맞춘다
            failed = True
            print(f'[오류] {project}: {type(ex).__name__}: {ex}')
    return 1 if failed else 0


if __name__ == '__main__':
    sys.exit(main())
