"""Unity asset-link indexer (prototype). usage: python -I index.py <project_root> <db_path>"""
import csv, json, os, re, sqlite3, sys, time

sys.stdout.reconfigure(encoding='utf-8')
csv.field_size_limit(1 << 30)
ROOT = os.path.abspath(sys.argv[1])
DB = sys.argv[2]
t0 = time.time()


def rel(p):
    return os.path.relpath(p, ROOT).replace('\\', '/')


def read_lines(p):
    with open(p, 'r', encoding='utf-8-sig', errors='replace') as fh:
        return fh.read().split('\n')


if os.path.exists(DB):
    os.remove(DB)
db = sqlite3.connect(DB)
db.executescript('''
create table asset(path text primary key, guid text);
create table cls(name text, kind text, path text, line int);
create table enum_member(enum text, member text, path text, line int);
create table method(cls text, name text, path text, line int);
create table attach(asset text, line int, go text, script text);
create table nest(asset text, line int, src text);
create table ref(asset text, line int, field text, target text);
create table uevent(asset text, line int, field text, type text, method text, mode int, arg text, go text);
create table anim_event(asset text, line int, func text, param text);
create table define_set(platform text, symbols text, path text, line int);
create table define_use(symbol text, path text, line int, text text);
create table tbl(name text, csv text, class_path text, rows int, id_col text);
create table tbl_col(tbl text, col text, kind text, target text, coverage real);
create table tbl_row(tbl text, id text, line int, preview text);
create table tbl_link(tbl text, id text, line int, col text, kind text, target text, value text);
create table const(cls text, name text, value text, path text, line int);
create table strhit(src text, line int, field text, value text, kind text, target text, target_line int, guess int);
create table const_use(cls text, name text, path text, line int);
''')

# ---------- 1. meta: guid -> path ----------
guid2path = {}
asset_paths = set()
for top in ('Assets', 'Packages'):
    for root, dirs, files in os.walk(os.path.join(ROOT, top)):
        for f in files:
            if not f.endswith('.meta'):
                continue
            p = os.path.join(root, f)
            with open(p, 'r', encoding='utf-8', errors='replace') as fh:
                for ln in fh:
                    if ln.startswith('guid:'):
                        g = ln.split(':', 1)[1].strip()
                        ap = rel(p)[:-5]
                        guid2path[g] = ap
                        asset_paths.add(ap)
                        break
db.executemany('insert into asset values(?,?)', [(p, g) for g, p in guid2path.items()])
resources = {}  # Resources.Load key -> path
for ap in asset_paths:
    i = ap.find('/Resources/')
    if i >= 0:
        key = os.path.splitext(ap[i + len('/Resources/'):])[0]
        resources.setdefault(key, ap)
print('meta', len(guid2path), round(time.time() - t0, 1))

# ---------- 2. C# ----------
RE_DECL = re.compile(r'\b(class|struct|interface|enum)\s+([A-Za-z_]\w*)')
RE_METHOD = re.compile(r'^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|private|protected|internal|static|virtual|override|async|sealed|abstract|new|unsafe)\s+)*[\w<>\[\],.? ]+?\s+([A-Za-z_]\w*)\s*\([^;]*$')
RE_CONST = re.compile(r'(?:\bconst|\bstatic\s+readonly)\s+string\s+([A-Za-z_]\w*)\s*=\s*(.+?);')
RE_LIT = re.compile(r'(\$?@?)"((?:[^"\\]|\\.)*)"')
RE_IFDEF = re.compile(r'^\s*#\s*(?:if|elif)\b(.*)')
RE_COND = re.compile(r'Conditional\(\s*"([^"]+)"')
NOT_METHOD = {'if', 'for', 'foreach', 'while', 'switch', 'catch', 'using', 'lock', 'return', 'new', 'nameof', 'typeof', 'sizeof', 'base', 'this'}
cs_files = []
for root, dirs, files in os.walk(os.path.join(ROOT, 'Assets')):
    for f in files:
        if f.endswith('.cs'):
            cs_files.append(os.path.join(root, f))
