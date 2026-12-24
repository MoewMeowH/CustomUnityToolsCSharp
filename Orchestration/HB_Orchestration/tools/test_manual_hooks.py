"""manual/project-setup.md의 훅 표가 settings.example.json의 훅 등록과 같은지 본다 (때 · 도구 · 스크립트 · 막는지)."""
import json
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SETTINGS = os.path.join(ROOT, 'project-files', '.claude', 'settings.example.json')
MANUAL = os.path.join(ROOT, 'manual', 'project-setup.md')

sys.stdout.reconfigure(encoding='utf-8')


def registered(settings: dict) -> set[tuple[str, str, str, bool]]:
    return {(event, ' '.join(sorted(filter(None, group.get('matcher', '').split('|')))),
             re.search(r'scripts/(\w+\.py)', hook['command']).group(1), hook.get('onFailure') == 'block')
            for event, groups in settings['hooks'].items() for group in groups for hook in group['hooks']}


def written(manual: str) -> set[tuple[str, str, str, bool]]:
    rows = set()
    for line in manual.splitlines():
        cells = [c.strip() for c in line.strip().strip('|').split('|')]
        names = [re.findall(r'`([^`]+)`', c) for c in cells]
        if len(cells) == 5 and names[0] and names[2] and names[2][0].endswith('.py'):
            rows |= {(event, ' '.join(sorted(names[1])), names[2][0], cells[4] == '막음') for event in names[0]}
    return rows


with open(SETTINGS, encoding='utf-8') as f:
    want = registered(json.load(f))
with open(MANUAL, encoding='utf-8') as f:
    have = written(f.read())

for row in sorted(want - have):
    print('FAIL 표에 없음', row)
for row in sorted(have - want):
    print('FAIL 등록에 없음', row)
print('ALL', want == have)
sys.exit(0 if want == have else 1)
