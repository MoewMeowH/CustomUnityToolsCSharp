"""How many generic type-argument uses (Foo<Bar>) does CodeGraph leave unlinked to class Bar?"""
import re, sqlite3, sys
sys.stdout.reconfigure(encoding='utf-8')
cg = sqlite3.connect(sys.argv[1])
classes = {r[0]: r[1] for r in cg.execute("select name, id from nodes where kind in ('class','struct','interface')")}
# incoming non-contains edges per class
incoming = {}
for (t,) in cg.execute("select target from edges where kind != 'contains'"):
    incoming[t] = incoming.get(t, 0) + 1
gen = {}
for name, fp, line, status in cg.execute('select reference_name, file_path, line, status from unresolved_refs'):
    for arg in re.findall(r'<\s*([A-Za-z_]\w*)\s*>', name):
        if arg in classes:
            gen.setdefault(arg, set()).add((fp, line, status))
total = sum(len(v) for v in gen.values())
zero = [c for c in gen if incoming.get(classes[c], 0) == 0]
print('unresolved refs with a project class as generic arg:', total, 'distinct classes:', len(gen))
print('of those classes, with NO other incoming edge (look unused to CodeGraph):', len(zero))
print('status:', {s: sum(1 for v in gen.values() for x in v if x[2] == s) for s in {x[2] for v in gen.values() for x in v}})
for c in sorted(gen, key=lambda c: -len(gen[c]))[:12]:
    print(f'  {c}: generic uses {len(gen[c])}, other incoming edges {incoming.get(classes[c], 0)}')
