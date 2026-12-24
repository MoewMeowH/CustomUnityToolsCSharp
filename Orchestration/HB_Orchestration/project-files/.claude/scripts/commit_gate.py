"""PostToolUse · PostToolUseFailure 훅 H14 (Bash · PowerShell, asyncRewake): 방금 만든 커밋의 시험을 뒤에서 돌리고, 실패했을 때만 지휘자에게 알린다. 커밋은 기다리지 않는다.

- 대상: 명령에 git … commit이 있고 그 저장소의 HEAD가 방금 만들어진 커밋일 때 (hook_common.committed_head). 그 커밋에
  commit-gate.json이 없으면 아무것도 안 한다. 커밋 뒤 같은 명령의 다른 조각이 실패하면 PostToolUseFailure만 온다 (실측 2026-12-24 claude 2.1.355).
- commit-gate.json: {"suites": [{"name", "paths": [저장소 루트 기준 접두어…], "run": [[명령, 인자…], …]}]}.
  커밋이 바꾼 파일 중 하나라도 paths로 시작하면 그 스위트의 run을 차례로 돌린다.
- 시험은 커밋의 내용을 임시 폴더에 꺼낸 사본에서 돈다 (커밋된 바이트 그대로 — 여러 세션이 같이 쓰는 작업 트리와 섞이지 않는다).
- 시험은 중간 프로세스를 거쳐 떼어 놓은 실행기(--run)가 돌린다: 방이 닫히며 Claude가 트리째 끝나도 끝까지 돈다 (실측 2026-12-24 claude 2.1.355).
  이 PC에서 한 번에 하나만 돈다. 기다리는 사이 같은 작업 폴더에서 커밋이 이어지면 앞 커밋은 건너뛰고 그 스위트를 뒤 커밋이 이어받는다.
- 같은 내용은 다시 돌리지 않는다: 커밋의 트리 id + 스위트 설정이 같고 지난번에 통과했으면 건너뛴다.
- 결과: 상태 폴더 commit_gate/<커밋>.json. 실패는 세 길로 알린다.
  - 이 훅이 기다렸다가 exit 2 — asyncRewake라 답이 끝난 뒤에도 Claude가 새 턴을 시작한다.
  - 방이 먼저 닫혔거나 시험이 끊겼으면 다음 턴 끝에 Stop 훅(stop_check)이 undelivered로 알린다.
  - git push 때 push_guard가 push_problem으로 한 번 멈춘다. 이 훅이 못 본 커밋(병합 · 다른 곳에서 한 커밋)도 여기서 드러난다.
- HB_Chat 방은 턴이 끝나면 곧 닫힌다. 이 훅이 기다리고 있으면 닫기가 늦어져 강제로 끝내게 되므로, Stop 훅이 end_turn으로 남긴 표시를 보고 먼저 끝난다.
- 알림일 뿐이다: 실패해도(설정 깨짐 · git 오류) 조용히 끝나고 hook_warnings.jsonl에 남긴다.

입력: stdin JSON {"hook_event_name": "PostToolUse"|"PostToolUseFailure", "session_id", "tool_name": "Bash"|"PowerShell", "tool_input": {"command"}, "cwd"}.
"""
import hashlib
import json
import mmap
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time

sys.dont_write_bytecode = True  # 훅 폴더에 __pycache__를 남기지 않는다 (저장소에 섞이지 않게)
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # -I는 스크립트 폴더를 경로에 넣지 않는다
from hook_common import add_pending, committed_head, log_warning, read_input, session_file, state_dir, take_pending  # noqa: E402

CONFIG = 'commit-gate.json'
EVENTS = ('PostToolUse', 'PostToolUseFailure')
NOTE = 'gate.jsonl'   # 이 세션이 시험을 띄운 커밋 (session_file)
RECENT_SECONDS = 600   # 이 안에 만들어진 HEAD만 '방금 커밋' — 커밋 뒤 다른 명령이 길게 이어진 호출까지
SUITE_TIMEOUT = 600
WAIT_SECONDS = 1700    # 훅이 결과를 기다리는 시간 (등록한 timeout 1800보다 짧게)
DEAD_SECONDS = 15      # 이만큼 소식이 없고 도는 실행기도 없으면 끊긴 시험이다
DELIVER_SECONDS = 20   # 방금 끝난 실패는 이 훅이 전하는 중일 수 있다
KEEP_RESULTS = 200
KEEP_PASSED = 200
TAIL_LINES = 12
DETACH = 0x00000200 | 0x08000000 if os.name == 'nt' else 0  # CREATE_NEW_PROCESS_GROUP | CREATE_NO_WINDOW


