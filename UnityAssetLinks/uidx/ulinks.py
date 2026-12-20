"""Short Unity asset-link summaries for a class or method, shared by inject.py and wrap.py."""
import os, sqlite3

LIMIT_NOTE = '(직렬화된 씬·프리팹·CSV 기준. 런타임 AddComponent · 코드에서 넘기는 경로 · 리플렉션은 포함 안 됨)'


class Links:
    def __init__(self, db_path):
        self.db = sqlite3.connect(f'file:{db_path}?mode=ro', uri=True, check_same_thread=False)

    def q(self, sql, *a):
        return self.db.execute(sql, a).fetchall()

    def script_path(self, cls):
        rows = self.q('select path from asset where path like ?', f'%/{cls}.cs')
        return [r[0] for r in rows if os.path.basename(r[0]) == cls + '.cs']

    def class_summary(self, cls):
        parts = []
        for sp in self.script_path(cls):
            rows = self.q('select asset, count(*) from attach where script=? group by asset', sp)
            if rows:
                total = sum(r[1] for r in rows)
                ranked = sorted(rows, key=lambda r: -self.nest_count(r[0]))
                top = []
                for a, n in ranked[:5]:
                    nc = self.nest_count(a)
                    top.append(os.path.basename(a) + (f'(←{nc}곳 중첩)' if nc else ''))
                parts.append(f'씬·프리팹 {len(rows)}곳에 컴포넌트로 부착({total}개): ' + ', '.join(top) + (' …' if len(rows) > 5 else ''))
        ev = self.q('select method, count(*), group_concat(distinct asset) from uevent where type=? group by method order by 2 desc', cls)
        if ev:
            items = []
            for m, n, assets in ev[:6]:
                al = sorted({os.path.basename(x) for x in assets.split(',')})
                items.append(f'{m} {n}곳({", ".join(al[:3])}{" …" if len(al) > 3 else ""})')
            parts.append('OnClick/UnityEvent가 부르는 메서드: ' + '; '.join(items))
        tl = self.q("select tbl, col, count(*) from tbl_link where kind='class' and value=? group by tbl, col", cls)
        if tl:
            parts.append('테이블에서 이 클래스 이름 사용: ' + ', '.join(f'{t}.{c} {n}행' for t, c, n in tl))
        tb = self.q('select csv, rows from tbl where name=?', cls)
        if tb:
            parts.append(f'테이블 데이터: {tb[0][0]} ({tb[0][1]}행)')
        return parts

    def method_summary(self, cls, meth):
        ev = self.q('select asset, line, go, mode, arg from uevent where type=? and method=?', cls, meth)
        an = self.q('select asset, line from anim_event where func=?', meth)
        out = []
        if ev:
            out.append(f'OnClick/UnityEvent 바인딩 {len(ev)}곳: ' + ', '.join(
                f'{os.path.basename(a)}:{l} {g or "?"}' + (f'({"true" if x == "1" else "false" if x == "0" else x})' if m == 6 else '')
                for a, l, g, m, x in ev[:6]) + (' …' if len(ev) > 6 else ''))
        if an:
            out.append(f'같은 이름 애니메이션 이벤트 {len(an)}곳: ' + ', '.join(f'{os.path.basename(a)}:{l}' for a, l in an[:4]))
        return out

    def nest_count(self, path):
        return self.q('select count(distinct asset) from nest where src=?', path)[0][0]

    def linked_classes(self):
        names = set()
        for (s,) in self.q('select distinct script from attach'):
            names.add(os.path.splitext(os.path.basename(s))[0])
        names.update(r[0] for r in self.q('select distinct type from uevent'))
        names.update(r[0] for r in self.q("select distinct value from tbl_link where kind='class'"))
        names.update(r[0] for r in self.q('select name from tbl'))
        return names
