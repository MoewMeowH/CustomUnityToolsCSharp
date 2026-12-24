"""build_rules.py 시험 — 표시대로 나누기 · 틀린 표시 · 어긋남 알리기, 그리고 지금 CLAUDE.md · AGENTS.md가 원본과 같은지."""
import contextlib
import io
import os
import sys
import tempfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.dont_write_bytecode = True  # tools/에 __pycache__를 남기지 않는다
import build_rules  # noqa: E402

sys.stdout.reconfigure(encoding='utf-8')
results = []


def expect(name: str, ok: bool, detail: object = '') -> None:
    results.append(ok)
    print('PASS' if ok else 'FAIL', name, '' if ok else detail)


def run(*argv: str, folder: str = build_rules.FOLDER) -> tuple[int, str]:
    out = io.StringIO()
    with contextlib.redirect_stdout(out):
        code = build_rules.main(list(argv), folder)
    return code, out.getvalue()


def error(text: str) -> str:
    try:
        build_rules.build(text)
        return ''
    except ValueError as e:
        return str(e)


built = build_rules.build('<!-- claude -->\n# A\n<!-- /claude -->\n<!-- codex -->\n# B\n<!-- /codex -->\n\n공통\n\n<!-- codex -->\n코덱스\n<!-- /codex -->\n\n끝\n')
expect('Claude 파일', built['claude'] == build_rules.NOTICE + '# A\n\n공통\n\n끝\n', built['claude'])
expect('Codex 파일', built['codex'] == build_rules.NOTICE + '# B\n\n공통\n\n코덱스\n\n끝\n', built['codex'])
expect('안 닫은 표시', '닫지 않았다' in error('<!-- claude -->\na\n'))
expect('겹친 표시', '닫지 않고' in error('<!-- claude -->\n<!-- codex -->\n'))
expect('열지 않은 표시', '열지 않은' in error('<!-- /codex -->\n'))
expect('오타 난 표시', '모르는 표시' in error('<!-- cluade -->\n') and '모르는 표시' in error(' <!-- claude -->\n'))

with tempfile.TemporaryDirectory() as tmp:
    with open(os.path.join(tmp, build_rules.SOURCE), 'w', encoding='utf-8') as f:
        f.write('공통\n')
    code, out = run(folder=tmp)
    expect('두 파일을 만듦', code == 0 and run('--check', folder=tmp)[0] == 0, out)
    with open(os.path.join(tmp, 'AGENTS.md'), 'a', encoding='utf-8') as f:
        f.write('손으로 고침\n')
    code, out = run('--check', folder=tmp)
    expect('손으로 고치면 그 파일 이름을 알림', code == 1 and 'AGENTS.md' in out and 'CLAUDE.md' not in out, out)

code, out = run('--check')
expect('지금 CLAUDE.md · AGENTS.md가 원본과 같음', code == 0, out)

print('ALL', all(results))
sys.exit(0 if all(results) else 1)