# ── 결과 파일 ──
def results_dir() -> str:
    return os.path.join(state_dir(), 'commit_gate')


def retry(action):
    """Windows: 다른 프로세스가 같은 파일을 읽거나 바꿔 놓는 순간에는 거절된다 — 잠깐 뒤 다시 한다."""
    for _ in range(40):
        try:
            return action()
        except PermissionError:
            time.sleep(0.05)
    return action()


def load(commit: str) -> dict | None:
    def read():
        with open(os.path.join(results_dir(), f'{commit}.json'), encoding='utf-8') as f:
            return json.load(f)
    try:
        data = retry(read)
        return data if isinstance(data, dict) else None
    except (FileNotFoundError, ValueError):
        return None


def save(result: dict) -> None:
    result['updated'] = time.time()
    write_json(os.path.join(results_dir(), f"{result['commit']}.json"), result)


def write_json(path: str, data) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = f'{path}.{os.getpid()}.tmp'
    with open(tmp, 'w', encoding='utf-8') as f:
        json.dump(data, f, ensure_ascii=False)
    retry(lambda: os.replace(tmp, path))


def all_results() -> list[dict]:
    try:
        names = [n for n in os.listdir(results_dir()) if re.fullmatch(r'[0-9a-f]{40,64}\.json', n)]
    except OSError:
        return []
    return [r for n in names if (r := load(n[:-5])) is not None]


def prune() -> None:
    """오래된 결과를 지운다. 다른 프로세스가 읽는 중인 것은 다음에 지운다."""
    files = [os.path.join(results_dir(), n) for n in os.listdir(results_dir()) if re.fullmatch(r'[0-9a-f]{40,64}\.json', n)]
    for old in sorted(files, key=os.path.getmtime)[:-KEEP_RESULTS]:
        try:
            os.remove(old)
        except PermissionError:
            pass


class RunLock:
    """이 PC에서 시험 하나만 — 프로세스가 죽으면 OS가 푼다."""

    def __init__(self):
        os.makedirs(results_dir(), exist_ok=True)
        self.file = open(os.path.join(results_dir(), 'run.lock'), 'a+b')

    def take(self, wait: bool) -> bool:
        while True:
            try:
                if os.name == 'nt':
                    import msvcrt
                    self.file.seek(0)
                    msvcrt.locking(self.file.fileno(), msvcrt.LK_NBLCK, 1)
                else:
                    import fcntl
                    fcntl.flock(self.file, fcntl.LOCK_EX | fcntl.LOCK_NB)
                return True
            except OSError:
                if not wait:
                    return False
                time.sleep(0.5)

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.file.close()


def cut_off(result: dict) -> bool:
    """끝나지 않은 채 도는 실행기도 없는가 (앱 · PC를 끔)."""
    if result.get('state') not in ('waiting', 'running') or time.time() - result.get('updated', 0) < DEAD_SECONDS:
        return False
    for _ in range(3):  # 앞 시험이 막 끝났으면 차례를 기다리던 실행기(0.5초마다 봄)가 곧 잡는다
        with RunLock() as lock:
            if not lock.take(wait=False):
                return False
        time.sleep(0.4)
    return (load(result['commit']) or {}).get('updated') == result['updated']


# ── 커밋 · 스위트 ──
def git(repo: str, *args: str, env: dict | None = None) -> str:
    r = subprocess.run(['git', '-C', repo, '-c', 'core.quotepath=off', *args], capture_output=True, timeout=120, env=env)
    if r.returncode != 0:
        raise RuntimeError(f"git {' '.join(args[:3])}: {r.stderr.decode('utf-8', 'replace').strip()[:200]}")
    return r.stdout.decode('utf-8', 'replace')


def snapshot(top: str, commit: str, work: str) -> str:
    """커밋의 내용을 work/snap에 꺼낸다 (임시 인덱스로 — 저장소의 인덱스는 건드리지 않는다)."""
    env = dict(os.environ, GIT_INDEX_FILE=os.path.join(work, 'index'))
    snap = os.path.join(work, 'snap')
    git(top, 'read-tree', commit, env=env)
    git(top, '-c', 'core.autocrlf=false', 'checkout-index', '-a', f'--prefix={snap.replace(os.sep, "/")}/', env=env)
    return snap


