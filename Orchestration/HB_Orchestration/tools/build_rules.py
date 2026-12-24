"""공통 규칙 원본 project-files/RULES.src.md 하나에서 CLAUDE.md(Claude 지휘자)와 AGENTS.md(Codex 지휘자)를 만든다.

사용: python -I tools/build_rules.py          두 파일을 다시 만든다
      python -I tools/build_rules.py --check  쓰지 않고 원본과 같은지만 본다 (다르면 exit 1 — 커밋 시험이 부른다)

원본의 표시 (줄 하나를 통째로 쓴다. 표시 밖의 글은 두 파일에 똑같이 들어간다):
  <!-- claude --> … <!-- /claude -->  CLAUDE.md에만
  <!-- codex --> … <!-- /codex -->    AGENTS.md에만
"""
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
FOLDER = os.path.join(HERE, '..', 'project-files')
SOURCE = 'RULES.src.md'
TARGETS = {'claude': 'CLAUDE.md', 'codex': 'AGENTS.md'}
NOTICE = f'<!-- HB_Orchestration의 project-files/{SOURCE}에서 만든 파일 — 직접 고치지 않는다 (tools/build_rules.py) -->\n'
MARK = re.compile(r'<!-- (/?)(claude|codex) -->')


def build(text: str) -> dict[str, str]:
    """원본 글 → {claude: CLAUDE.md 글, codex: AGENTS.md 글}. 표시가 틀리면 ValueError."""
    out: dict[str, list[str]] = {who: [] for who in TARGETS}
    only = None
    for no, line in enumerate(text.splitlines(), 1):
        mark = MARK.fullmatch(line)
        if mark is None:
            if '<!--' in line:
                raise ValueError(f'{no}줄: 모르는 표시 — {line.strip()}')
            for who in out:
                if only in (None, who):
                    out[who].append(line)
        elif mark[1]:
            if only != mark[2]:
                raise ValueError(f'{no}줄: 열지 않은 {mark[2]} 표시를 닫았다')
            only = None
        else:
            if only:
                raise ValueError(f'{no}줄: {only} 표시를 닫지 않고 {mark[2]}를 열었다')
            only = mark[2]
    if only:
        raise ValueError(f'{only} 표시를 닫지 않았다')
    return {who: NOTICE + re.sub(r'\n{3,}', '\n\n', '\n'.join(lines).strip('\n')) + '\n' for who, lines in out.items()}


def main(argv: list[str], folder: str = FOLDER) -> int:
    check = argv == ['--check']
    if argv and not check:
        print(__doc__)
        return 2
    with open(os.path.join(folder, SOURCE), encoding='utf-8') as f:
        try:
            built = build(f.read())
        except ValueError as e:
            print(f'[실패] {SOURCE} {e}')
            return 1
    stale = []
    for who, name in TARGETS.items():
        path = os.path.join(folder, name)
        if check:
            with open(path, encoding='utf-8') as f:
                if f.read() != built[who]:
                    stale.append(name)
        else:
            with open(path, 'w', encoding='utf-8', newline='\n') as f:
                f.write(built[who])
            print(f'만듦: {name} ({len(built[who]):,}자)')
    if stale:
        print(f'[실패] {" · ".join(stale)}가 {SOURCE}와 다르다 — {SOURCE}를 고치고 python -I tools/build_rules.py로 다시 만든다')
        return 1
    if check:
        print('원본과 같음')
    return 0


if __name__ == '__main__':
    sys.stdout.reconfigure(encoding='utf-8')
    sys.exit(main(sys.argv[1:]))