cls_names = {}
consts_raw = []  # (cls, name, rhs, path, line)
literals = []  # (value, path, line)
cs_text = {}
for p in cs_files:
    rp = rel(p)
    lines = read_lines(p)
    cs_text[rp] = lines
    cur_cls = os.path.splitext(os.path.basename(p))[0]
    in_block = False
    full = '\n'.join(lines)
    for m in re.finditer(r'\benum\s+([A-Za-z_]\w*)\s*(?::\s*\w+)?\s*\{([^}]*)\}', full):
        base_line = full.count('\n', 0, m.start(2)) + 1
        body = m.group(2)
        off = 0
        for part in body.split(','):
            ln_no = base_line + body.count('\n', 0, off)
            off += len(part) + 1
            name = re.sub(r'//[^\n]*|/\*.*?\*/|\[[^\]]*\]', '', part, flags=re.S).split('=')[0].strip()
            if re.fullmatch(r'[A-Za-z_]\w*', name or ''):
                lead = len(part) - len(part.lstrip())
                ln_no += part[:lead].count('\n')
                db.execute('insert into enum_member values(?,?,?,?)', (m.group(1), name, rp, ln_no))
    for i, ln in enumerate(lines, 1):
        s = ln.strip()
        if in_block:
            if '*/' in s:
                in_block = False
            continue
        if s.startswith('/*') and '*/' not in s:
            in_block = True
            continue
        if s.startswith('//') or s.startswith('*'):
            continue
        md = RE_IFDEF.match(ln)
        if md:
            for sym in re.findall(r'[A-Za-z_]\w*', md.group(1)):
                if sym not in ('defined', 'true', 'false'):
                    db.execute('insert into define_use values(?,?,?,?)', (sym, rp, i, s[:120]))
            continue
        for sym in RE_COND.findall(ln):
            db.execute('insert into define_use values(?,?,?,?)', (sym, rp, i, s[:120]))
        code = ln.split('//')[0] if '"' not in ln else ln
        for m in RE_DECL.finditer(code):
            if m.group(1) != 'enum':
                cur_cls = m.group(2)
            cls_names.setdefault(m.group(2), (m.group(1), rp, i))
            db.execute('insert into cls values(?,?,?,?)', (m.group(2), m.group(1), rp, i))
        mm = RE_METHOD.match(code)
        if mm and mm.group(1) not in NOT_METHOD and '=' not in code.split('(')[0]:
            db.execute('insert into method values(?,?,?,?)', (cur_cls, mm.group(1), rp, i))
        mc = RE_CONST.search(code)
        if mc:
            consts_raw.append((cur_cls, mc.group(1), mc.group(2), rp, i))
        for m in RE_LIT.finditer(code):
            v = m.group(2)
            if len(v) >= 3 and not ('$' in m.group(1) and '{' in v):
                literals.append((v, rp, i))
print('cs', len(cs_files), 'classes', len(cls_names), 'literals', len(literals), round(time.time() - t0, 1))

# evaluate constants (interpolation, concatenation, references)
cvals = {}
craw = {(c, n): (r, p, l) for c, n, r, p, l in consts_raw}


