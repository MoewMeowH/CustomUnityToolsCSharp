import glob, json, os, re, statistics, sys
sys.stdout.reconfigure(encoding='utf-8')
E = sys.argv[1]
rows = {}
for p in sorted(glob.glob(os.path.join(E, 'runs', 'q*_r*_*.jsonl'))):
    m = re.search(r'q(\d+)_r(\d+)_(\w+)\.jsonl$', p)
    q, r, arm = int(m.group(1)), int(m.group(2)), m.group(3)
    calls = reads = cg = un = 0
    res = None
    tools_seen = None
    for ln in open(p, encoding='utf-8'):
        try:
            o = json.loads(ln)
        except Exception:
            continue
        if o.get('type') == 'system' and o.get('subtype') == 'init':
            tools_seen = [t for t in o.get('tools', []) if t.startswith('mcp__')]
        if o.get('type') == 'assistant':
            for c in o['message'].get('content', []):
                if c.get('type') == 'tool_use':
                    calls += 1
                    n = c['name']
                    reads += n == 'Read'
                    cg += 'codegraph' in n
                    un += 'unity_links' in n
        if o.get('type') == 'result':
            res = o
    if not res:
        print('no result', p)
        continue
    u = res.get('usage', {})
    tok = u.get('input_tokens', 0) + u.get('cache_read_input_tokens', 0) + u.get('cache_creation_input_tokens', 0) + u.get('output_tokens', 0)
    rows[(q, r, arm)] = dict(calls=calls, reads=reads, cg=cg, un=un, tok=tok, cost=res.get('total_cost_usd', 0), sec=res.get('duration_ms', 0) / 1000, mcp=tools_seen)
    print(f'q{q} r{r} {arm:4} calls={calls:2} read={reads:2} cg={cg} un={un} tok={tok // 1000}k cost=${res.get("total_cost_usd", 0):.3f} {res.get("duration_ms", 0) / 1000:.0f}s mcp={tools_seen}')
print()
for name, sel in (('exp3', lambda q: q < 10), ('exp4', lambda q: q > 10)):
    for arm in ('none', 'cg', 'cgu', 'cguh', 'cgab', 'cgabg', 'cgab1', 'cgx', 'cgxr', 'sk'):
        rs = [v for k, v in rows.items() if k[2] == arm and sel(k[0])]
        if rs:
            med = lambda f: statistics.median(x[f] for x in rs)
            print(f'{name} {arm:4} n={len(rs)} calls={med("calls")} read={med("reads")} tok={med("tok") // 1000}k cost=${med("cost"):.3f} sec={med("sec"):.1f} total=${sum(x["cost"] for x in rs):.2f}')
