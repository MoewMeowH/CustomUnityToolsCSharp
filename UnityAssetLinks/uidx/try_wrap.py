import json, subprocess, sys
sys.stdout.reconfigure(encoding='utf-8')
E = sys.argv[1]
CODE = '--code' in sys.argv
qs = [a for a in sys.argv[2:] if a != '--code']
p = subprocess.Popen([sys.executable, '-I', f'{E}/uidx/wrap.py', f'{E}/uidx/links.db', sys.executable, f'{E}/uidx/fake_cg.py'] + (['--code'] if CODE else []),
                     stdin=subprocess.PIPE, stdout=subprocess.PIPE, encoding='utf-8')
msgs = [{'jsonrpc': '2.0', 'id': 0, 'method': 'tools/list'}]
msgs += [{'jsonrpc': '2.0', 'id': i + 1, 'method': 'tools/call', 'params': {'name': 'codegraph_explore', 'arguments': {'query': q}}} for i, q in enumerate(qs)]
for m in msgs:
    p.stdin.write(json.dumps(m) + '\n')
    p.stdin.flush()
    r = json.loads(p.stdout.readline())['result']
    if 'tools' in r:
        print('DESC:', r['tools'][0]['description'][:300])
    else:
        t = '\n'.join(c['text'] for c in r['content'])
        print(f'===== {m["params"]["arguments"]["query"]}  ({len(t)} chars)\n{t}\n')
p.stdin.close()
