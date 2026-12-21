"""B: MCP proxy in front of `codegraph serve --mcp`; appends Unity asset-link summaries to codegraph_explore results.
usage: python -I wrap.py <links.db> <node> <codegraph npm-shim.js> [--code]"""
import json, os, re, subprocess, sys, threading
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from ulinks import Links, LIMIT_NOTE
from server import lookup  # unity_links answers, merged into explore so the model sees one tool

L = Links(sys.argv[1])
CODE = '--code' in sys.argv[4:]  # also append Roslyn code usages (needs import_roslyn.py tables)
LINKED = L.linked_classes()
if CODE:
    LINKED |= {r[0] for r in L.q('select distinct to_cls from code_ref')}
child = subprocess.Popen([sys.argv[2], sys.argv[3], 'serve', '--mcp'], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                         encoding='utf-8', errors='replace', bufsize=1)
explore_ids = {}  # request id -> query arguments
list_ids = set()  # tools/list request ids, to extend the explore description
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
    lines = []
    for cls, _ in sorted(counts.items(), key=lambda kv: -kv[1])[:4]:
        parts = L.class_summary(cls)
        for meth in qtok:
            if meth != cls and L.q('select 1 from uevent where type=? and method=? limit 1', cls, meth):
                parts += [f'{meth}: ' + s for s in L.method_summary(cls, meth)]
        if CODE and cls in qtok:  # Roslyn usages only for classes the query names, to keep the result short
            parts += L.code_summary(cls, [m for m in qtok if m != cls and L.q('select 1 from code_ref where to_cls=? and to_member=? limit 1', cls, m)])
        if parts:
            lines.append(f'- {cls}: ' + ' / '.join(parts))
    extra = asset_terms(query, set(counts))
    if not lines and not extra:
        return ''
    out = '\n\n**Unity 에셋 연결** ' + LIMIT_NOTE + ''.join('\n' + ln for ln in lines)
    for term in extra:
        body = lookup(term).split('\n')
        out += f'\n**{term}**\n' + '\n'.join(body[:LOOKUP_LINES]) + (f'\n  … {len(body) - LOOKUP_LINES}줄 더' if len(body) > LOOKUP_LINES else '')
    return out


LOOKUP_LINES = 40
RE_FILE = re.compile(r'Assets/[^\s"\'`,)]+|[\w.\-]+\.(?:prefab|unity|anim|controller|overrideController|asset|csv|mat)\b')
RE_TERM = re.compile(r'[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)?')


def keyish(t):
    return '_' in t or any(c.isdigit() for c in t) or len(t) >= 10


def asset_terms(query, classes):
    # names in the query that unity_links answers (asset paths, tables, table IDs / string keys, Enum.Member,
    # define symbols, OnClick method names); classes already have a summary above
    terms = list(dict.fromkeys(RE_FILE.findall(query)))
    for t in dict.fromkeys(RE_TERM.findall(query)):
        if t in classes or t in terms:
            continue
        if '.' in t:
            a, b = t.rsplit('.', 1)
            hit = L.q('select 1 from enum_member where enum=? and member=? limit 1', a, b)
        else:
            hit = (L.q('select 1 from tbl where name=? limit 1', t)
                   or L.q('select 1 from define_use where symbol=? limit 1', t)
                   or L.q('select 1 from uevent where method=? limit 1', t)
                   or (keyish(t) and (L.q('select 1 from tbl_row where id=? limit 1', t)
                                      or L.q('select 1 from strhit where value=? limit 1', t))))
        if hit:
            terms.append(t)
    return terms[:3]


EXPLORE_NOTE = (' Results also end with Unity asset links from serialized scenes, prefabs and CSV tables: '
                'which prefab/scene object a class is attached to, OnClick/UnityEvent bindings, field values saved in assets, '
                'and, when the query names an asset path, table, table ID / string key, Enum.Member, define symbol or OnClick method, '
                'where those are used. Put such names in the query instead of grepping YAML or GUIDs.')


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
            is_list = mid in list_ids
            list_ids.discard(mid)
        if is_list and isinstance(msg.get('result'), dict):
            for tool in msg['result'].get('tools') or []:
                if tool.get('name') == 'codegraph_explore':
                    tool['description'] = (tool.get('description') or '') + EXPLORE_NOTE
            line = json.dumps(msg, ensure_ascii=False)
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
        if msg.get('method') == 'tools/list':
            with lock:
                list_ids.add(msg.get('id'))
        if msg.get('method') == 'tools/call' and (msg.get('params') or {}).get('name') == 'codegraph_explore':
            with lock:
                explore_ids[msg.get('id')] = json.dumps((msg['params'].get('arguments') or {}), ensure_ascii=False)
    except Exception:
        pass
    child.stdin.write(line if line.endswith('\n') else line + '\n')
    child.stdin.flush()
child.stdin.close()
child.wait()