def run_suite(commands: list[list[str]], root: str) -> tuple[bool, str]:
    """(통과, 실패면 마지막 줄들). 출력은 파일로 받는다 — 파이프면 시험이 남긴 프로세스(빌드 서버 등)가 놓을 때까지 끝나지 않는다."""
    for cmd in commands:
        with tempfile.TemporaryFile() as out:
            try:
                p = subprocess.Popen(cmd, cwd=root, stdin=subprocess.DEVNULL, stdout=out, stderr=subprocess.STDOUT, start_new_session=os.name != 'nt')
            except OSError as ex:
                return False, f"{' '.join(cmd)}: 실행 못 함 ({ex})"
            try:
                code = p.wait(SUITE_TIMEOUT)
            except subprocess.TimeoutExpired:
                kill_tree(p)
                return False, f"{' '.join(cmd)}: {SUITE_TIMEOUT}초 넘음"
            if code != 0:
                out.seek(0)
                lines = [l for l in out.read().decode('utf-8', 'replace').splitlines() if l.strip()]
                pick = [l for l in lines if re.search(r'FAIL|실패|error|Error|오류|Assert', l)] or lines
                return False, f"{' '.join(cmd)} → exit {code}\n" + '\n'.join(pick[-TAIL_LINES:])
    return True, ''


