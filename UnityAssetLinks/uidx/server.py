"""Unity asset-link MCP server (prototype, stdio). usage: python -I server.py <db_path>"""
import json, os, re, sqlite3, sys

DB = sys.argv[1]
db = sqlite3.connect(f'file:{DB}?mode=ro', uri=True, check_same_thread=False)
CAP = 25

TOOL = {
    'name': 'unity_links',
    'description': (
        'Finds links that live outside C# code in this Unity project: scenes, prefabs, animations, '
        'CSV data tables and ProjectSettings. Give one name and get file:line results for: '
        'a script class -> prefabs/scenes it is attached to (with GameObject names, and how many prefabs nest those prefabs), '
        'UnityEvent/Button OnClick bindings and animation events that call its methods, table rows naming the class; '
        'a method name (or Class.Method) -> OnClick/UnityEvent bindings (with argument) and animation events calling it; '
        'an asset path or file name -> what it contains (scripts, OnClick calls, nested prefabs), who nests or references it, '
        'table rows and code constants/strings that point to it; '
        'a table name (e.g. UITable) -> CSV file, record class, and which columns link to assets, classes, enums or other tables; '
        'a table ID or string key (or Enum.Member) -> its rows, plus code strings, constants, prefab fields and other tables that use it; '
        'a define symbol -> platforms that set it and #if/Conditional usages. '
        'Code-to-code calls are not covered; use code search for those.'),
    'inputSchema': {'type': 'object', 'properties': {'name': {'type': 'string', 'description': 'class, method, Class.Method, asset path/name, table name, table ID / string key, Enum.Member, or define symbol'}}, 'required': ['name']},
}


def q(sql, *a):
    return db.execute(sql, a).fetchall()


def cap(rows, fmt, n=CAP):
    out = [fmt(r) for r in rows[:n]]
    if len(rows) > n:
        out.append(f'  ... and {len(rows) - n} more')
    return out


def go_at(asset, line):
    # object path of the component (or nested instance) holding a serialized value, as "Root/Child  "
    r = q('select go from strhit_go where src=? and line=? limit 1', asset, line)
    return f'{r[0][0]}  ' if r and r[0][0] else ''


def nest_count(path):
    return q('select count(distinct asset) from nest where src=?', path)[0][0]


def script_section(name):
    out = []
    for kind, path, line in q("select kind, path, line from cls where name=? and kind in ('class','struct')", name):
        out.append(f'## {kind} {name}  ({path}:{line})')
    sp = [r[0] for r in q("select path from asset where path like ?", f'%/{name}.cs')]
    for s in sp:
        rows = q('select asset, line, go from attach where script=? order by asset, line', s)
        if rows:
            out.append(f'Attached as component in {len(set(r[0] for r in rows))} assets ({len(rows)} components):')
            seen = {}
            for a, l, g in rows:
                seen.setdefault(a, []).append((l, g))
            items = sorted(seen.items(), key=lambda kv: -nest_count(kv[0]))
            for a, lst in items[:CAP]:
                nc = nest_count(a) if a.endswith('.prefab') else 0
                gos = ', '.join(f'{g or "?"}@{l}' for l, g in lst[:4]) + (f' +{len(lst) - 4}' if len(lst) > 4 else '')
                out.append(f'  {a}  [{gos}]' + (f'  <- nested by {nc} assets' if nc else ''))
            if len(items) > CAP:
                out.append(f'  ... and {len(items) - CAP} more assets')
    ev = q('select asset, line, field, method, mode, arg, go from uevent where type=? order by method, asset', name)
    if ev:
        out.append(f'UnityEvent/OnClick bindings targeting {name}: {len(ev)}')
        out += cap(ev, lambda r: f'  {r[0]}:{r[1]}  {r[2]} on "{r[6]}" -> {name}.{r[3]}({fmt_arg(r[4], r[5])})')
    meths = {r[0] for r in q('select name from method where cls=?', name)}
    if meths:
        an = [r for r in q('select asset, line, func, param from anim_event') if r[2] in meths]
        if an:
            out.append('Animation events whose function name matches a method of this class (name match):')
            out += cap(an, lambda r: f'  {r[0]}:{r[1]}  {r[2]}({r[3]})')
    tl = q("select tbl, id, line, col from tbl_link where kind='class' and value=?", name)
    if tl:
        out.append('Table rows naming this class:')
        out += cap(tl, lambda r: f'  {csv_of(r[0])}:{r[2]}  {r[0]}[{r[1]}].{r[3]} = {name}')
    return out


