"""Compare incoming references per class: CodeGraph edges vs Roslyn code_ref (distinct referencing files and places)."""
import sqlite3, sys
sys.stdout.reconfigure(encoding='utf-8')
cg = sqlite3.connect(f'file:{sys.argv[1]}?mode=ro', uri=True)
ln = sqlite3.connect(f'file:{sys.argv[2]}?mode=ro', uri=True)
ecols = [r[1] for r in cg.execute('pragma table_info(edges)')]
print('edges cols', ecols)
src_col = 'source' if 'source' in ecols else ecols[1]
dst_col = 'target' if 'target' in ecols else ecols[2]
for cls in sys.argv[3:]:
    ids = [r[0] for r in cg.execute("select id from nodes where name=? and kind in ('class','struct','interface')", (cls,))]
    if not ids:
        print(cls, 'not in codegraph')
        continue
    cid = ids[0]
    members = [r[0] for r in cg.execute("select target from edges where source=? and kind='contains'", (cid,))]
    targets = [cid] + members
    q = f"select distinct n.file_path, e.line from edges e join nodes n on n.id=e.{src_col} where e.{dst_col} in ({','.join('?' * len(targets))}) and e.kind!='contains'"
    cg_rows = cg.execute(q, targets).fetchall()
    cg_files = {r[0] for r in cg_rows}
    rs = ln.execute("select distinct path, line, kind from code_ref where to_cls=? and from_cls!=?", (cls, cls)).fetchall()
    rf = {r[0] for r in rs}
    kinds = {}
    for _, _, k in rs:
        kinds[k] = kinds.get(k, 0) + 1
    print(f'{cls}: codegraph {len(cg_rows)} places / {len(cg_files)} files  |  roslyn {len(rs)} places / {len(rf)} files  |  files only roslyn {len(rf - cg_files)}  kinds {kinds}')
