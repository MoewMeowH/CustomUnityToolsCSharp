"""usage: python -I runner.py <exp_dir> [q,q,...] [reps]"""
import json, os, subprocess, sys, time
from concurrent.futures import ThreadPoolExecutor
sys.stdout.reconfigure(encoding='utf-8')
E = sys.argv[1]
sys.path.insert(0, os.path.join(E, 'cfg'))
from questions import Q, SUF
qs = [int(x) for x in sys.argv[2].split(',')] if len(sys.argv) > 2 else sorted(Q)
reps = int(sys.argv[3]) if len(sys.argv) > 3 else 2
PM = os.path.join(E, 'pm')
RUNS = os.path.join(E, 'runs')
os.makedirs(RUNS, exist_ok=True)
CG_ENV = {'CODEGRAPH_TELEMETRY': '0', 'DO_NOT_TRACK': '1', 'CODEGRAPH_NO_DAEMON': '1', 'CODEGRAPH_NO_DOWNLOAD': '1'}
cg = {'type': 'stdio', 'command': 'node', 'args': [f'{E}/tool/node_modules/@colbymchenry/codegraph/npm-shim.js', 'serve', '--mcp'], 'env': CG_ENV}
un = {'type': 'stdio', 'command': sys.executable, 'args': ['-I', f'{E}/uidx/server.py', f'{E}/uidx/links.db']}
HINT = ('이 Unity 프로젝트에는 unity_links 도구가 있다. 씬 · 프리팹 · 애니메이션 · 테이블 CSV · 스트링 키 · define처럼 '
        '코드 밖 연결(어느 프리팹 · 씬에 붙었나, OnClick이 무엇을 부르나, 테이블 ID · 키가 어디서 쓰이나)을 찾을 때는 '
        'Grep으로 GUID · YAML을 뒤지기 전에 unity_links를 먼저 쓴다.')
ARMS = {
    'none': ({}, []),
    'cg': ({'codegraph': cg}, ['mcp__codegraph__codegraph_explore']),
    'cgu': ({'codegraph': cg, 'unity': un}, ['mcp__codegraph__codegraph_explore', 'mcp__unity__unity_links']),
    'cguh': ({'codegraph': cg, 'unity': un}, ['mcp__codegraph__codegraph_explore', 'mcp__unity__unity_links']),
    # A+B: docstrings injected into the CodeGraph DB + explore proxy appending asset links
    'cgab': ({'codegraph': {'type': 'stdio', 'command': sys.executable,
                            'args': ['-I', f'{E}/uidx/wrap.py', f'{E}/uidx/links.db', 'node', f'{E}/tool/node_modules/@colbymchenry/codegraph/npm-shim.js'],
                            'env': CG_ENV}}, ['mcp__codegraph__codegraph_explore']),
}
ARMS['cgabg'] = ARMS['cgab']  # same proxy; the DB additionally holds generic-argument edges
ONLY = os.environ.get('ARMS_ONLY')
if ONLY:
    ARMS = {k: v for k, v in ARMS.items() if k in ONLY.split(',')}
else:
    ARMS.pop('cguh')
    ARMS.pop('cgab')
    ARMS.pop('cgabg')
for a, (servers, _) in ARMS.items():
    with open(os.path.join(E, 'cfg', f'mcp-{a}.json'), 'w', encoding='utf-8') as fh:
        json.dump({'mcpServers': servers}, fh)


import threading
CG_LOCK = threading.Lock()  # two codegraph servers on one index at once: the second fails to start


def run(q, rep, arm):
    if arm == 'none':
        return run1(q, rep, arm)
    with CG_LOCK:
        return run1(q, rep, arm)


def run1(q, rep, arm):
    out = os.path.join(RUNS, f'q{q}_r{rep}_{arm}.jsonl')
    if os.path.exists(out) and os.path.getsize(out) > 0:
        return f'skip {out}'
    cmd = ['claude', '-p', Q[q] + SUF, '--model', 'sonnet', '--output-format', 'stream-json', '--verbose',
           '--strict-mcp-config', '--mcp-config', os.path.join(E, 'cfg', f'mcp-{arm}.json'),
           '--allowedTools', 'Read', 'Grep', 'Glob', *ARMS[arm][1],
           '--disallowedTools', 'Bash', 'Write', 'Edit', 'NotebookEdit', 'WebFetch', 'WebSearch', 'Agent', 'Task']
    if arm == 'cguh':
        cmd += ['--append-system-prompt', HINT]
    t = time.time()
    with open(out + '.tmp', 'w', encoding='utf-8') as fo, open(out + '.err', 'w', encoding='utf-8') as fe:
        r = subprocess.run(cmd, cwd=PM, stdout=fo, stderr=fe, stdin=subprocess.DEVNULL, timeout=900, shell=False)
    os.replace(out + '.tmp', out)
    failed = '"status":"failed"' in open(out, encoding='utf-8').read()
    return f'q{q} r{rep} {arm} exit={r.returncode} {time.time() - t:.0f}s' + (' MCP-FAILED' if failed else '')


with ThreadPoolExecutor(3) as ex:
    for rep in range(1, reps + 1):
        for q in qs:
            for res in ex.map(lambda a: run(q, rep, a), ARMS):
                print(res, flush=True)