def fmt_arg(mode, arg):
    return {1: '', 2: f'obj:{arg}', 3: arg, 4: arg, 5: f'"{arg}"', 6: 'true' if arg == '1' else 'false' if arg == '0' else arg}.get(mode, arg or '')


def csv_of(t):
    r = q('select csv from tbl where name=?', t)
    return r[0][0] if r else t


def method_section(name):
    typ, meth = (name.rsplit('.', 1) if '.' in name else (None, name))
    out = []
    ev = q('select asset, line, field, type, method, mode, arg, go from uevent where method=?' + (' and type=?' if typ else ''), *([meth, typ] if typ else [meth]))
    if ev:
        out.append(f'## UnityEvent/OnClick bindings calling {name}: {len(ev)}')
        out += cap(ev, lambda r: f'  {r[0]}:{r[1]}  {r[2]} on "{r[7]}" -> {r[3]}.{r[4]}({fmt_arg(r[5], r[6])})')
    an = q('select asset, line, func, param from anim_event where func=?', meth)
    if an:
        out.append(f'## Animation events calling {meth}:')
        for a, l, f, p in an[:CAP]:
            users = q('select distinct asset from ref where target=?', a)
            out.append(f'  {a}:{l}  {f}({p})' + (f'  <- used by {", ".join(u[0] for u in users[:4])}' if users else ''))
    if typ and not ev and not an and q('select 1 from method where cls=? and name=?', typ, meth):
        other = method_section(meth)
        if other:
            out.append(f'## No UnityEvent/animation binding targets {typ}.{meth} directly. Bindings calling a method named {meth} on other types:')
            out += other
        else:
            out.append(f'## No UnityEvent/animation binding calls {meth} on any type (only code calls, if any).')
        return out
    if ev or an:
        for path, line in q('select path, line from method where name=?' + (' and cls=?' if typ else ''), *([meth, typ] if typ else [meth]))[:5]:
            out.append(f'  (method {meth} defined at {path}:{line})')
    return out


def asset_section(path):
    out = [f'## asset {path}']
    at = q('select line, go, script from attach where asset=? order by line', path)
    if at:
        cnt = {}
        for l, g, s in at:
            cnt.setdefault(s, []).append(f'{g or "?"}@{l}')
        out.append(f'Scripts attached here ({len(at)} components):')
        for s, lst in sorted(cnt.items(), key=lambda kv: -len(kv[1]))[:CAP]:
            out.append(f'  {s}  x{len(lst)}  [{", ".join(lst[:3])}{" ..." if len(lst) > 3 else ""}]')
    ev = q('select line, field, type, method, mode, arg, go from uevent where asset=? order by line', path)
    if ev:
        out.append(f'UnityEvent/OnClick calls inside: {len(ev)}')
        out += cap(ev, lambda r: f'  :{r[0]}  {r[1]} on "{r[6]}" -> {r[2]}.{r[3]}({fmt_arg(r[4], r[5])})', 40)
    ns = q('select src, count(*), min(line) from nest where asset=? group by src order by 2 desc', path)
    if ns:
        out.append(f'Nested prefabs inside: {len(ns)} distinct')
        out += cap(ns, lambda r: f'  {r[0]}  x{r[1]} (first :{r[2]})')
    by = q('select asset, count(*), min(line) from nest where src=? group by asset order by asset', path)
    if by:
        out.append(f'Nested by {len(by)} assets:')
        out += cap(by, lambda r: f'  {r[0]}  x{r[1]} (first :{r[2]})')
    rf = q('select asset, field, min(line), count(*) from ref where target=? group by asset, field order by asset', path)
    if rf:
        out.append(f'Referenced (serialized field) by {len(set(r[0] for r in rf))} assets:')
        out += cap(rf, lambda r: f'  {r[0]}:{r[2]}  field {r[1]}' + (f' x{r[3]}' if r[3] > 1 else ''))
    tl = q("select tbl, id, line, col from tbl_link where kind='asset' and value=?", path)
    if tl:
        out.append('Table rows pointing here:')
        out += cap(tl, lambda r: f'  {csv_of(r[0])}:{r[2]}  {r[0]}[{r[1]}].{r[3]}')
        for t, i, l, c in tl[:3]:
            out += enum_for_id(i)
    sh = q("select src, line, field, value, kind from strhit where target=?", path)
    stem = os.path.splitext(path)[0]
    res = path.split('/Resources/', 1)[1].rsplit('.', 1)[0] if '/Resources/' in path else None
    tm = [r for r in q("select src, line, field, value, kind from strhit where kind in ('template','folder')")
          if (r[4] == 'template' and re.match('^' + re.sub(r'\\\{\w+\\\}', '[^/]+', re.escape(r[3])) + '$', path))
          or (r[4] == 'folder' and path.startswith(r[3]))]
    allh = sh + tm
    if allh:
        out.append('Code constants/strings pointing here:')
        for s, l, f, v, k in allh[:CAP]:
            out.append(f'  {s}:{l}  {f or "literal"} = "{v}" ({k})')
            out += const_uses(f)
    if res and not sh:
        out.append(f'  (Resources.Load key would be "{res}")')
    return out