def kill_tree(p: subprocess.Popen) -> None:
    if os.name == 'nt':
        subprocess.run(['taskkill', '/F', '/T', '/PID', str(p.pid)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    else:
        import signal
        os.killpg(p.pid, signal.SIGKILL)
    p.wait()


def load_suites(top: str, commit: str) -> dict[str, dict]:
    """그 커밋의 commit-gate.json — 스위트 이름 → 설정. 파일이 없으면 빈 것. 작업 트리 것은 보지 않는다 (시험은 커밋의 사본에서 돈다)."""
    if not git(top, 'ls-tree', '--full-tree', commit, CONFIG):
        return {}
    return {s['name']: s for s in json.loads(git(top, 'show', f'{commit}:{CONFIG}').removeprefix('\ufeff')).get('suites') or []}


def touches(suite: dict, files: list[str]) -> bool:
    return any(f.startswith(tuple(suite.get('paths') or ())) for f in files)


def passed_path() -> str:
    return os.path.join(state_dir(), 'commit_gate_passed.json')


def load_passed() -> list[str]:
    try:
        with open(passed_path(), encoding='utf-8') as f:
            data = json.load(f)
        return data if isinstance(data, list) else []
    except (OSError, ValueError):
        return []


# ── 훅 ──
def start(data: dict) -> str | None:
    """방금 만든 커밋이 시험 대상이면 결과 파일을 만들고 실행기를 띄운 뒤 커밋 id를 돌려준다."""
    found = committed_head(data, RECENT_SECONDS)
    if found is None:
        return None
    top, commit = found
    suites = load_suites(top, commit)
    if not suites or load(commit) is not None:
        return None
    files = git(top, 'log', '-1', '--format=', '--name-only', '--no-renames', '--diff-merges=first-parent', commit).splitlines()
    picked = {n for n, s in suites.items() if touches(s, files)}
    here = os.path.normcase(top)
    for old in all_results():  # 같은 작업 폴더에서 아직 시작 못 했거나 끊긴 시험은 이 커밋이 이어받는다
        if os.path.normcase(old.get('top') or '') == here and (old.get('state') in ('waiting', 'cut') or cut_off(old)):
            picked |= {n for n, s in old['suites'].items() if s['state'] != 'passed' and n in suites}
            old['state'] = 'dropped'
            save(old)
    tree = git(top, 'rev-parse', f'{commit}^{{tree}}').strip()
    passed = load_passed()
    todo = {}
    for n in suites:
        key = hashlib.sha256((tree + '|' + json.dumps(suites[n], sort_keys=True)).encode('utf-8')).hexdigest()[:24]
        if n in picked:
            todo[n] = {'state': 'passed' if key in passed else 'waiting', 'key': key, 'run': suites[n].get('run') or [], 'detail': ''}
    if not todo:
        return None
    waiting = any(s['state'] == 'waiting' for s in todo.values())
    save({'commit': commit, 'top': top, 'session': data.get('session_id') or '', 'state': 'waiting' if waiting else 'passed', 'suites': todo})
    if not waiting:
        return None
    add_pending(data.get('session_id') or '', commit, NOTE)
    subprocess.run([sys.executable, '-I', os.path.abspath(__file__), '--launch', commit], **quiet())
    return commit


def quiet() -> dict:
    return dict(stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, close_fds=True, creationflags=DETACH,
                start_new_session=os.name != 'nt')


def run(commit: str) -> None:
    """실행기: 차례를 기다렸다가 커밋의 스위트를 돌리고 결과를 남긴다."""
    with RunLock() as lock:
        lock.take(wait=True)
        result = load(commit)
        if result is None or result['state'] != 'waiting':
            return  # 기다리는 사이 뒤 커밋이 이어받음
        result['state'], began = 'running', time.time()
        save(result)
        work = tempfile.mkdtemp(prefix='hb-commit-gate-')
        try:
            snap = snapshot(result['top'], commit, work)
            for suite in result['suites'].values():
                if suite['state'] != 'waiting':
                    continue
                good, suite['detail'] = run_suite(suite['run'], snap)
                suite['state'] = 'passed' if good else 'failed'
                save(result)
        except Exception as ex:
            for suite in result['suites'].values():
                if suite['state'] == 'waiting':
                    suite['state'], suite['detail'] = 'failed', f'시험을 돌리지 못함 ({type(ex).__name__}: {ex})'
        finally:
            shutil.rmtree(work, ignore_errors=True)
        result['seconds'] = round(time.time() - began)
        result['state'] = 'failed' if any(s['state'] == 'failed' for s in result['suites'].values()) else 'passed'
        write_json(passed_path(), (load_passed() + [s['key'] for s in result['suites'].values() if s['state'] == 'passed'])[-KEEP_PASSED:])
        save(result)
        if result['state'] == 'failed':
            log_warning('H14', 'commit-gate-fail', report(result))
        prune()


def mark(commit: str) -> str:
    return f'commit-gate:{commit[:10]}'


def report(result: dict) -> str:
    bad = [f"{n}: {s['detail']}" for n, s in result['suites'].items() if s['state'] == 'failed']
    good = [n for n, s in result['suites'].items() if s['state'] == 'passed']
    return (f"[H14 커밋 시험 실패 {mark(result['commit'])}] {result.get('seconds', 0)}초 — " + ' / '.join(bad)
            + (f" · 통과: {', '.join(good)}" if good else '')
            + ' — 고친 뒤 새로 커밋한다. 이 커밋과 무관한 실패면 사용자에게 알린다.')


def turn_path(session: str) -> str:
    return session_file(session, 'turn_end')


def end_turn(session: str) -> None:
    """HB_Chat 방의 턴이 끝났다는 표시 — 기다리는 훅과 아직 시작하는 중인 훅이 방 닫기를 붙잡지 않게 (stop_check가 undelivered 뒤에 부른다)."""
    os.makedirs(os.path.dirname(turn_path(session)), exist_ok=True)
    with open(turn_path(session), 'w', encoding='utf-8'):
        pass


def turn_ended(session: str, since: float) -> bool:
    try:
        return os.path.getmtime(turn_path(session)) >= since - 0.001  # 같은 순간이면 반올림으로 조금 이르게 읽힌다
    except OSError:
        return False


def wait(commit: str, session: str, began: float) -> int:
    """결과를 기다린다 (began: 훅이 시작한 시각). 실패면 stderr에 알리고 2, 그 밖은 0 (끊긴 시험은 다음 턴 끝에 undelivered가 알린다)."""
    while time.time() - began < WAIT_SECONDS:
        time.sleep(1)
        result = load(commit)
        if result is None or result['state'] in ('passed', 'dropped') or turn_ended(session, began) or cut_off(result):
            return 0
        if result['state'] == 'failed':
            print(report(result), file=sys.stderr)
            return 2
    return 0


# ── 다른 훅이 쓰는 것 ──
def undelivered(session: str, transcript: str) -> list[str]:
    """이 세션이 만든 커밋의 시험 가운데 지휘자가 아직 못 본 실패 · 끊긴 시험의 알림 글 (Stop 훅이 부른다). 한 번 꺼낸 것은 다시 내지 않는다."""
    out, keep = [], take_pending(session, NOTE)
    try:
        for commit in keep[:]:
            result = load(commit)
            if result is not None and result['state'] == 'failed':
                if time.time() - result['updated'] < DELIVER_SECONDS:
                    continue
                if not seen(transcript, mark(commit)):
                    out.append(report(result))
            elif result is not None and result['state'] in ('waiting', 'running'):
                if not cut_off(result):
                    continue
                result['state'] = 'cut'
                save(result)
                out.append(f"[H14] 커밋 {commit[:10]}의 시험이 끝나지 못했다 (앱이나 PC가 꺼짐): {', '.join(result['suites'])} — "
                           '다음 커밋이 이어받아 돌린다. 더 커밋하지 않고 끝낼 거면 직접 돌린다.')
            keep.remove(commit)
    finally:  # 아직 볼 것은 되돌려 놓는다
        for commit in keep:
            add_pending(session, commit, NOTE)
    return out


def seen(transcript: str, text: str) -> bool:
    """세션 기록에 그 글이 있는가 — 훅이 이미 지휘자에게 전했다."""
    try:
        with open(transcript, 'rb') as f, mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_READ) as m:
            return m.find(text.encode('utf-8')) >= 0
    except (OSError, ValueError):
        return False


def push_problem(top: str, rng: list[str], session: str) -> str | None:
    """올릴 커밋(git log 범위)에서 스위트마다 가장 새 결과를 보고, 실패 · 끝나지 않음 · 기록 없음이 있으면 알릴 글.
    같은 세션이 같은 상태로 다시 부르면 None."""
    log = git(top, 'log', '--format=%x00%H', '--name-only', '--no-renames', '--diff-merges=first-parent', *rng)
    entries = [[l for l in entry.split('\n') if l] for entry in log.split('\0')[1:]]  # 새 커밋부터
    if not entries:
        return None
    suites = load_suites(top, entries[0][0])
    latest: dict[str, tuple[str, str, str]] = {}
    for commit, *files in entries:
        if (result := load(commit)) is not None:
            stopped = result['state'] == 'cut' or cut_off(result)
            for name, suite in result['suites'].items():
                if result['state'] == 'dropped' and suite['state'] != 'passed':
                    continue  # 뒤 커밋이 이어받았다
                state = 'cut' if stopped and suite['state'] == 'waiting' else suite['state']
                latest.setdefault(name, (commit, state, suite['detail']))
        for name, suite in suites.items():
            if touches(suite, files):
                latest.setdefault(name, (commit, 'none', ''))
    bad = {n: v for n, v in latest.items() if v[1] != 'passed'}
    if not bad:
        return None
    path = os.path.join(results_dir(), 'push_asked.json')
    key = hashlib.sha256(json.dumps([session, entries[0][0], sorted((n, c, s) for n, (c, s, _) in bad.items())]).encode('utf-8')).hexdigest()[:24]
    try:
        with open(path, encoding='utf-8') as f:
            asked = json.load(f)
    except (OSError, ValueError):
        asked = []
    if key in asked:
        return None
    write_json(path, (asked + [key])[-KEEP_RESULTS:])
    label = {'failed': '실패', 'waiting': '아직 도는 중', 'cut': '끝나지 못함', 'none': '시험 기록 없음'}
    lines = [f'{n} ({c[:10]}): {label[s]}' + (f' — {d}' if s == 'failed' else '') for n, (c, s, d) in bad.items()]
    return ('올릴 커밋의 시험이 통과로 끝나지 않았다: ' + ' / '.join(lines)
            + ' — 도는 중이면 끝난 뒤 다시 부른다. 기록 없음(병합 · 다른 곳에서 한 커밋)이면 그 스위트를 직접 돌려 보고 다시 부른다. 실패 · 끝나지 못함이면 고치거나, 사용자에게 알리고 그래도 올리라는 답을 받은 뒤 같은 명령을 다시 부른다 (다시 부르면 지나간다).')


def main() -> int:
    args = sys.argv[1:]
    if args[:1] == ['--launch']:
        subprocess.Popen([sys.executable, '-I', os.path.abspath(__file__), '--run', args[1]], **quiet())
        return 0
    if args[:1] == ['--run']:
        run(args[1])
        return 0
    try:
        sys.stderr.reconfigure(encoding='utf-8')
        data, began = read_input(), time.time()
        if data.get('hook_event_name') not in EVENTS:
            return 0
        commit = start(data)
        return wait(commit, data.get('session_id') or '', began) if commit else 0
    except Exception as ex:  # 알림일 뿐이다
        log_warning('H14', 'commit-gate-error', f'{type(ex).__name__}: {ex}')
        return 0


if __name__ == '__main__':
    sys.exit(main())
