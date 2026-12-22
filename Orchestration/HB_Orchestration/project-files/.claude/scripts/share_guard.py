"""외부로 나가는 글의 비밀 값 · 개인 값 검사 — run_mode_guard(run_mode input)와 subagent_input_guard(web-searcher 위임 · SendMessage)가 불러 쓴다.
훅으로 등록하지 않는다 (입구가 없어 그대로 실행하면 통과한다).

- 패턴: push_guard의 BUILT_IN(가짜 값 표식은 봐주지 않음 — 밖으로 나가는 글) + push_guard.local.txt 개인 값 + share_guard.local.txt
  (프로젝트별, 같은 형식, 'allow:'는 사람이 넣은 예외) + 펼친 사용자 폴더 경로.
"""
import os
import re
import sys

sys.dont_write_bytecode = True  # 훅 폴더에 __pycache__를 남기지 않는다 (저장소에 섞이지 않게)
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # -I는 스크립트 폴더를 경로에 넣지 않는다
from push_guard import load_patterns, mask  # noqa: E402

LOCAL_FILE = os.path.join('.claude', 'share_guard.local.txt')
# 펼친 사용자 폴더 경로 (C:\Users\<이름> · /c/Users/<이름> · /home/<이름>) — 계정 이름이 드러난다. %LOCALAPPDATA% · ~ 같은 변수 꼴은 아니다
# WSL /mnt/c/Users/<이름> · UNC \\host\c$\Users\<이름>도 (/cross-review 2cb5d051ff)
USER_DIRS = re.compile(r'(?i)(?<![A-Za-z0-9])[A-Z]:[\\/]+Users[\\/]+[^\\/\s"\'`<>|]+|(?<![\w.~-])/(?:[a-z]/|mnt/[a-z]/)?(?:Users|home)/[^/\s"\'`]+'
                       r'|\\\\[^\\\s]+\\[A-Z]\$\\Users\\[^\\\s"\'`<>|]+')


def load_local(project_dir: str) -> tuple[list[re.Pattern], list[re.Pattern], str | None]:
    path = os.path.join(project_dir, LOCAL_FILE)
    pats: list[re.Pattern] = []
    allows: list[re.Pattern] = []
    if not os.path.isfile(path):
        return pats, allows, None
    for line in open(path, encoding='utf-8-sig'):
        line = line.strip()
        if not line or line.startswith('#'):
            continue
        if line.startswith('allow:'):
            allows.append(re.compile(line[len('allow:'):].strip()))
        else:
            pats.append(re.compile(line))
    return pats, allows, path


def outbound_hits(text: str, project_dir: str) -> list[str]:
    """외부 모델 · 웹 검색으로 나가는 글(run_mode input · web-searcher 위임 메시지)의 비밀 · 개인 값 · 프로젝트 패턴 · 펼친 사용자 폴더 경로.
    작업 경로(드라이브 경로) · 무시 폴더 언급은 받는다 (사용자 결정 2026-11-07 "비밀 값 + 사용자 폴더 경로")."""
    secret_pats, allows, _ = load_patterns(project_dir)
    local_pats, local_allows, _ = load_local(project_dir)
    allows += local_allows
    rules = [(p, '비밀 · 개인 값') for p in secret_pats] + [(p, '프로젝트 패턴') for p in local_pats] + [(USER_DIRS, '사용자 폴더 경로')]
    hits = []
    for no, line in enumerate(text.splitlines() or [''], 1):
        for pat, name in rules:
            for found in pat.finditer(line):
                token = re.match(r'\s*\S*', line[found.start():]).group(0).strip()
                if any(a.search(token) for a in allows):
                    continue
                hits.append(f'{no}줄 {name} ({mask(token)})')
    return hits
