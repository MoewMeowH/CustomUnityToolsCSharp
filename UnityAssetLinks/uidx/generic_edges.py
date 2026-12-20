"""Resolve CodeGraph's failed refs whose generic type argument is a project class (OpenUI<Foo>, GetDataBase<FooUIData>)
into 'references' edges from the calling function to that class. usage: python -I generic_edges.py <codegraph.db>"""
import re, sqlite3, sys
sys.stdout.reconfigure(encoding='utf-8')
cg = sqlite3.connect(sys.argv[1])
classes = {}
for name, nid in cg.execute("select name, id from nodes where kind in ('class','struct','interface')"):
    classes.setdefault(name, []).append(nid)
added = skipped = 0
for src, ref, line, col in cg.execute("select from_node_id, reference_name, line, col from unresolved_refs where status='failed'").fetchall():
    for arg in set(re.findall(r'<\s*([A-Za-z_]\w*)\s*>', ref)):
        ids = classes.get(arg)
        if not ids or len(ids) > 1:  # unknown or ambiguous name: leave it
            skipped += 1
            continue
        cg.execute("insert or ignore into edges(source, target, kind, metadata, line, col, provenance) values(?,?,?,?,?,?,?)",
                   (src, ids[0], 'references', '{"via":"generic-arg"}', line, col, 'unity-links'))
        added += 1
cg.commit()
print('added', added, 'skipped', skipped)
