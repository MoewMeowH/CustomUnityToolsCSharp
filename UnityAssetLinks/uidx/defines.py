"""Print the Android scripting define symbols from links.db (falls back to the first platform). usage: python -I defines.py <links.db>"""
import sqlite3, sys
db = sqlite3.connect(sys.argv[1])
rows = db.execute('select platform, symbols from define_set').fetchall()
pick = [s for p, s in rows if p.lower() == 'android'] or [s for p, s in rows]
print(pick[0] if pick else '')