def eval_const(c, n, depth=0):
    if (c, n) in cvals:
        return cvals[(c, n)]
    if depth > 8 or (c, n) not in craw:
        return None
    rhs = craw[(c, n)][0]
    out = []
    for tok in re.split(r'\s*\+\s*(?=(?:[^"]*"[^"]*")*[^"]*$)', rhs):
        tok = tok.strip()
        m = re.fullmatch(r'(\$?)@?"((?:[^"\\]|\\.)*)"', tok)
        if m:
            s = m.group(2)
            if m.group(1):
                def hole(mh):
                    ref = mh.group(1)
                    if re.fullmatch(r'\d+', ref):
                        return '{' + ref + '}'
                    rc, rn = (ref.split('.', 1) if '.' in ref else (c, ref))
                    v = eval_const(rc, rn, depth + 1)
                    return v if v is not None else '{' + ref + '}'
                s = re.sub(r'\{([\w.]+)\}', hole, s)
            out.append(s)
            continue
        m = re.fullmatch(r'([A-Za-z_]\w*)(?:\.([A-Za-z_]\w*))?', tok)
        if m:
            rc, rn = (m.group(1), m.group(2)) if m.group(2) else (c, m.group(1))
            v = eval_const(rc, rn, depth + 1)
            if v is None:
                return None
            out.append(v)
            continue
        return None
    cvals[(c, n)] = ''.join(out)
    return cvals[(c, n)]


for (c, n), (r, p, l) in craw.items():
    v = eval_const(c, n)
    if v is not None:
        db.execute('insert into const values(?,?,?,?,?)', (c, n, v, p, l))

# ---------- 3. ProjectSettings defines ----------
ps = os.path.join(ROOT, 'ProjectSettings', 'ProjectSettings.asset')
if os.path.exists(ps):
    lines = read_lines(ps)
    for i, ln in enumerate(lines):
        if ln.strip() == 'scriptingDefineSymbols:':
            ind = len(ln) - len(ln.lstrip())
            for j in range(i + 1, len(lines)):
                l2 = lines[j]
                if len(l2) - len(l2.lstrip()) <= ind:
                    break
                k, _, v = l2.strip().partition(':')
                db.execute('insert into define_set values(?,?,?,?)', (k, v.strip(), 'ProjectSettings/ProjectSettings.asset', j + 1))

# ---------- 4. tables ----------
tables = {}  # name -> dict(cols, rows:list[(id,line,row)])
for root, dirs, files in os.walk(os.path.join(ROOT, 'Assets')):
    for f in files:
        if not f.lower().endswith('.csv'):
            continue
        p = os.path.join(root, f)
        name = os.path.splitext(f)[0]
        with open(p, 'r', encoding='utf-8-sig', errors='replace', newline='') as fh:
            rd = csv.reader(fh)
            try:
                header = next(rd)
            except StopIteration:
                continue
            rows = []
            start = rd.line_num + 1
            for row in rd:
                if row and row[0].strip():
                    rows.append((row[0].strip(), start, row))
                start = rd.line_num + 1
        tables[name] = {'csv': rel(p), 'header': header, 'rows': rows}
id_sets = {n: {r[0] for r in t['rows']} for n, t in tables.items()}
enum_sets = {}
for e, m in db.execute('select enum, member from enum_member'):
    enum_sets.setdefault(e, set()).add(m)


def expand(v):
    v = v.strip()
    if v.startswith('[') and v.endswith(']'):
        try:
            arr = json.loads(v)
            return [str(x).strip() for x in arr if str(x).strip()]
        except Exception:
            pass
    return [v] if v else []


def is_num(v):
    return re.fullmatch(r'-?\d+(\.\d+)?', v) is not None


