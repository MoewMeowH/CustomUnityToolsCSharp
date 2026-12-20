"""B: MCP proxy in front of `codegraph serve --mcp`; appends Unity asset-link summaries to codegraph_explore results.
usage: python -I wrap.py <links.db> <node> <codegraph npm-shim.js>"""
import json, os, re, subprocess, sys, threading
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from ulinks import Links, LIMIT_NOTE

L = Links(sys.argv[1])
LINKED = L.linked_classes()
child = subprocess.Popen([sys.argv[2], sys.argv[3], 'serve', '--mcp'], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                         encoding='utf-8', errors='replace', bufsize=1)
explore_ids = {}  # request id -> query arguments
lock = threading.Lock()
out_lock = threading.Lock()
sys.stdin.reconfigure(encoding='utf-8')
sys.stdout.reconfigure(encoding='utf-8')


def write_out(line):
    with out_lock:
        sys.stdout.write(line + '\n')
        sys.stdout.flush()


def appendix(text, query):
    qtok = set(re.findall(r'[A-Za-z_]\w+', query))
    # classes the result lists as symbols ("`Name` (path:line)") plus classes named in the query
    shown = re.findall(r'`([A-Za-z_]\w*)` \(', text)
    counts = {}
    for t in re.findall(r'[A-Za-z_]\w+', text):  # any mention counts a little, listed symbols more
        if t in LINKED:
            counts[t] = counts.get(t, 0) + 1
    for t in shown:
        if t in LINKED:
            counts[t] = counts.get(t, 0) + 10
    for t in qtok:
        if t in LINKED:
            counts[t] = counts.get(t, 0) + 100
    if not counts:
        return ''
    lines = []
    for cls, _ in sorted(counts.items(), key=lambda kv: -kv[1])[:4]:
        parts = L.class_summary(cls)
        for meth in qtok:
            if meth != cls and L.q('select 1 from uevent where type=? and method=? limit 1', cls, meth):
                parts += [f'{meth}: ' + s for s in L.method_summary(cls, meth)]
        if parts:
            lines.append(f'- {cls}: ' + ' / '.join(parts))
    if not lines:
        return ''
    return '\n\n**Unity 에셋 연결** ' + LIMIT_NOTE + '\n' + '\n'.join(lines)


def pump_child():
    for line in child.stdout:
        line = line.rstrip('\n')
        try:
            msg = json.loads(line)
        except Exception:
            write_out(line)
            continue
        mid = msg.get('id')
        with lock:
            query = explore_ids.pop(mid, None)
        if query is not None and isinstance(msg.get('result'), dict):
            content = msg['result'].get('content') or []
            texts = [c.get('text', '') for c in content if c.get('type') == 'text']
            extra = appendix('\n'.join(texts), query)
            if extra:
                content.append({'type': 'text', 'text': extra})
                msg['result']['content'] = content
            line = json.dumps(msg, ensure_ascii=False)
        write_out(line)


threading.Thread(target=pump_child, daemon=True).start()
for line in sys.stdin:
    try:
        msg = json.loads(line)
        if msg.get('method') == 'tools/call' and (msg.get('params') or {}).get('name') == 'codegraph_explore':
            with lock:
                explore_ids[msg.get('id')] = json.dumps((msg['params'].get('arguments') or {}), ensure_ascii=False)
    except Exception:
        pass
    child.stdin.write(line if line.endswith('\n') else line + '\n')
    child.stdin.flush()
child.stdin.close()
child.wait()
