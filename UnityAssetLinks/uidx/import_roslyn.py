"""Load RefExtract TSV output into links.db. usage: python -I import_roslyn.py <refout dir> <links.db>"""
import os, sqlite3, sys

src, dbp = sys.argv[1], sys.argv[2]
db = sqlite3.connect(dbp)
db.executescript('''
drop table if exists code_ref; drop table if exists code_impl; drop table if exists ser_decl;
create table code_ref(from_cls text, from_member text, to_cls text, to_member text, kind text, path text, line int);
create table code_impl(cls text, member text, base text, base_member text, kind text, path text, line int);
create table ser_decl(cls text, field text, type text, how text, path text, line int);
''')
for name, cols in (('code_ref', 7), ('code_impl', 7), ('ser_decl', 6)):
    with open(os.path.join(src, name + '.tsv'), encoding='utf-8') as fh:
        rows = [ln.rstrip('\n').split('\t') for ln in fh if ln.strip()]
    db.executemany(f'insert into {name} values({",".join("?" * cols)})', [r for r in rows if len(r) == cols])
    print(name, len(rows))
db.executescript('''
create index c1 on code_ref(to_cls, to_member); create index c2 on code_impl(base); create index c3 on ser_decl(cls);
''')
db.commit()