for name, t in tables.items():
    header, rows = t['header'], t['rows']
    cp = cls_names.get(name, (None, None))[1]
    db.execute('insert into tbl values(?,?,?,?,?)', (name, t['csv'], cp, len(rows), header[0] if header else ''))
    for r_id, line, row in rows:
        preview = ' | '.join(f'{header[k]}={row[k][:40]}' for k in range(min(len(row), len(header), 4)) if row[k])
        db.execute('insert into tbl_row values(?,?,?,?)', (name, r_id, line, preview))
    for ci, col in enumerate(header):
        vals = []
        for r_id, line, row in rows:
            if ci < len(row):
                vals.extend(expand(row[ci]))
        distinct = set(vals)
        if not distinct:
            continue
        kind = target = None
        cov = 0.0
        assets_n = sum(1 for v in distinct if v.startswith('Assets/'))
        if assets_n / len(distinct) >= 0.5:
            kind, target, cov = 'asset', '', assets_n / len(distinct)
        else:
            cn = sum(1 for v in distinct if v in cls_names)
            if cn / len(distinct) >= 0.5 and cn >= 1:
                kind, target, cov = 'class', '', cn / len(distinct)
        if kind is None:
            best = None
            for e, ms in enum_sets.items():
                inter = len(distinct & ms)
                if inter >= 2 and inter / len(distinct) >= 0.9:
                    sc = (inter / len(distinct), -abs(len(ms) - len(distinct)))
                    if best is None or sc > best[0]:
                        best = (sc, e)
            if best:
                kind, target, cov = 'enum', best[1], best[0][0]
        if kind is None and ci > 0:
            best = None
            for other, ids in id_sets.items():
                if other == name:
                    continue
                inter = len(distinct & ids)
                if inter >= 2 and inter / len(distinct) >= 0.9:
                    sc = (inter / len(distinct), -abs(len(ids) - len(distinct)))
                    if best is None or sc > best[0]:
                        best = (sc, other)
            if best:
                if not all(is_num(v) for v in distinct):  # numeric overlap is mostly coincidence
                    kind, target, cov = 'fk', best[1], best[0][0]
        if kind is None:
            continue
        db.execute('insert into tbl_col values(?,?,?,?,?)', (name, col, kind, target, cov))
        if ci == 0:
            continue
        for r_id, line, row in rows:
            if ci < len(row):
                for v in expand(row[ci]):
                    db.execute('insert into tbl_link values(?,?,?,?,?,?,?)', (name, r_id, line, col, kind, target, v))
print('tables', len(tables), round(time.time() - t0, 1))

# key universe: table IDs that look like keys
STOP = {'true', 'false', 'none', 'null', 'default'}
keys = {}
for name, t in tables.items():
    for r_id, line, row in t['rows']:
        # short plain words ("Title", "Cancel") collide with ordinary strings; keep key-shaped IDs only
        keyish = re.search(r'[_\d]', r_id) or len(r_id) >= 10
        if keyish and re.search(r'[A-Za-z]', r_id) and not is_num(r_id) and r_id.lower() not in STOP:
            keys.setdefault(r_id, []).append((name, line))


define_syms = set()
for (syms,) in db.execute('select symbols from define_set'):
    define_syms.update(s for s in syms.split(';') if s)


def classify(v):
    """-> list of (kind, target, target_line, guess)"""
    out = []
    # define symbols also travel as strings: [Conditional(SomeConst)], build scripts adding symbols
    for s in define_syms & set(re.split(r'[;,\s]+', v)):
        out.append(('define', s, 0, 0))
    if v in keys:
        hits = keys[v]
        for tn, tl in hits[:5]:
            out.append(('table', tn, tl, 1 if len(hits) > 1 else 0))
    if v.startswith('Assets/'):
        if '{' in v and '/' in v:
            rx = re.compile('^' + re.sub(r'\\\{\w+\\\}', '[^/]+', re.escape(v)) + '$')
            ms = [a for a in asset_paths if rx.match(a)]
            if ms:
                out.append(('template', f'{len(ms)} files e.g. ' + ', '.join(sorted(ms)[:3]), 0, 0))
        elif v in asset_paths:
            out.append(('asset', v, 0, 0))
        else:
            # "Assets/" or "Assets/X/" alone says nothing; keep folder constants at least two levels deep
            ms = [a for a in asset_paths if a.startswith(v)] if v.endswith('/') and v.count('/') >= 3 else []
            if ms:
                out.append(('folder', f'{len(ms)} files', 0, 0))
    elif v in resources and ('/' in v or len(v) >= 6):
        out.append(('resources', resources[v], 0, 0))
    return out


