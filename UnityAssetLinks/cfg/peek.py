import glob, json, os, re, sys
sys.stdout.reconfigure(encoding='utf-8')
E = sys.argv[1]
pat = sys.argv[2]
full = len(sys.argv) > 3
for p in sorted(glob.glob(os.path.join(E, 'runs', pat))):
    st, steps, ans = None, [], ''
    for ln in open(p, encoding='utf-8'):
        try:
            o = json.loads(ln)
        except Exception:
            continue
        if o.get('type') == 'system' and o.get('subtype') == 'init':
            st = [(s['name'], s['status']) for s in o.get('mcp_servers', [])]
        if o.get('type') == 'assistant':
            for c in o['message'].get('content', []):
                if c.get('type') == 'tool_use':
                    steps.append(c['name'].replace('mcp__', '') + ' ' + json.dumps(c['input'], ensure_ascii=False)[:110])
        if o.get('type') == 'result':
            ans = o.get('result', '')
    print('=====', os.path.basename(p), st)
    for s in steps:
        print('   ', s)
    print(ans if full else ans[:300])