def const_uses(field):
    if not field or '.' not in field:
        return []
    c, n = field.split('.', 1)
    us = q('select path, line from const_use where cls=? and name=?', c, n)
    if not us:
        return []
    return [f'    used at: ' + ', '.join(f'{p}:{l}' for p, l in us[:8]) + (f' (+{len(us) - 8})' if len(us) > 8 else '')]


def enum_for_id(i):
    em = q('select enum, path, line from enum_member where member=?', i)
    return [f'  enum member {e}.{i} at {p}:{l}' for e, p, l in em[:3]]


def table_section(name):
    t = q('select csv, class_path, rows, id_col from tbl where name=?', name)
    if not t:
        return []
    csvp, cp, rows, idc = t[0]
    out = [f'## table {name}: {csvp} ({rows} rows, id column "{idc}")' + (f', class {cp}' if cp else '')]
    for rc in q("select name, path, line from cls where name like ? and name like '%Record'", f'%{name}%')[:3]:
        out.append(f'  record class {rc[0]} at {rc[1]}:{rc[2]}')
    cols = q('select col, kind, target, coverage from tbl_col where tbl=?', name)
    if cols:
        out.append('Linking columns:')
        for c, k, tg, cv in cols:
            out.append(f'  {c}: {k}' + (f' -> {tg}' if tg else '') + f' ({cv:.0%})')
    inc = q("select tbl, col from tbl_col where kind='fk' and target=?", name)
    if inc:
        out.append('Other tables pointing at this table: ' + ', '.join(f'{a}.{b}' for a, b in inc[:30]))
    uses = q("select path, line from cls where name=?", name)
    for p, l in uses[:2]:
        out.append(f'  table class defined at {p}:{l}')
    return out


def key_section(key):
    out = []
    rows = q('select tbl, line, preview from tbl_row where id=?', key)
    if rows:
        out.append(f'## table rows with id "{key}":')
        for t, l, pv in rows[:10]:
            out.append(f'  {csv_of(t)}:{l}  {pv}')
            for c, k, tg, v in q('select col, kind, target, value from tbl_link where tbl=? and id=?', t, key)[:12]:
                out.append(f'    {c} -> {v} ({k}{" " + tg if tg else ""})')
    out += enum_for_id(key)
    back = q('select tbl, id, line, col from tbl_link where value=?', key)
    if back:
        out.append(f'Other table rows referencing "{key}": {len(back)}')
        out += cap(back, lambda r: f'  {csv_of(r[0])}:{r[2]}  {r[0]}[{r[1]}].{r[3]}', 15)
    sh = q("select src, line, field, guess from strhit where value=? and kind='table' group by src, line, field", key)
    if sh:
        code = [r for r in sh if r[0].endswith('.cs')]
        assets = [r for r in sh if not r[0].endswith('.cs')]
        if code:
            out.append('Code strings/constants using it:')
            for s, l, f, g in code[:CAP]:
                out.append(f'  {s}:{l}  {f or "literal"}' + ('  (id exists in several tables)' if g else ''))
                out += const_uses(f)
        if assets:
            out.append(f'Prefab/scene/asset fields holding it: {len(assets)}')
            out += cap(assets, lambda r: f'  {r[0]}:{r[1]}  {go_at(r[0], r[1])}{r[2]}', 20)
    return out