hit_consts = []
for c, n, v, p, l in db.execute('select * from const').fetchall():
    for kind, target, tl, guess in classify(v):
        db.execute('insert into strhit values(?,?,?,?,?,?,?,?)', (p, l, f'{c}.{n}', v, kind, target, tl, guess))
        hit_consts.append((c, n))
for v, p, l in literals:
    for kind, target, tl, guess in classify(v):
        db.execute('insert into strhit values(?,?,?,?,?,?,?,?)', (p, l, '', v, kind, target, tl, guess))
# usages of constants that point somewhere
want = {}
for c, n in set(hit_consts):
    want.setdefault(n, set()).add(c)
if want:
    rx = re.compile(r'\b([A-Za-z_]\w*)\.(' + '|'.join(map(re.escape, want)) + r')\b')
    for rp, lines in cs_text.items():
        for i, ln in enumerate(lines, 1):
            for m in rx.finditer(ln):
                if m.group(1) in want[m.group(2)]:
                    db.execute('insert into const_use values(?,?,?,?)', (m.group(1), m.group(2), rp, i))
print('strings', round(time.time() - t0, 1))

# ---------- 5. YAML assets ----------
YEXT = {'.unity', '.prefab', '.controller', '.overridecontroller', '.anim', '.asset', '.playable', '.mat'}
RE_DOC = re.compile(r'^--- !u!(\d+) &(-?\d+)')
RE_REF = re.compile(r'\{fileID: (-?\d+), guid: ([0-9a-f]{32}), type: \d+\}')
RE_KV = re.compile(r'^(\s*)(?:- )?([A-Za-z_][\w.\[\]]*):\s*(.*)$')
SKIP_STR = {'m_Name', 'm_TagString', 'serializedVersion', 'propertyPath', 'm_TargetAssemblyTypeName', 'm_MethodName',
            'm_ObjectArgumentAssemblyTypeName', 'functionName', 'm_EditorClassIdentifier', 'm_NormalTrigger',
            'm_HighlightedTrigger', 'm_PressedTrigger', 'm_SelectedTrigger', 'm_DisabledTrigger', 'm_StringArgument'}
ARG = {2: 'm_ObjectArgument', 3: 'm_IntArgument', 4: 'm_FloatArgument', 5: 'm_StringArgument', 6: 'm_BoolArgument'}
MB_KEYS = {'m_ObjectHideFlags', 'm_CorrespondingSourceObject', 'm_PrefabInstance', 'm_PrefabAsset', 'm_GameObject',
           'm_Enabled', 'm_EditorHideFlags', 'm_Script', 'm_Name', 'm_EditorClassIdentifier', 'serializedVersion'}
src_text = {}  # script path -> source text, to keep only fields the script itself declares
ser = {}  # (script, field path) -> [component count, set(assets), Counter(values)]


def declares(sp, field):
    if sp not in src_text:
        try:
            src_text[sp] = open(os.path.join(ROOT, sp), encoding='utf-8-sig', errors='replace').read()
        except OSError:
            src_text[sp] = ''
    return re.search(r'\b' + re.escape(field) + r'\s*[;=]', src_text[sp]) is not None


def fid_of(val):
    mm = re.search(r'fileID: (-?\d+)', val)
    return mm.group(1) if mm else ''


