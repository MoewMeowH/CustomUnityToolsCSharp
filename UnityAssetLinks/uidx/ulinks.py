"""Short Unity asset-link summaries for a class or method, shared by inject.py and wrap.py."""
import json, os, sqlite3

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
                    line, go = self.q('select line, go from attach where script=? and asset=? order by line limit 1', sp, a)[0]
                    top.append(f'{os.path.basename(a)}:{line}' + (f' {go}' if go else '') + (f' 외 {n - 1}개' if n > 1 else '')
                               + (f'(←{nc}곳 중첩)' if nc else ''))
                parts.append(f'씬·프리팹 {len(rows)}곳에 컴포넌트로 부착({total}개): ' + ', '.join(top) + (' …' if len(rows) > 5 else ''))
            fields = []
            for fld, comps, assets, nvals, top_json in self.q('select field, comps, assets, nvals, top from ser_field where script=? order by nvals desc, assets desc', sp):
                vals = json.loads(top_json)
                if nvals == 1 and vals[0][0] in ('0', '[]', ''):
                    continue  # never set to anything but the default
                shown = ', '.join(f'{v}×{c}' if c > 1 else v for v, c in vals[:3])
                fields.append(f'{fld} {assets}개 에셋 {comps}곳 값 {nvals}종({shown}{" …" if nvals > 3 else ""})')
            if fields:
                parts.append('에셋에 저장된 필드 값: ' + '; '.join(fields[:4]))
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

    def code_summary(self, cls, meths=()):
        # type-resolved C# usages from other classes (Roslyn), grouped by file
        out = []
        rows = self.q('select path, line, kind, to_member from code_ref where to_cls=? and from_cls!=? order by path, line', cls, cls)
        if rows:
            files = {}
            for p, l, k, m in rows:
                files.setdefault(p, []).append((l, k, m))
            items = []
            for p, hits in sorted(files.items(), key=lambda kv: -len(kv[1]))[:8]:
                kinds = sorted({k for _, k, _ in hits})
                lines = sorted({l for l, _, _ in hits})
                items.append(f'{os.path.basename(p)}:' + ','.join(str(l) for l in lines[:4]) + (f' 외 {len(lines) - 4}줄' if len(lines) > 4 else '')
                             + f'({"/".join(kinds)})')
            out.append(f'코드 사용처 {len(rows)}곳 · {len(files)}파일: ' + ', '.join(items) + (' …' if len(files) > 8 else ''))
        writes = self.q("select distinct to_member, from_cls, path, line from code_ref where to_cls=? and from_cls!=? and kind in ('write','readwrite')", cls, cls)
        if writes:
            out.append('다른 클래스가 값을 바꾸는 멤버: ' + ', '.join(f'{m}←{c}({os.path.basename(p)}:{l})' for m, c, p, l in writes[:6]) + (' …' if len(writes) > 6 else ''))
        subs = self.q("select cls, kind, path, line from code_impl where base=? and member=''", cls)
        if subs:
            out.append('상속 · 구현: ' + ', '.join(f'{c}({os.path.basename(p)}:{l})' for c, k, p, l in subs[:8]) + (' …' if len(subs) > 8 else ''))
        for m in meths:
            callers = self.q("select from_cls, from_member, path, line from code_ref where to_cls=? and to_member=? and kind in ('call','ref')", cls, m)
            if callers:
                out.append(f'{m} 호출 {len(callers)}곳: ' + ', '.join(f'{c}.{fm}({os.path.basename(p)}:{l})' for c, fm, p, l in callers[:8]) + (' …' if len(callers) > 8 else ''))
            ov = self.q("select cls, path, line from code_impl where base=? and base_member=?", cls, m)
            if ov:
                out.append(f'{m} override · 구현: ' + ', '.join(f'{c}({os.path.basename(p)}:{l})' for c, p, l in ov[:6]))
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