def define_section(sym):
    out = []
    sets = [r for r in q('select platform, symbols, path, line from define_set') if sym in r[1].split(';')]
    uses = q('select path, line, text from define_use where symbol=?', sym)
    if not sets and not uses:
        return []
    out.append(f'## define {sym}')
    out += [f'  set for {p}: {pa}:{l}' for p, s, pa, l in sets]
    if not sets:
        out.append('  not set in ProjectSettings scriptingDefineSymbols')
    out.append(f'Usages (#if / Conditional("...")): {len(uses)}')
    out += cap(uses, lambda r: f'  {r[0]}:{r[1]}  {r[2]}', 40)
    sh = q("select src, line, field, value from strhit where kind='define' and target=?", sym)
    if sh:
        out.append(f'Code strings/constants containing "{sym}" (e.g. [Conditional(Const)], build scripts adding the symbol): {len(sh)}')
        for s, l, f, v in sh[:CAP]:
            out.append(f'  {s}:{l}  {f or "literal"} = "{v[:80]}"')
            out += const_uses(f)
    return out


def lookup(name):
    name = name.strip().strip('"\'')
    out = []
    if '.' in name and not name.startswith('Assets/'):
        a, b = name.rsplit('.', 1)
        if q('select 1 from enum_member where enum=? and member=?', a, b):
            out += key_section(b) or [f'## enum {a}.{b} (no table row)'] + enum_for_id(b)
    if name.startswith(('Assets/', 'Packages/')):
        if q('select 1 from asset where path=?', name):
            out += asset_section(name)
    else:
        stem_hits = [r[0] for r in q("select path from asset where path like ? and path not like '%.cs' and path not like '%.meta'", f'%/{name}.%')]
        stem_hits = [p for p in stem_hits if os.path.splitext(os.path.basename(p))[0] == name or os.path.basename(p) == name]
        for p in stem_hits[:3]:
            out += asset_section(p)
        out += table_section(name)
        if not out or q("select 1 from cls where name=?", name):
            out += script_section(name) if q("select 1 from cls where name=? and kind in ('class','struct')", name) else []
        out += method_section(name)
        if '.' not in name:
            out += key_section(name)
            out += define_section(name)
    out = [l for l in out if l]
    if not out:
        cands = q("select name from cls where name like ? limit 8", f'%{name}%')
        cands += q("select path from asset where path like ? and path not like '%.meta' limit 8", f'%{name}%')
        cands += q("select id from tbl_row where id like ? limit 8", f'%{name}%')
        out = [f'No exact match for "{name}".'] + ([f'Similar: ' + ', '.join(c[0] for c in cands[:20])] if cands else [])
    return '\n'.join(out)


def send(obj):
    sys.stdout.write(json.dumps(obj, ensure_ascii=False) + '\n')
    sys.stdout.flush()


def serve():
    sys.stdin.reconfigure(encoding='utf-8')
    sys.stdout.reconfigure(encoding='utf-8')
    for raw in sys.stdin:
        raw = raw.strip()
        if not raw:
            continue
        try:
            msg = json.loads(raw)
        except Exception:
            continue
        mid, method = msg.get('id'), msg.get('method')
        if mid is None:
            continue
        if method == 'initialize':
            send({'jsonrpc': '2.0', 'id': mid, 'result': {'protocolVersion': msg.get('params', {}).get('protocolVersion', '2024-11-05'),
                  'capabilities': {'tools': {}}, 'serverInfo': {'name': 'unity-links', 'version': '0.1'}}})
        elif method == 'tools/list':
            send({'jsonrpc': '2.0', 'id': mid, 'result': {'tools': [TOOL]}})
        elif method == 'tools/call':
            args = msg.get('params', {}).get('arguments', {}) or {}
            try:
                text = lookup(str(args.get('name', '')))
                send({'jsonrpc': '2.0', 'id': mid, 'result': {'content': [{'type': 'text', 'text': text}]}})
            except Exception as e:
                send({'jsonrpc': '2.0', 'id': mid, 'result': {'content': [{'type': 'text', 'text': f'error: {e}'}], 'isError': True}})
        elif method == 'ping':
            send({'jsonrpc': '2.0', 'id': mid, 'result': {}})
        else:
            send({'jsonrpc': '2.0', 'id': mid, 'error': {'code': -32601, 'message': 'method not found'}})


if __name__ == '__main__':  # wrap.py imports lookup() from here
    serve()