comp_scripts_all = {}  # asset -> {component fileID: script path}
ov_fields = []  # (source prefab, component fileID there, field path, value, overriding asset)
ov_target = None
comp_paths_all = {}  # asset -> {component fileID: object path}
hit_pending = []  # string hits in prefab overrides, resolved after all files
db.execute('create table strhit_go(src text, line int, go text)')
n_yaml = 0
for top in ('Assets',):
    for root, dirs, files in os.walk(os.path.join(ROOT, top)):
        for f in files:
            ext = os.path.splitext(f)[1].lower()
            if ext not in YEXT:
                continue
            p = os.path.join(root, f)
            lines = read_lines(p)
            if not lines or not lines[0].startswith('%YAML'):
                continue
            n_yaml += 1
            ap = rel(p)
            go_name, comp_go, comp_script = {}, {}, {}
            attaches, events = [], []
            doc_cls = doc_fid = None
            stack = []
            call = None
            ov_path = None
            ov_events = {}
            trans_go, trans_parent, go_trans = {}, {}, {}
            stripped_pi, pi_src, pi_parent, pi_name = {}, {}, {}, {}
            doc_stripped = False
            hit_docs = []  # (line, document fileID, override target) of string hits, for object paths
            ov_target = None
            for i, ln in enumerate(lines, 1):
                md = RE_DOC.match(ln)
                if md:
                    doc_cls, doc_fid = md.group(1), md.group(2)
                    doc_stripped = ln.rstrip().endswith('stripped')
                    stack, call, ov_path = [], None, None
                    continue
                m = RE_KV.match(ln)
                if not m:
                    continue
                ind, key, val = len(m.group(1)), m.group(2), m.group(3).strip()
                while stack and stack[-1][0] >= ind:
                    stack.pop()
                if val == '':
                    stack.append((ind, key))
                elif doc_cls == '114' and ind >= 2 and doc_fid in comp_script and not val.startswith('{'):
                    fpath = [k for d, k in stack if d >= 2] + [key]
                    if fpath[0] not in MB_KEYS and 'm_PersistentCalls' not in fpath and declares(comp_script[doc_fid], fpath[0]):
                        e = ser.setdefault((comp_script[doc_fid], '.'.join(fpath)), [0, set(), {}])
                        e[0] += 1
                        e[1].add(ap)
                        v = val.strip('"\'')
                        e[2][v] = e[2].get(v, 0) + 1
                if ext == '.anim' and key == 'functionName':
                    param = ''
                    for k2 in range(i, min(i + 6, len(lines))):
                        s2 = lines[k2].strip()
                        if s2.startswith('data:') and s2[5:].strip():
                            param = s2[5:].strip()
                            break
                    db.execute('insert into anim_event values(?,?,?,?)', (ap, i, val, param))
                    continue
                if key == 'm_Name' and doc_cls == '1':
                    go_name[doc_fid] = val
                    continue
                if key == 'm_GameObject':
                    mm = re.search(r'fileID: (-?\d+)', val)
                    if mm:
                        comp_go[doc_fid] = mm.group(1)
                        if doc_cls in ('4', '224'):
                            trans_go[doc_fid] = mm.group(1)
                            go_trans[mm.group(1)] = doc_fid
                    continue
                if key == 'm_Father' and doc_cls in ('4', '224'):
                    trans_parent[doc_fid] = fid_of(val)
                    continue
                if key == 'm_PrefabInstance' and doc_stripped:
                    stripped_pi[doc_fid] = fid_of(val)
                    continue
                if key == 'm_TransformParent' and doc_cls == '1001':
                    pi_parent[doc_fid] = fid_of(val)
                    continue
                if key == 'm_Script':
                    mr = RE_REF.search(val)
                    if mr and mr.group(2) in guid2path:
                        comp_script[doc_fid] = guid2path[mr.group(2)]
                        attaches.append((i, doc_fid, guid2path[mr.group(2)]))
                    continue
                if key == 'm_SourcePrefab':
                    mr = RE_REF.search(val)
                    if mr and mr.group(2) in guid2path:
                        db.execute('insert into nest values(?,?,?)', (ap, i, guid2path[mr.group(2)]))
                        pi_src[doc_fid] = guid2path[mr.group(2)]
                    continue
                if key == 'm_Target' and ln.lstrip().startswith('- m_Target'):
                    field = next((k for _, k in reversed(stack) if k not in ('m_Calls', 'm_PersistentCalls')), '')
                    mt = re.search(r'fileID: (-?\d+)', val)
                    call = {'field': field, 'target': mt.group(1) if mt else '', 'type': '', 'method': '', 'mode': 0, 'arg': '', 'line': i, 'doc': doc_fid}
                    continue
                if call is not None:
                    if key == 'm_TargetAssemblyTypeName':
                        call['type'] = val.split(',')[0].strip()
                    elif key == 'm_MethodName':
                        call['method'], call['line'] = val, i
                    elif key == 'm_Mode':
                        call['mode'] = int(val) if val.isdigit() else 0
                    elif key == ARG.get(call['mode']):
                        call['arg'] = val
                    elif key == 'm_CallState':
                        if call['method']:
                            events.append(call)
                        call = None
                    continue
                if key == 'propertyPath':
                    ov_path = val
                    continue
                if key == 'target' and doc_cls == '1001':
                    mr = RE_REF.search(val)
                    ov_target = (mr.group(1), guid2path.get(mr.group(2), '')) if mr else None
                if key == 'value' and ov_path:
                    if ov_path == 'm_Name' and doc_cls == '1001' and val:
                        pi_name.setdefault(doc_fid, val)
                    if doc_cls == '1001' and ov_target and ov_target[1] and val and not val.startswith('{') and '.Array.size' not in ov_path:
                        ov_fields.append((ov_target[1], ov_target[0], re.sub(r'\.Array\.data\[\d+\]', '', ov_path), val.strip('"\''), ap))
                    # the same property path repeats in every PrefabInstance, so key by document too
                    if ov_path.endswith('.m_MethodName') and val:
                        pre = ov_path[:-len('.m_MethodName')]
                        ov_events.setdefault((doc_fid, pre), {})['method'] = (val, i)
                    elif ov_path.endswith('.m_TargetAssemblyTypeName') and val:
                        pre = ov_path[:-len('.m_TargetAssemblyTypeName')]
                        ov_events.setdefault((doc_fid, pre), {})['type'] = val.split(',')[0].strip()
                    elif val in keys:
                        for kind, target, tl, guess in classify(val):
                            db.execute('insert into strhit values(?,?,?,?,?,?,?,?)', (ap, i, ov_path, val, kind, target, tl, guess))
                        hit_docs.append((i, doc_fid, ov_target if doc_cls == '1001' else None))
                    continue
                for mr in RE_REF.finditer(val):
                    g = mr.group(2)
                    if g in guid2path and key not in ('m_Script', 'm_SourcePrefab'):
                        fld = ov_path if key == 'objectReference' and ov_path else key
                        db.execute('insert into ref values(?,?,?,?)', (ap, i, fld, guid2path[g]))
                if val and key not in SKIP_STR and not val.startswith(('{', '[')):
                    v = val.strip('"\'')
                    if v in keys:
                        for kind, target, tl, guess in classify(v):
                            db.execute('insert into strhit values(?,?,?,?,?,?,?,?)', (ap, i, key, v, kind, target, tl, guess))
                        hit_docs.append((i, doc_fid, None))

            def pi_label(pi):
                return pi_name.get(pi) or os.path.splitext(os.path.basename(pi_src.get(pi, '')))[0] or '?'

            def go_path(go):
                # GameObject path from the root, e.g. Root/Top/BtnAdventure; a nested prefab instance counts as one step
                names, seen = [], set()
                t = go_trans.get(go)
                if t is None and go in stripped_pi:
                    names.append(pi_label(stripped_pi[go]))
                    t = pi_parent.get(stripped_pi[go])
                while t and t != '0' and t not in seen and len(names) < 30:
                    seen.add(t)
                    if t in stripped_pi:
                        names.append(pi_label(stripped_pi[t]))
                        t = pi_parent.get(stripped_pi[t])
                    else:
                        names.append(go_name.get(trans_go.get(t, ''), '?'))
                        t = trans_parent.get(t)
                return '/'.join(reversed(names)) or go_name.get(go, '')

            def comp_path(fid):
                # a stripped component (m_GameObject 0) lives in a nested prefab instance: start from that instance
                go = comp_go.get(fid, '0')
                return go_path(fid if go == '0' else go)

            def pi_path(pi):
                t = pi_parent.get(pi)
                base = go_path(trans_go[t]) if t in trans_go else go_path(t) if t in stripped_pi else ''
                return (base + '/' if base else '') + pi_label(pi)

            comp_scripts_all[ap] = comp_script
            comp_paths = {fid: comp_path(fid) for fid in comp_go}
            comp_paths_all[ap] = comp_paths
            for line, fid, ovt in hit_docs:
                if ovt:  # override on a nested instance: finish the path inside the source prefab after all files are read
                    hit_pending.append((ap, line, pi_path(fid), ovt))
                elif fid in comp_paths:
                    db.execute('insert into strhit_go values(?,?,?)', (ap, line, comp_paths[fid]))
            for line, fid, sp in attaches:
                db.execute('insert into attach values(?,?,?,?)', (ap, line, comp_path(fid), sp))
            for c in events:
                typ = c['type'] or os.path.splitext(os.path.basename(comp_script.get(c['target'], '')))[0]
                db.execute('insert into uevent values(?,?,?,?,?,?,?,?)', (ap, c['line'], c['field'], typ, c['method'], c['mode'], c['arg'], comp_path(c['doc'])))
            for (pi, pre), d in ov_events.items():
                if 'method' in d:
                    db.execute('insert into uevent values(?,?,?,?,?,?,?,?)', (ap, d['method'][1], pre + ' (prefab override)', d.get('type', ''), d['method'][0], 0, '', pi_path(pi)))
