"""Per-question tool calls and tokens per arm (both reps), for the 2nd-round arms."""
import glob, json, os, sys
sys.stdout.reconfigure(encoding='utf-8')
E = sys.argv[1]
ARMS = sys.argv[2].split(',')


def one(p):
    calls, tok = 0, 0
    for ln in open(p, encoding='utf-8'):
        try:
            o = json.loads(ln)
        except Exception:
            continue
        if o.get('type') == 'assistant':
            calls += sum(1 for c in o['message'].get('content', []) if c.get('type') == 'tool_use')
        if o.get('type') == 'result':
            u = o.get('usage', {})
            tok = u.get('input_tokens', 0) + u.get('cache_read_input_tokens', 0) + u.get('cache_creation_input_tokens', 0) + u.get('output_tokens', 0)
    return calls, tok


print('q   ' + ''.join(f'{a:>16}' for a in ARMS))
for q in (1, 2, 3, 4, 5, 6, 7, 8, 9, 11, 12, 13, 14, 15, 16):
    cells = []
    for a in ARMS:
        rs = [one(p) for p in sorted(glob.glob(os.path.join(E, 'runs', f'q{q}_r*_{a}.jsonl')))]
        cells.append('/'.join(str(c) for c, _ in rs) + ' ' + '/'.join(f'{t // 1000}k' for _, t in rs))
    print(f'q{q:<3}' + ''.join(f'{c:>16}' for c in cells))
