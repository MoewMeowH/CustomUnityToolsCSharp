"""A: write Unity asset-link summaries into CodeGraph node docstrings. usage: python -I inject.py <links.db> <codegraph.db>"""
import os, sqlite3, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from ulinks import Links, LIMIT_NOTE
sys.stdout.reconfigure(encoding='utf-8')
L = Links(sys.argv[1])
cg = sqlite3.connect(sys.argv[2])
linked = L.linked_classes()
n_cls = n_meth = 0
for nid, name, fp, doc in cg.execute("select id, name, file_path, docstring from nodes where kind in ('class','struct')").fetchall():
    if name not in linked:
        continue
    parts = L.class_summary(name)
    if not parts:
        continue
    text = '[Unity 에셋 연결] ' + ' / '.join(parts) + ' ' + LIMIT_NOTE
    cg.execute('update nodes set docstring=? where id=?', (((doc + '\n') if doc else '') + text, nid))
    n_cls += 1
for nid, qn, doc in cg.execute("select id, qualified_name, docstring from nodes where kind='method'").fetchall():
    if '::' not in qn:
        continue
    cls, meth = qn.rsplit('::', 1)
    cls = cls.split('::')[-1]
    parts = L.method_summary(cls, meth)
    if not parts:
        continue
    text = '[Unity 에셋 연결] ' + ' / '.join(parts)
    cg.execute('update nodes set docstring=? where id=?', (((doc + '\n') if doc else '') + text, nid))
    n_meth += 1
cg.execute("insert into nodes_fts(nodes_fts) values('rebuild')")
cg.commit()
print('classes', n_cls, 'methods', n_meth)