print('yaml', n_yaml, round(time.time() - t0, 1))
for ap, line, base, (fid, src) in hit_pending:
    inner = comp_paths_all.get(src, {}).get(fid, '')
    rest = inner.split('/', 1)[1] if '/' in inner else ''  # drop the source prefab's root, the instance already names it
    db.execute('insert into strhit_go values(?,?,?)', (ap, line, base + ('/' + rest if rest else '')))
n_ov = 0
for src, fid, fld, v, ap in ov_fields:  # prefab-instance overrides count toward the source component's script
    sp = comp_scripts_all.get(src, {}).get(fid)
    if sp and fld.split('.')[0] not in MB_KEYS and declares(sp, fld.split('.')[0]):
        e = ser.setdefault((sp, fld), [0, set(), {}])
        e[0] += 1
        e[1].add(ap)
        e[2][v] = e[2].get(v, 0) + 1
        n_ov += 1
print('override fields', n_ov)
db.execute('create table ser_field(script text, field text, comps int, assets int, nvals int, top text)')
for (sp, fld), (n, assets, vals) in ser.items():
    top = sorted(vals.items(), key=lambda kv: -kv[1])[:5]
    db.execute('insert into ser_field values(?,?,?,?,?,?)', (sp, fld, n, len(assets), len(vals), json.dumps(top, ensure_ascii=False)))

db.executescript('''
create index i1 on attach(script); create index i2 on nest(src); create index i3 on nest(asset);
create index i4 on ref(target); create index i5 on uevent(method); create index i6 on uevent(type);
create index i7 on tbl_row(id); create index i8 on tbl_link(value); create index i9 on strhit(value);
create index i10 on strhit(target); create index i11 on cls(name); create index i12 on enum_member(member);
create index i13 on attach(asset); create index i14 on uevent(asset); create index i15 on ref(asset);
create index i19 on ser_field(script); create index i16 on method(name); create index i17 on anim_event(func); create index i18 on define_use(symbol);
''')
db.commit()
for t in ('asset', 'cls', 'attach', 'nest', 'ref', 'uevent', 'anim_event', 'tbl', 'tbl_col', 'tbl_link', 'const', 'strhit', 'const_use', 'define_use', 'ser_field'):
    print(t, db.execute(f'select count(*) from {t}').fetchone()[0])
print('done', round(time.time() - t0, 1))
