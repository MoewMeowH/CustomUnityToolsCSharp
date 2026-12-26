"""cleanup_guard · push_guard · run_mode_guard · subagent_input_guard · habit_guard · commit_notice · plan_ref_guard ·
text_guard · subagent_result_check · stop_check · record_check · commit_gate 회귀 시험 (셸 파서 무작위 시험은 test_shell_fuzz.py) (/cross-review 10bfc8de41 반영).
사용: python -I .claude/scripts/test_hooks.py  → 마지막 줄 'ALL True'면 통과 (exit 0), 아니면 exit 1.
묶음('# ── '로 시작하는 줄부터 다음 그런 줄 앞까지)마다 따로 띄워 동시에 돌린다. 하나만: --part <묶음 이름에 든 글자> (예: --part H14).
H2는 임시 폴더에 저장소와 bare 원격을 만들어 시험한다 (실제 원격·실제 저장소는 건드리지 않는다).
입력은 UTF-8 바이트로 보낸다 (Claude Code가 보내는 것과 같게 — 한글 깨짐 회귀 시험).
"""
import atexit
import datetime
import json
import os
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import unicodedata
from concurrent.futures import ThreadPoolExecutor

sys.stdout.reconfigure(encoding='utf-8')
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)  # -I는 스크립트 폴더를 경로에 넣지 않는다
sys.dont_write_bytecode = True
from temp_tree import remove_tree  # noqa: E402

ok = True


def run(script: str, payload: dict, env: dict | None = None) -> tuple[int, str]:
    r = subprocess.run([sys.executable, '-I', os.path.join(HERE, script)], input=json.dumps(payload, ensure_ascii=False).encode('utf-8'),
                       capture_output=True, env=env or dict(os.environ))
    return r.returncode, r.stderr.decode('utf-8', 'replace').strip()


def named(call: str) -> dict:
    """'모드 종류' 한 글을 run_mode 인자로 (예: 'review_main perf')."""
    mode, _, kind = call.partition(' ')
    return {'mode': mode, 'kind': kind} if kind else {'mode': mode}


def expect(name: str, got: tuple[int, str], want: int, contains: str | None = None) -> None:
    global ok
    good = got[0] == want and (contains is None or contains in got[1])
    ok &= good
    print(('PASS' if good else 'FAIL'), name, got[0], got[1][:140].strip())


# 경고 기록 · 훅 상태는 임시 폴더로
STATE = tempfile.mkdtemp(prefix='hb-hookstate-')
atexit.register(shutil.rmtree, STATE, ignore_errors=True)
os.environ['HB_ORCH_HOOK_STATE_DIR'] = STATE


def run_out(script: str, payload: dict, env: dict | None = None) -> tuple[int, str]:
    """(종료 코드, stdout) — 경고 훅은 stdout JSON으로 알린다."""
    r = subprocess.run([sys.executable, '-I', os.path.join(HERE, script)], input=json.dumps(payload, ensure_ascii=False).encode('utf-8'),
                       capture_output=True, env=env)
    return r.returncode, r.stdout.decode('utf-8', 'replace').strip()


def warned(kind: str) -> int:
    try:
        with open(os.path.join(STATE, 'hook_warnings.jsonl'), encoding='utf-8') as f:
            return sum(1 for l in f if json.loads(l)['kind'] == kind)
    except OSError:
        return 0


def expect_true(name: str, cond: bool, detail: str = '') -> None:
    global ok
    ok &= cond
    print(('PASS' if cond else 'FAIL'), name, detail[:140].replace('\n', ' '))


def parts() -> list[tuple[str, str]]:
    """(묶음 이름, 코드) — 오류에 나오는 줄 번호가 이 파일과 같게 앞을 빈 줄로 채운다."""
    lines = open(os.path.abspath(__file__), encoding='utf-8').read().split('\n')
    starts = [i for i, l in enumerate(lines) if l.startswith('# ── ')]
    return [(lines[a], '\n' * a + '\n'.join(lines[a:b])) for a, b in zip(starts, starts[1:] + [len(lines)])]


if sys.argv[1:2] == ['--part']:
    for title, code in parts():
        if sys.argv[2] in title:
            exec(compile(code, os.path.abspath(__file__), 'exec'))
    sys.exit(0 if ok else 1)


def run_part(title: str) -> tuple[int, str, float]:
    began = time.time()
    r = subprocess.run([sys.executable, '-I', os.path.abspath(__file__), '--part', title], stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                       encoding='utf-8', errors='replace')
    return r.returncode, r.stdout, time.time() - began


with ThreadPoolExecutor(max_workers=8) as pool:
    done = [(title, pool.submit(run_part, title)) for title, _ in parts()]
    for title, job in done:
        code, out, took = job.result()
        ok &= code == 0
        print(out, end='')
        print('----' if code == 0 else 'FAIL', title.strip('# ─'), f'{took:.1f}초')
print('ALL', ok)
sys.exit(0 if ok else 1)


# ── H1 cleanup_guard ──────────────────────────────────────────────────
OUT = 'C:\\Users\\x' if os.name == 'nt' else '/home/x'  # 셸 현재 폴더 (대상 밖)


def h1(cmd: str, tool: str = 'Bash', cwd: str = OUT) -> tuple[int, str]:
    return run('cleanup_guard.py', {'tool_name': tool, 'tool_input': {'command': cmd}, 'cwd': cwd})

expect('H1 절대 경로 단독 rm -rf', h1('rm -rf /f/AI/ToolWithCS/subagent_in/x'), 0)
# 셸 퍼징(test_shell_fuzz)이 찾은 우회: 재귀 옵션 · 대상이 xargs 입력으로 들어가 실제로 rm -r -f가 실행되는데 훅이 알아채지 못했다
expect('H1 xargs rm (재귀 옵션이 입력에)', h1('echo -r -f victim | xargs rm'), 2, '훅이 볼 수 없다')
expect('H1 xargs -n rm --recursive', h1('echo --recursive x | xargs -n 9 rm'), 2, '훅이 볼 수 없다')
expect('H1 변수 명령 이름 재귀 삭제', h1('c=rm; $c -rf victim'), 2)
expect('H1 xargs rm 재귀 옵션 없음은 통과', h1('git ls-files -z | xargs -0 rm'), 0)
expect('H1 { … | xargs rm; } (rm 뒤에 ;)', h1('{ echo -r -f victim | xargs rm; }'), 2, '훅이 볼 수 없다')
# 주석 끝의 \ 는 줄을 잇지 않는다 — 다음 줄 rm은 실제로 실행된다
expect('H1 주석 끝 \\ 다음 줄 재귀 삭제', h1('# 메모 \\\nrm --recursive victim'), 2)
expect('H1 PowerShell 주석 끝 백틱 다음 줄 재귀 삭제', h1('# 메모 `\nRemove-Item -Recurse victim', 'PowerShell'), 2)
expect('H1 줄 이음은 여전히 이음 (rm \\ ⏎ -rf)', h1('rm \\\n -rf victim'), 2)
expect('H1 작은따옴표 안 \\ ⏎ (글자) 통과', h1("echo 'a \\\nb'"), 0)
expect('H1 bash heredoc 본문의 쪼갠 이름 r""m', h1("bash <<'EOF'\nr\"\"m --recursive victim\nEOF"), 2)
# 리뷰 f17e01ce58: C1 작은따옴표 안 \ 는 이스케이프가 아니다 ('\' 뒤 주석 끝 \ 는 다음 줄을 잇지 않는다) · C2 / O2 오탐
expect("H1 '\\' 뒤 주석 끝 \\ 다음 줄 재귀 삭제 (C1)", h1("echo '\\'; # 메모 \\\nrm --recursive victim"), 2)
expect("H1 echo 'xargs rm -rf victim'은 통과 (C2)", h1("echo 'xargs rm -rf victim'"), 0)
expect('H1 변수 명령 이름 + 재귀가 아닌 r 옵션 -rA는 통과 (O2)', h1('$PY -m pytest -rA'), 0)
expect('H1 PowerShell & $python … --report는 통과 (O2)', h1('& $python x.py --report', 'PowerShell'), 0)
expect('H1 다른 조각의 재귀 옵션과 변수 명령 이름을 엮지 않음', h1('ls -R; $PY x.py'), 0)
expect('H1 xargs \\rm (역슬래시 이름)', h1('echo --recursive victim | xargs \\rm'), 2, '훅이 볼 수 없다')
expect('H1 변수 명령 이름 PowerShell -Recurse', h1('& $c -Recurse victim', 'PowerShell'), 2)
expect('H1 Windows 절대 경로', h1('rm -rf "F:\\AI\\ToolWithCS\\subagent_in\\x"'), 0)
expect('H1 PowerShell 절대 경로', h1('Remove-Item -LiteralPath "F:\\AI\\x" -Recurse -Force -Confirm:$false', 'PowerShell'), 0)
expect('H1 PowerShell -ErrorAction 값은 경로 아님', h1('Remove-Item -LiteralPath "F:\\AI\\x" -Recurse -Force -ErrorAction SilentlyContinue', 'PowerShell'), 0)
expect('H1 PowerShell 쉼표 여러 경로', h1('Remove-Item -LiteralPath "F:\\AI\\a","F:\\AI\\b" -Recurse -Force', 'PowerShell'), 0)
expect('H1 PowerShell 쉼표 경로 중 상대', h1('Remove-Item -Recurse "F:\\AI\\a",b', 'PowerShell'), 2, "'b'")
expect('H1 && 로 묶음', h1('dotnet test && rm -rf /f/AI/x'), 2, '묶여')
expect('H1 cd 뒤', h1('cd /f/AI && rm -rf x'), 2)
expect('H1 상대 경로', h1('rm -rf subagent_in/x'), 2, '절대 경로')
# 2026-11-07 오탐 완화: 지난 기록에서 되풀이된 무해한 묶음은 통과, 작성 · 복사 · 실행과 섞인 삭제는 계속 막음
expect('H1 완화 삭제 뒤 Test-Path', h1("Remove-Item -LiteralPath 'F:\\AI\\P\\subagent_in\\x' -Recurse -Force; Test-Path 'F:\\AI\\P\\subagent_in\\x'", 'PowerShell'), 0)
expect('H1 완화 루트로 Set-Location 뒤 삭제', h1("Set-Location F:\\AI\\P; Remove-Item 'F:\\AI\\P\\subagent_in\\x' -Recurse -Force", 'PowerShell'), 0)
expect('H1 완화 밖 cd 뒤 rm', h1('cd /f/AI && rm -rf "/f/AI/P/subagent_in/x"'), 0)
expect('H1 완화 여러 삭제', h1('rm -rf /f/AI/P/a && rm -rf "/f/AI/P/b"'), 0)
expect('H1 완화 삭제 뒤 ls | grep', h1('rm -rf /f/AI/P/a; ls /f/AI/P | grep a'), 0)
expect('H1 완화 확인의 2>/dev/null', h1('rm -rf /f/AI/P/a; ls /f/AI/P/a 2>/dev/null'), 0)
expect('H1 Git Bash /tmp는 계속 막음 (/tmp · /tmp/.. · 현재 폴더 비교 불가)', h1('rm -rf /tmp/hb-stats'), 2, '절대 경로')
expect('H1 /tmp/.. 막음', h1('rm -rf /tmp/..'), 2, '절대 경로')
# /cross-review 2cb5d051ff 반영: 읽기 확인 조각의 경로 · 괄호 · 붙여 쓴 리다이렉트
expect('H1 묶음 경로 붙은 ls', h1('rm -rf /f/AI/P/x; ./ls'), 2, '묶여')
expect('H1 묶음 tools/cat', h1('rm -rf /f/AI/P/x && tools/cat a'), 2, '묶여')
expect('H1 묶음 PS 하위 식', h1("Write-Host (python -I run.py); Remove-Item 'F:\\AI\\P\\x' -Recurse", 'PowerShell'), 2, '묶여')
expect('H1 묶음 PS 스크립트 블록 속 Set-Location', h1("gi . | Select-Object @{e={Set-Location 'F:\\AI\\P\\x\\s'}}; Remove-Item 'F:\\AI\\P\\x' -Recurse", 'PowerShell'), 2)
expect('H1 묶음 프로세스 치환', h1('rm -rf /f/AI/P/x; cat <(python -I run.py)'), 2)
expect('H1 묶음 붙여 쓴 리다이렉트', h1('rm -rf /f/AI/P/x; echo ok>/f/AI/P/out.txt'), 2, '묶여')
expect('H1 묶음 따옴표 속 > 는 글자', h1('rm -rf /f/AI/P/x; echo "a > b"'), 0)
expect('H1 완화 git rm -r와 commit', h1('git rm -r --cached GoldenSet && git commit -m "x"'), 0)
expect('H1 완화 cd 뒤 작업 로그 heredoc 속 rmdir /s', h1("cd /f/AI/P && cat >> docs/log.md <<'EOF'\n- rmdir /s 로 지움\nEOF"), 0)
expect('H1 따옴표 글 속 rm과 실제 삭제는 계속 막음 (따옴표 검사)', h1('echo "rm -rf 끝"; rm -rf /f/AI/P/a'), 2, '따옴표')
expect('H1 묶음 mkdir · cp와 삭제', h1('mkdir -p /f/AI/P/x && cp a /f/AI/P/x && rm -rf /f/AI/P/y'), 2, '묶여')
expect('H1 묶음 삭제 뒤 실행', h1('rm -rf /f/AI/P/x && python -I run.py'), 2, '묶여')
expect('H1 묶음 확인에 리다이렉트', h1('rm -rf /f/AI/P/x; ls > /f/AI/P/out.txt'), 2, '묶여')
expect('H1 묶음 cd 상대 경로', h1('cd sub && rm -rf /f/AI/P/x'), 2, '절대 경로')
expect('H1 묶음 cd 변수', h1('cd $D; rm -rf /f/AI/P/x'), 2, '변수')
expect('H1 묶음 cd로 대상 안에 들어감', h1('cd /f/AI/P/x/sub; rm -rf /f/AI/P/x'), 2, '현재 폴더')
expect('H1 묶음 처음 현재 폴더도 봄 (cd 실패 대비)', h1('cd /f/AI; rm -rf /f/AI/P', cwd='F:\\AI\\P\\src'), 2, '현재 폴더')
expect('H1 묶음 PS 삭제 뒤 Copy-Item', h1("Remove-Item 'F:\\AI\\x' -Recurse; Copy-Item a b", 'PowerShell'), 2, '묶여')
expect('H1 변수', h1('rm -rf "$S/raw"'), 2, '변수')
expect('H1 -fr', h1('rm -fr x'), 2)
expect('H1 --recursive', h1('rm --recursive -f x'), 2)
expect('H1 -- 뒤 경로', h1('rm -rf -- x'), 2, "'x'")
expect('H1 PowerShell 삭제 뒤 Test-Path는 통과 (2026-11-07 완화)', h1('Remove-Item -Recurse -Force "F:\\x"; Test-Path "F:\\x"', 'PowerShell'), 0)
expect('H1 PowerShell ; 로 작성과 묶음', h1('Remove-Item -Recurse -Force "F:\\x"; Set-Content F:\\y.txt a', 'PowerShell'), 2, '묶여')
expect('H1 PowerShell 끝 \\ 경로 따옴표 (\\는 이스케이프 아님)', h1('Set-Location "F:\\AI\\x\\"; Remove-Item -Recurse -Force F:\\AI\\x', 'PowerShell'), 2, '현재 폴더')
expect('H1 rmdir /s', h1('rmdir /s /q build'), 2)
expect('H1 rm 단일 파일은 통과', h1('rm -f a.txt && echo ok'), 0)
expect('H1 git rm -r --cached 는 대상 아님', h1('git rm -r --cached GoldenSet'), 0)
expect('H1 경로 붙은 rm', h1('/usr/bin/rm -rf x'), 2, "'x'")
expect('H1 \\rm', h1('\\rm -rf x'), 2)
expect('H1 명령 치환 안', h1('echo "$(rm -rf x)"'), 2, '명령 치환')
expect('H1 백틱 안', h1('echo `rm -rf /f/x`'), 2, '명령 치환')
expect('H1 루트', h1('rm -rf /'), 2, '루트')
expect('H1 드라이브 루트', h1('rm -rf /f/'), 2, '루트')
expect('H1 PowerShell 드라이브 상대 \\x', h1('Remove-Item -Recurse \\AI\\x', 'PowerShell'), 2, '절대 경로')
expect('H1 셸 현재 폴더가 대상 안', h1('rm -rf /f/AI/x', cwd='F:\\AI\\x\\sub'), 2, '현재 폴더')
expect('H1 셸 현재 폴더 = 대상', h1('Remove-Item -Recurse -Force "F:\\AI\\x"', 'PowerShell', cwd='F:\\AI\\x'), 2, '현재 폴더')
expect('H1 셸 현재 폴더가 대상 밖', h1('rm -rf /f/AI/x', cwd='F:\\AI'), 0)
expect('H1 따옴표 안 문자열은 명령 아님', h1('git commit -m "rm -rf 규칙 && 정리"'), 0)
expect('H1 grep -r 은 삭제 아님', h1('grep -rn foo src | head'), 0)
# 본문에 재귀 삭제 글자가 있으면 묶음의 모든 조각이 데이터 전용이어야 한다 (H5와 같은 규칙)
expect('H1 heredoc 본문의 rm -rf + cd · echo 묶음은 막힘', h1("cd /f/x && cat >> log.md <<'EOF'\n- `cd … && rm -rf y`가 막히는지\nEOF\necho ok"), 2, '데이터 전용')
expect('H1 heredoc 본문의 rm -rf 는 명령 아님 (cat 단독)', h1("cat >> /f/x/log.md <<'EOF'\n- `cd … && rm -rf y`가 막히는지\nEOF"), 0)
expect('H1 heredoc 뒤의 진짜 rm -rf', h1("cat > a <<'EOF'\nx\nEOF\nrm -rf /f/x"), 2, '묶여')
expect('H1 끝 표시 없는 heredoc 은 본문을 지우지 않음', h1("cat > a <<'EOF'\nrm -rf x"), 2)
expect('H1 따옴표 안 <<EOF 는 heredoc 아님', h1('echo "a<<EOF b"\nrm -rf x'), 2)
expect('H1 here-string <<< 는 heredoc 아님', h1('cat <<< "x"\nrm -rf x'), 2)
expect('H1 PowerShell here-string 본문', h1("git commit -m @'\nrm -rf 정리 규칙\n'@", 'PowerShell'), 0)
# 따옴표 짝 · 주석 · heredoc 경계 (이전 판 실측 exit 0)
expect('H1 주석 속 따옴표로 숨긴 rm', h1("ls # '\nrm -rf build\n'"), 2, '묶여')
expect("H1 $'…'로 숨긴 rm", h1("echo $'\\'' ; rm -rf build ; 'z'"), 2, '묶여')
# 본문 검사가 먼저 막는다 (본문의 $( )는 실행되므로 data_only도 아님) — 이전에는 '명령 치환'으로 막힘
expect('H1 따옴표 없는 heredoc 속 $()', h1('cat <<EOF\n$(rm -rf build)\nEOF'), 2, '[정리 명령 차단]')
expect('H1 PowerShell 굽은 따옴표로 숨긴 삭제', h1("echo 'a’; Remove-Item -Recurse -Force x; ‘'", 'PowerShell'), 2)
expect('H1 $#는 주석 아님', h1('echo $#; rm -rf x'), 2, '절대 경로')
expect('H1 ${#a}는 주석 아님', h1('echo ${#a}; rm -rf x'), 2, '절대 경로')
expect('H1 커밋 "$(cat heredoc)" 본문의 rm -rf 는 명령 아님', h1("git commit -m \"$(cat <<'EOF'\nrm -rf 정리 (don't)\nEOF\n)\""), 0)
# /cross-review 8722c947f7 반영 (bash · PowerShell 실측과 같게)
for name, cmd, tool in [
    ('$( ) 뒤 #는 낱말의 일부 (bash)', 'echo $(true)#; rm -rf x', 'Bash'),
    ('<<<의 둘째 <는 heredoc 아님', 'cat <<<true\nrm -rf build\ntrue', 'Bash'),
    ('이스케이프 공백 뒤 #는 낱말 가운데', 'echo \\ #; rm -rf build', 'Bash'),
    ('끝 표시 뒤 공백 줄은 끝 아님', "cat <<'EOF'\nEOF \n'\nEOF\nrm -rf build\n# '\n", 'Bash'),
    ("끝 표시 이어 붙임 <<E'OF'", "cat <<E'OF'\nEOF\nrm -rf x\nE", 'Bash'),
    ('> 뒤 #는 주석', "echo hi >#'\nrm -rf build\n'", 'Bash'),
    ('산술 << 는 heredoc 아님', 'y=1; echo $(( 1<<y ))\nrm -rf x\ny', 'Bash'),
    ('큰따옴표 $( ) 속 case', 'echo "$(case x in x) rm -rf y;; esac)"', 'Bash'),
    ('PS { 뒤 #는 주석', "& {#'\n}\nRemove-Item -Recurse -Force x\n'", 'PowerShell'),
    ("PS ${a'b} 속 따옴표", "${a'b} = 1\nRemove-Item -Recurse -Force x\n'", 'PowerShell'),
    ('PS --% 뒤는 글자 그대로', "cmd /c echo --% a'\nRemove-Item -Recurse -Force x\n'", 'PowerShell'),
]:
    expect(f'H1 셸 문법 {name}', h1(cmd, tool), 2, '[정리 명령 차단]')
# /self-review security 반영분 재검토 (실측 exit 0이던 형식)
for name, cmd, tool in [
    ('공백 없는 & 뒤 rm', 'ls&rm -rf build', 'Bash'),
    ('${…} 속 산술 <<', 'y=1; echo ${a:0:1<<y}\nrm -rf x\ny}', 'Bash'),
    ('$[…] 속 <<', 'y=1; echo $[1<<y]\nrm -rf x\ny]', 'Bash'),
    ("${…} 속 따옴표 } (${a:-'}'})", "echo ${a:-'}'}\nrm -rf x\n'", 'Bash'),
    ('PS a=#b 뒤 ;', 'echo a=#b; Remove-Item -Recurse -Force x', 'PowerShell'),
    ('PS 낱말 가운데 <#', 'echo a<#c; Remove-Item -Recurse -Force x #>b', 'PowerShell'),
    ('PS ${a`}b} 속 따옴표', "${a`}b'} = 1\nRemove-Item -Recurse -Force x\n'", 'PowerShell'),
    ('끝 표시 없는 heredoc 뒤 따옴표', "cat <<'EOF'\n'\nrm -rf x", 'Bash'),
]:
    expect(f'H1 재검토 {name}', h1(cmd, tool), 2, '[정리 명령 차단]')
expect('H1 리다이렉트 2>&1 은 묶음 아님', h1('rm -rf /f/AI/ToolWithCS/subagent_in/x 2>&1'), 0)
# heredoc 본문 · 재귀 삭제 옵션 형식 (실측: 모두 재귀 삭제)
for name, cmd, tool in [
    ('heredoc을 bash에', "bash <<'EOF'\nrm -rf build\nEOF", 'Bash'),
    ('heredoc을 python에', "python - <<'EOF'\nimport os; os.system('rm -rf build')\nEOF", 'Bash'),
    ('here-string을 iex에', "@'\nRemove-Item -Recurse -Force x\n'@ | iex", 'PowerShell'),
    ('rm --rec 상대 경로', 'rm --rec -f build', 'Bash'),
    ('rm --r 상대 경로', 'rm --r build', 'Bash'),
    ('-Recurse:$true 상대 경로', 'Remove-Item build -Recurse:$true -Force', 'PowerShell'),
    ('en dash –Recurse', 'Remove-Item build –Recurse -Force', 'PowerShell'),
    ('em dash —Recurse', 'Remove-Item build —Recurse -Force', 'PowerShell'),
    ('horizontal bar ―r', 'rm build ―r', 'PowerShell'),
]:
    expect(f'H1 형식 {name}', h1(cmd, tool), 2, '[정리 명령 차단]')
expect('H1 rm --rec 절대 경로 단독은 통과', h1('rm --rec -f /f/AI/ToolWithCS/subagent_in/x'), 0)
expect('H1 -Recurse:$false는 재귀 아님', h1('Remove-Item build -Recurse:$false -Force', 'PowerShell'), 0)
expect('H1 커밋 heredoc 본문의 rm -rf 문구', h1("git commit -F - <<'EOF'\n정리: rm -rf build 대신 Remove-Item\nEOF"), 0)
expect('H1 cat > 파일 heredoc 본문의 rm -rf', h1("cat > notes.md <<'EOF'\nrm -rf build\nEOF"), 0)
expect('H1 rm --force는 재귀 아님', h1('rm --force build'), 0)
# /self-review security 625b223591 반영 (실측 exit 0이던 형식)
for name, cmd, tool in [
    ('따옴표 없는 heredoc을 bash에', 'bash <<EOF\nrm -rf build\nEOF', 'Bash'),
    ('@"…"@ 를 iex에', '@"\nRemove-Item build -Recurse -Force\n"@ | iex', 'PowerShell'),
    ('$env: 대입 + git commit', "$env:GIT_EDITOR = @'\nrm -rf build\n'@\ngit commit", 'PowerShell'),
    ('훅 파일 쓰기 + git commit', "cat > .git/hooks/pre-commit <<'EOF'\nrm -rf build\nEOF\ngit commit -m x", 'Bash'),
    ('bash 줄 이음 뒤 -rf', 'rm \\\n -rf build', 'Bash'),
    ('PS 백틱 줄 이음 뒤 -Recurse', 'Remove-Item build `\n -Recurse -Force', 'PowerShell'),
    ('PS splatting', 'Remove-Item @p', 'PowerShell'),
]:
    expect(f'H1 재검토2 {name}', h1(cmd, tool), 2, '[정리 명령 차단]')
expect('H1 en dash 폴더 · 셸 현재 폴더가 그 안', h1('Remove-Item -LiteralPath "F:\\a\u2013b" -Recurse -Force', 'PowerShell', cwd='F:\\a\u2013b\\sub'), 2, '현재 폴더')
expect('H1 en dash 폴더 · 밖에서 지움', h1('Remove-Item -LiteralPath "F:\\a\u2013b" -Recurse -Force', 'PowerShell', cwd='F:\\AI'), 0)
expect('H1 cat <<EOF | git commit -F - (파일 안 씀)', h1("cat <<'EOF' | git commit -F -\nrm -rf 정리\nEOF"), 0)
expect('H1 bash 줄 이음 절대 경로 단독', h1('rm \\\n -rf /f/AI/ToolWithCS/subagent_in/x'), 0)
# 따옴표 문자열로 넘긴 명령 — 허용 목록
for name, cmd, tool in [
    ('bash -c', 'bash -c "rm -rf build"', 'Bash'),
    ('powershell -Command', 'powershell -Command "Remove-Item build -Recurse -Force"', 'Bash'),
    ('iex', "iex 'Remove-Item build -Recurse -Force'", 'PowerShell'),
    ('cmd /c', 'cmd /c "rmdir /s /q build"', 'PowerShell'),
    ('eval', "eval 'rm -rf build'", 'Bash'),
    ('python -c', "python -c \"import os; os.system('rm -rf build')\"", 'Bash'),
    ('tclsh (목록 밖 실행기)', 'tclsh -c "rm -rf build"', 'Bash'),
    ('echo | bash', 'echo "rm -rf build" | bash', 'Bash'),
    ('rg --pre', 'rg --pre sh "rm -rf build" .', 'Bash'),
]:
    expect(f'H1 따옴표 명령 {name}', h1(cmd, tool), 2, '따옴표 문자열')
for name, cmd, tool in [
    ('git commit -m', 'git commit -m "정리: rm -rf build 대신 Remove-Item"', 'Bash'),
    ('grep', 'grep -rn "rm -rf" docs', 'Bash'),
    ('Select-String', "Select-String -Path README.md -Pattern 'Remove-Item x -Recurse'", 'PowerShell'),
    ('echo', 'echo "rm -rf 은 쓰지 않는다"', 'Bash'),
    ('git log --grep', 'git log --grep "rm -rf"', 'Bash'),
]:
    expect(f'H1 따옴표 글자 통과 {name}', h1(cmd, tool), 0)
# /self-review security ddb47044d1 반영 (실측 exit 0이던 형식)
for name, cmd, tool, why in [
    ('겹친 따옴표 -Command', 'powershell -Command "Remove-Item "$p" -Recurse -Force"', 'Bash', '따옴표 문자열'),
    ('cmd /c rmdir 따옴표 없음', 'cmd /c rmdir /s /q build', 'Bash', '해석하지 못했다'),
    ('-Command 따옴표 없음', 'powershell -Command Remove-Item build -Recurse -Force', 'Bash', '해석하지 못했다'),
    ('env rm', 'env rm -rf build', 'Bash', '해석하지 못했다'),
    ('timeout rm', 'timeout 5 rm -rf build', 'Bash', '해석하지 못했다'),
    ('git grep -iO', 'git grep -iO"rm -rf build" pattern', 'Bash', '따옴표 문자열'),
    ('git log --output 훅 + commit', 'git log -1 --format="rm -rf build" --output=.git/hooks/pre-commit; git commit -m x', 'Bash', '따옴표 문자열'),
    ('echo >> config + git status', 'echo "fsmonitor = rm -rf build" >> .git/config; git status', 'Bash', '따옴표 문자열'),
    ('쪼갠 이름 r""m', "bash -c 'r\"\"m -rf build'", 'Bash', '따옴표 문자열'),
    ('백틱으로 쪼갠 Remove-It`em', "iex 'Remove-It`em x -Recurse'", 'PowerShell', '따옴표 문자열'),
]:
    expect(f'H1 재검토3 {name}', h1(cmd, tool), 2, why)
expect('H1 git log 단독 (쓰기 없음)', h1('git log --grep "rm -rf"'), 0)
expect('H1 git -C 경로 commit heredoc 본문의 rm', h1("git -C /f/x commit -q -F - <<'EOF'\ncmd /c rmdir /s 막음\nEOF"), 0)
expect('H1 git -c 설정 + commit heredoc은 막힘', h1("git -c core.hooksPath=x commit -F - <<'EOF'\nrm -rf build\nEOF"), 2, '데이터 전용')
expect('H1 줄 이음 뒤 #는 앞 상태 (주석)', h1('echo a \\\n#c; rm -rf x'), 0)
expect('H1 PS $( ) 뒤 #는 주석', h1('echo $(1)#; Remove-Item -Recurse -Force x', 'PowerShell'), 0)
expect("H1 끝 표시 이어 붙임 본문은 데이터 (<<'E'OF)", h1("cat <<'E'OF\nE\nrm -rf build\nEOF\n"), 0)
expect('H1 다른 도구는 무시', run('cleanup_guard.py', {'tool_name': 'Read', 'tool_input': {}}), 0)
expect('H1 깨진 입력은 막음', (lambda r: (r.returncode, r.stderr.decode('utf-8', 'replace')))(subprocess.run([sys.executable, '-I', os.path.join(HERE, 'cleanup_guard.py')], input=b'{', capture_output=True)), 2)

# ── H2 push_guard ─────────────────────────────────────────────────────
tmp = tempfile.mkdtemp(prefix='hb-pushguard-')
try:
    remote = os.path.join(tmp, 'remote.git')
    private = os.path.join(tmp, 'private.git')
    repo = os.path.join(tmp, 'repo')
    proj = os.path.join(tmp, 'proj')  # CLAUDE_PROJECT_DIR (개인 패턴 파일 위치)
    os.makedirs(os.path.join(proj, '.claude'))
    with open(os.path.join(proj, '.claude', 'push_guard.local.txt'), 'w', encoding='utf-8') as f:
        f.write('# 개인 값\nperson@example\\.com\nallow: ^sk-ALLOWED\n')

    def g(*args: str, cwd: str = repo) -> None:
        subprocess.run(['git', *args], cwd=cwd, check=True, capture_output=True)

    for bare in (remote, private):
        subprocess.run(['git', 'init', '--bare', '-q', bare], check=True, capture_output=True)
    subprocess.run(['git', 'init', '-q', '-b', 'main', repo], check=True, capture_output=True)
    g('config', 'user.email', 't@t'); g('config', 'user.name', 't'); g('config', 'commit.gpgsign', 'false')
    g('remote', 'add', 'origin', remote)
    g('remote', 'add', 'private', private)

    def commit(path: str, text: str) -> None:
        full = os.path.join(repo, path)
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, 'w', encoding='utf-8') as f:
            f.write(text)
        g('add', '-A'); g('commit', '-q', '-m', 'c')

    env = dict(os.environ, CLAUDE_PROJECT_DIR=proj)

    def h2(cmd: str = 'git push origin HEAD:main', tool: str = 'Bash', extra: dict | None = None) -> tuple[int, str]:
        return run('push_guard.py', {'tool_name': tool, 'tool_input': {'command': cmd}, 'cwd': repo}, dict(env, **(extra or {})))

    SECRET = 'sk-' + 'Q7vR2mK9pL4xN8wT3bZ6'  # 이어 붙여 만든다 — 이 파일 자체가 공개 저장소 푸시 검사(H2)에 걸리지 않게
    commit('a.txt', 'hello\n')
    expect('H2 깨끗한 새 커밋', h2(), 0)
    g('push', '-q', 'origin', 'HEAD:main')
    expect('H2 푸시할 것 없음', h2(), 0)
    # 2026-11-07 오탐 완화
    expect('H2 완화 push | tail', h2('git push origin HEAD:main 2>&1 | tail -3'), 0)
    expect('H2 완화 앞 git log', h2('git log --oneline origin/main..HEAD; git push origin HEAD:main | tail -3'), 0)
    expect('H2 완화 PS Select-Object', h2('git push origin main 2>&1 | Select-Object -Last 3', 'PowerShell'), 0)
    expect('H2 완화 git stash push', h2('git stash push src/a.cs && git stash list'), 0)
    expect('H2 완화 커밋 메시지 속 git push', h2('git add -A && git commit -m "git push 전 비밀 값 검사 고침"'), 0)
    expect('H2 완화 cd 뒤 작업 로그 heredoc 속 push', h2("cd /tmp && cat >> log.md <<'EOF'\ngit push origin main 끝\nEOF"), 0)
    expect('H2 push 뒤 다른 명령', h2('git push origin HEAD:main && echo ok'), 2, '묶여')
    expect('H2 push 앞 git fetch', h2('git fetch && git push origin HEAD:main'), 2, '묶여')
    expect('H2 push 둘', h2('git push origin HEAD:main; git push origin HEAD:dev'), 2, '묶여')
    expect('H2 push 뒤 파일로 리다이렉트', h2('git push origin HEAD:main | tail -3 > out.txt'), 2, '묶여')
    expect('H2 bash -c 속 git push는 계속 막음', h2('git add -A && bash -c "git push origin main"'), 2, '따옴표')
    # /cross-review 2cb5d051ff 반영
    expect('H2 단독 git stash push', h2('git stash push -m "x" src/a.cs'), 0)
    expect('H2 앞 git log --output은 막음 (브랜치 ref 바꾸기)', h2('git log -1 --format=%H --output=.git/refs/heads/main x; git push origin main'), 2, '묶여')
    expect('H2 앞 git log --outp 줄임도 막음', h2('git log --outp=f -1; git push origin main'), 2, '묶여')
    expect('H2 뒤 붙여 쓴 리다이렉트', h2('git push origin HEAD:main | tail -3>out.txt'), 2, '묶여')
    expect('H2 경로 붙은 tail', h2('git push origin HEAD:main | ./tail -3'), 2, '묶여')
    expect('H2 커밋 메시지 묶음의 붙여 쓴 리다이렉트', h2('git add -A && git commit -m "git push 고침">log.txt'), 2, '따옴표')

    commit('b.cs', f'var k = "{SECRET}";\n')
    expect('H2 API 키 모양', h2(), 2, 'sk-Q…')
    expect('H2 원격 생략 (origin 기본)', h2('git push'), 2, '비밀 값')
    expect('H2 PowerShell', h2('git push origin main', 'PowerShell'), 2, '비밀 값')
    expect('H2 commit 과 묶음 (실행 전이라 못 봄)', h2('git add -A && git commit -m x && git push'), 2, '묶여')
    expect('H2 완화 묶음에서도 비밀 값 검사', h2('git log -1; git push origin HEAD:main 2>&1 | tail -3'), 2, '비밀 값')
    expect('H2 값이 stash로 끝나도 push (빈틈 회귀)', h2('git -c user.name=stash push origin main'), 2, '전역 옵션')
    expect('H2 묶음에서 값이 stash로 끝나도 push', h2('git log -1; git -c x=stash push origin main'), 2, '전역 옵션')
    expect('H2 cd 와 함께', h2(f'cd {repo} ; git push'), 2)
    expect('H2 전역 옵션', h2('git --no-pager push origin main'), 2, '전역 옵션')
    expect('H2 --all', h2('git push --all origin'), 2, '--all')
    expect('H2 강제 refspec', h2('git push origin +main'), 2, '강제')
    expect('H2 명령 치환', h2('echo "$(git push)"'), 2, '명령 치환')
    g('reset', '-q', '--hard', 'HEAD~1')

    commit('c.md', '연락: person@example.com\n')
    expect('H2 개인 값 파일 패턴 (-C 경로)', h2('git -C "%s" push' % repo), 2, '비밀 값')
    g('reset', '-q', '--hard', 'HEAD~1')

    commit('Client/docs/image/2026-10-19_x/a.png', 'x')
    expect('H2 docs/image 아래 파일', h2(), 2, 'docs/image/')
    g('reset', '-q', '--hard', 'HEAD~1')

    commit('GoldenSet/골든사례/input.md', 'x')
    expect('H2 GoldenSet 아래 한글 경로 (quotePath)', h2(), 2, 'GoldenSet/')
    g('reset', '-q', '--hard', 'HEAD~1')

    commit('d.txt', f'이 줄은 지워진다 {SECRET}\n')
    commit('d.txt', 'clean\n')
    expect('H2 앞 커밋이 추가한 비밀은 뒤에서 지워도 막음', h2(), 2, '비밀 값')
    g('reset', '-q', '--hard', 'HEAD~2')

    commit('e.cs', 'InlineData("sk-abcdefghijklmnopqrstu")\n')
    expect('H2 시험용 가짜 키는 통과', h2(), 0)
    g('reset', '-q', '--hard', 'HEAD~1')

    commit('e2.cs', f'a("sk-abcdefghijklmnopqrstu") b("{SECRET}")\n')
    expect('H2 같은 줄 가짜 뒤 진짜', h2(), 2, '비밀 값')
    g('reset', '-q', '--hard', 'HEAD~1')

    commit('f.cs', 'k = "' + 'sk-' + 'ALLOWEDq9w8e7r6t5y4u3"\n')
    expect('H2 allow: 예외', h2(), 0)
    g('reset', '-q', '--hard', 'HEAD~1')

    commit('h.md', '++ 로 시작하는 줄 ' + SECRET + '\n'.replace('\n', '') + '\n')
    with open(os.path.join(repo, 'h.md'), 'w', encoding='utf-8') as f:
        f.write('++ ' + SECRET + '\n')
    g('add', '-A'); g('commit', '-q', '--amend', '-m', 'c')
    expect("H2 '++ '로 시작하는 추가 줄 (diff에서 '+++ ')", h2(), 2, '비밀 값')
    g('reset', '-q', '--hard', 'HEAD~1')

    commit('msg.txt', 'x\n')
    g('commit', '-q', '--amend', '-m', '제목', '-m', f'본문 {SECRET}')
    expect('H2 커밋 메시지의 비밀 값', h2(), 2, '커밋 메시지')
    g('reset', '-q', '--hard', 'HEAD~1')

    # 다른 브랜치: HEAD는 깨끗하고 feature에만 비밀
    g('checkout', '-q', '-b', 'feature'); commit('g.cs', f'"{SECRET}"\n'); g('checkout', '-q', 'main')
    expect('H2 HEAD 깨끗', h2(), 0)
    expect('H2 다른 브랜치 push', h2('git push origin feature'), 2, '비밀 값')
    # 비공개 원격에만 올린 커밋을 공개 원격으로
    g('push', '-q', 'private', 'feature')
    expect('H2 비공개 원격에 있어도 대상 원격 기준', h2('git push origin feature'), 2, '비밀 값')
    # merge 커밋에만 들어간 줄
    g('checkout', '-q', '-b', 'side', 'main'); commit('m.txt', 'side\n'); g('checkout', '-q', 'main'); commit('m2.txt', 'main\n')
    subprocess.run(['git', 'merge', '-q', '--no-ff', '--no-commit', 'side'], cwd=repo, capture_output=True)
    with open(os.path.join(repo, 'merged.txt'), 'w', encoding='utf-8') as f:
        f.write(SECRET + '\n')
    g('add', '-A'); g('commit', '-q', '-m', 'merge')
    expect('H2 merge 커밋에만 들어간 줄', h2(), 2, '비밀 값')
    expect('H2 커밋 수 상한', h2(extra={'PUSH_GUARD_MAX_COMMITS': '1'}), 2, '상한')
    g('reset', '-q', '--hard', 'origin/main')

    if os.name == 'nt':
        drive, rest = os.path.splitdrive(repo)
        msys = '/' + drive[0].lower() + rest.replace('\\', '/')
        commit('i.cs', f'var k = "{SECRET}";\n')
        expect('H2 Git Bash 경로 (-C /c/…)', h2(f'git -C {msys} push --dry-run origin main'), 2, '비밀 값')
        g('reset', '-q', '--hard', 'HEAD~1')
        expect('H2 Git Bash 경로 깨끗함', h2(f'git -C {msys} push --dry-run origin main'), 0)

    expect('H2 push가 아닌 git 명령', h2('git status'), 0)
    expect('H2 따옴표 안 push', h2('git commit -m "git push 전에 검사"'), 0)
    expect('H2 heredoc 커밋 메시지 속 push', h2("git commit -q -F - <<'EOF'\n푸시 전 git push 검사\nEOF"), 0)
    expect('H2 주석 속 따옴표로 숨긴 push (이전 판 exit 0)', h2("ls # '\ngit push origin main && echo\n'"), 2, '묶여')
    expect('H2 heredoc을 bash에', h2("bash <<'EOF'\ngit push origin main\nEOF"), 2, '데이터 전용')
    expect('H2 here-string을 iex에', h2("@'\ngit push origin main\n'@ | iex", 'PowerShell'), 2, '데이터 전용')
    expect('H2 커밋 heredoc 본문의 git push 문구', h2("git commit -q -F - <<'EOF'\n다음에 git push 할 것\nEOF"), 0)
    expect('H2 따옴표 없는 heredoc을 bash에', h2('bash <<EOF\ngit push origin main\nEOF'), 2, '데이터 전용')
    expect('H2 줄 이음 뒤 push', h2('git \\\n push origin main && echo'), 2, '묶여')
    expect('H2 bash -c 속 push', h2('bash -c "git push origin main"'), 2, '따옴표 문자열')
    expect('H2 iex 속 push', h2("iex 'git push origin main'", 'PowerShell'), 2, '따옴표 문자열')
    expect('H2 grep 속 push 글자', h2('grep -rn "git push" docs'), 0)
    expect('H2 겹친 따옴표 bash -c', h2('bash -c "git -C "$R" push"'), 2, '따옴표 문자열')
    expect('H2 쪼갠 이름 gi""t push', h2("bash -c 'gi\"\"t push origin main'"), 2, '따옴표 문자열')
    expect('H2 없는 원격', h2('git push nowhere main'), 2, '원격')
    expect('H2 저장소가 아닌 곳', run('push_guard.py', {'tool_name': 'Bash', 'tool_input': {'command': 'git push'}, 'cwd': tmp}, env), 2, '검사 중 오류')
    # 셸 퍼징(test_shell_fuzz)이 찾은 우회: 실제로 git push가 실행되는데 훅이 알아채지 못했다
    for name, cmd in [('xargs가 git을 실행', 'echo push --force | xargs git'), ('xargs 옵션 뒤 git', 'echo push | xargs -n 9 git'),
                      ('변수 명령 이름 ${c}', 'c=git; ${c} push origin main'), ('변수 명령 이름 $c', 'c=git; $c push'),
                      ('따옴표 변수 명령 이름', 'c=git; "$c" push')]:
        expect(f'H2 {name}', run('push_guard.py', {'tool_name': 'Bash', 'tool_input': {'command': cmd}, 'cwd': tmp}, env), 2, '훅이 볼 수 없다')
    for name, cmd, tool in [('bash heredoc 본문의 변수 명령 이름', "bash <<'EOF'\nc=git; $c -c core.x=y push\nEOF", 'Bash'),
                            ('bash heredoc 본문의 쪼갠 이름', "bash <<'EOF'\ngi\"\"t push\nEOF", 'Bash'),
                            ('iex 작은따옴표 안 백틱 줄 이음', "Invoke-Expression 'git `\npush origin main'", 'PowerShell'),
                            ("bash -c '…' 안 \\ 줄 이음", "bash -c 'git \\\npush'", 'Bash')]:
        expect(f'H2 {name}', run('push_guard.py', {'tool_name': tool, 'tool_input': {'command': cmd}, 'cwd': tmp}, env), 2)
    expect('H2 xargs git이지만 push 없음은 통과', run('push_guard.py', {'tool_name': 'Bash', 'tool_input': {'command': 'git ls-files | xargs git log -1'}, 'cwd': tmp}, env), 0)
    expect('H2 변수 이름 명령이지만 push 없음은 통과', run('push_guard.py', {'tool_name': 'Bash', 'tool_input': {'command': 'c=git; $c status'}, 'cwd': tmp}, env), 0)
    # 리뷰 f17e01ce58 C1 · C2
    expect("H2 '\\' 뒤 주석 끝 \\ 다음 줄 git push (C1)", run('push_guard.py', {'tool_name': 'Bash', 'tool_input': {'command': "echo '\\'; # 메모 \\\ngit push"}, 'cwd': tmp}, env), 2)
    expect("H2 echo 'xargs git push'는 통과 (C2)", run('push_guard.py', {'tool_name': 'Bash', 'tool_input': {'command': "echo 'xargs git push'"}, 'cwd': tmp}, env), 0)
    expect('H2 커밋 메시지 속 $c push는 통과 (C2)', run('push_guard.py', {'tool_name': 'Bash', 'tool_input': {'command': 'git commit -m "c=git; $c push"'}, 'cwd': tmp}, env), 0)
finally:
    remove_tree(tmp)

# ── H3·H4 run_mode_guard ──────────────────────────────────────────────
tmp = tempfile.mkdtemp(prefix='hb-runguard-')
try:
    env = dict(os.environ, CLAUDE_PROJECT_DIR=tmp)

    def h3(mode: str, reason: str = '이유', own: str = '', key: str = 'ownReview') -> tuple[int, str]:
        return run('run_mode_guard.py', {'tool_name': 'mcp__hb-orchestration__run_mode',
                                         'tool_input': {**named(mode), 'input': 'x', 'reason': reason, key: own}}, env)

    expect('H3 계획서 없음 review_main', h3('review_main'), 2, '계획서')
    for call in ('review_high', 'review_main code', 'review_main Code', 'review_main 모름'):
        expect(f'H3 계획서 없음 {call}', h3(call), 2, '계획서')
    for call in ('review_main perf', 'review_main PERF', 'perf_main', 'perf_high', 'sub_main', 'sub_main security', 'sub_self'):
        expect(f'H3 {call}는 계획서 검사 안 함', h3(call), 0)
    expect('H3 design_lite는 계획서 검사 안 함', h3('design_lite'), 0)

    # 성능 리뷰의 자료 보충 재질문은 kind 없이 온다 (서버가 kind를 거절)
    def h3_follow(follow) -> tuple[int, str]:
        return run('run_mode_guard.py', {'tool_name': 'mcp__hb-orchestration__run_mode',
                                         'tool_input': {'mode': 'review_main', 'input': 'x', 'reason': '이유', 'followUp': follow}}, env)

    expect('H3 followUp은 계획서 검사 안 함', h3_follow({'runId': '1a2b3c4d5e', 'step': 1, 'requests': ['1-N1']}), 0)
    expect('H3 빈 followUp은 새 리뷰로 봄', h3_follow(None), 2, '계획서')
    plans = os.path.join(tmp, 'A', 'B', 'docs', 'plans')
    os.makedirs(plans)
    old = os.path.join(plans, '2026-01-01_예전.md')
    open(old, 'w', encoding='utf-8').write('x')
    os.utime(old, (0, 0))
    expect('H3 예전 계획서만', h3('review_main'), 2)
    # 직접 코딩 흐름: [plan:파일] 태그면 날짜와 상관없이 그 파일이 있는지만 · 7일 안의 이름 · 고친 날
    expect('H3 오래된 계획서 + [plan:태그]', h3('review_main', '[plan:2026-01-01_예전.md] 이유'), 0)
    expect('H3 ownReview 태그 뒤의 [plan:태그]', h3('review_main', '이유 [PLAN:2026-01-01_예전.md]'), 0)
    expect('H3 [plan:태그]의 파일이 없음', h3('review_main', '[plan:없는-계획.md] 이유'), 2, '[plan:')
    expect('H3 [plan:태그]에 경로는 형식 오류', h3('review_main', '[plan:../x/2026-01-01_예전.md] 이유'), 2, '형식')
    expect('H3 [plan:태그]에 .md 빠짐은 형식 오류', h3('review_main', '[plan:2026-01-01_예전] 이유'), 2, '형식')
    expect('H3 [plan:태그] 뒤 공백은 형식 오류', h3('review_main', '[plan:2026-01-01_예전.md ] 이유'), 2, '형식')
    nfd = unicodedata.normalize('NFD', '2026-01-01_예전.md')
    expect('H3 [plan:태그] NFD로 써도 같은 계획서', h3('review_main', f'[plan:{nfd}] 이유'), 0)
    today = datetime.date.today()

    def dated(days: int, name: str, mtime_days: int | None = None) -> str:
        path = os.path.join(plans, f'{(today - datetime.timedelta(days=days)).isoformat()}_{name}.md')
        open(path, 'w', encoding='utf-8').write('x')
        when = (datetime.datetime.now() - datetime.timedelta(days=mtime_days)).timestamp() if mtime_days is not None else 0
        os.utime(path, (when, when))
        return path

    p = dated(6, '엿새')
    expect('H3 6일 전 날짜 이름', h3('review_main'), 0)
    os.remove(p)
    p = dated(7, '이레')
    expect('H3 7일 전 날짜 이름은 막음', h3('review_main'), 2, '[plan:')
    os.remove(p)
    p = dated(400, '고친지-사흘', mtime_days=3)
    expect('H3 이름은 오래돼도 사흘 전에 고침', h3('review_main'), 0)
    os.remove(p)
    open(os.path.join(plans, f'{today.isoformat()}_오늘.md'), 'w', encoding='utf-8').write('x')
    expect('H3 오늘 계획서 (깊이 4)', h3('review_main'), 0)
    expect('H3 review_high', h3('review_high'), 0)
    expect('H3 예전 이름 review는 검사 안 함 (서버가 거절)', h3('review'), 0)

    # 워크트리에서 부르면 git 밖인 docs/는 원래 폴더에만 있다
    home, tree = os.path.join(tmp, 'home'), os.path.join(tmp, 'tree')
    os.makedirs(os.path.join(home, 'P'))
    open(os.path.join(home, 'P', 'a.txt'), 'w').close()
    for args in (['init', '-q'], ['add', '-A'], ['-c', 'user.name=t', '-c', 'user.email=t@t', 'commit', '-q', '-m', 'x'], ['worktree', 'add', '-q', tree]):
        subprocess.run(['git', '-C', home, *args], check=True, capture_output=True)

    def h3_tree(reason: str = '이유') -> tuple[int, str]:
        return run('run_mode_guard.py', {'tool_name': 'mcp__hb-orchestration__run_mode', 'tool_input': {'mode': 'review_main', 'input': 'x', 'reason': reason}},
                   dict(os.environ, CLAUDE_PROJECT_DIR=os.path.join(tree, 'P')))

    expect('H3 워크트리 · 원래 폴더 모두 계획서 없음', h3_tree(), 2, '계획서')
    os.makedirs(os.path.join(home, 'P', 'docs', 'plans'))
    open(os.path.join(home, 'P', 'docs', 'plans', f'{today.isoformat()}_원래폴더.md'), 'w', encoding='utf-8').write('x')
    expect('H3 워크트리면 원래 폴더의 계획서도 본다', h3_tree(), 0)
    expect('H3 워크트리 [plan:태그]도 원래 폴더에서', h3_tree(f'[plan:{today.isoformat()}_원래폴더.md] 이유'), 0)

    good = '## 지적\n- C1 [major] a.cs:1 — 문제\n## 자료 부족\n- 없음\n## 읽은 파일\n- subagent_in/2026-10-19_x/a.cs:1-10\n'
    tag = '[ownReview:self-reviewer] 이유'
    expect('H4 원문 형식 (한글, UTF-8)', h3('review_main', tag, good), 0)
    # 실제 /cross-review 모양: [ownReview:…] 원문이 H4를 지난 뒤 H3가 [plan:] 태그로 본다 (오늘 계획서가 있어도 태그가 우선)
    expect('H3+H4 ownReview 태그 + [plan:있는 파일]', h3('review_main', tag + ' [plan:2026-01-01_예전.md]', good), 0)
    expect('H3+H4 ownReview 태그 + [plan:없는 파일]', h3('review_main', tag + ' [plan:없는.md]', good), 2, '[plan:없는.md]')
    expect('H4 키 이름 own_review', h3('review_main', tag, good, key='own_review'), 0)
    expect('H4 요약 (읽은 파일 없음)', h3('review_main', tag, '## 지적\n- C1 요약\n(상세는 첫 호출과 같다)'), 2, "'## 읽은 파일'")
    expect('H4 폴더 밖 읽음', h3('review_main', tag, good.replace('subagent_in/2026-10-19_x/a.cs', 'docs/worklog.md')), 2, 'subagent_in/ 밖')
    expect('H4 비슷한 폴더 이름', h3('review_main', tag, good.replace('subagent_in/', 'not_subagent_in/')), 2, 'subagent_in/ 밖')
    expect('H4 .. 로 나감', h3('review_main', tag, good.replace('subagent_in/2026-10-19_x/a.cs', 'subagent_in/../docs/worklog.md')), 2, 'subagent_in/ 밖')
    expect('H4 Windows 절대 경로', h3('review_main', tag, good.replace('subagent_in/2026-10-19_x/a.cs:1-10', 'F:\\AI\\subagent_in\\x\\a.cs:1-44 (첨부 포함)')), 0)
    expect('H4 검색 기록 줄 (경로 없음)', h3('review_main', tag, good + '- Grep: 폴더 전체에서 `Tool` 사용처\n'), 0)
    expect('H4 검색 기록 줄 (폴더 안 경로)', h3('review_main', tag, good + '- Glob: subagent_in/2026-10-19_x/*.cs\n'), 0)
    expect('H4 검색 기록 줄 (폴더 밖 경로)', h3('review_main', tag, good + '- Grep: F:\\AI\\ToolWithCS\\docs 에서 Tool\n'), 2, 'subagent_in/ 밖')
    expect('H4 검색 줄 아닌 자유 문장', h3('review_main', tag, good + '- 폴더 전체를 훑어봄\n'), 2, 'subagent_in/ 밖')
    expect('H4 태그 없으면 형식 검사 안 함', h3('design_lite', '이유', '자유 형식'), 0)
    expect('H4 지적 없음', h3('review_main', tag, '## 읽은 파일\n- subagent_in/x\n'), 2, "'## 지적'")
    expect('H4 성능 리뷰 원문 형식', h3('review_main perf', tag, good), 0)
    expect('H4 성능 리뷰 요약 (안내에 절차 자리)', h3('review_main perf', tag, '## 지적\n- C1 요약'), 2, 'mode-steps.md "성능 리뷰"')
    # 2026-10-22 '## 비고' 칸: 읽은 파일 검사는 그대로, 비고는 경로 검사 안 함
    explain = '- 폴더 안에서 Grep으로 StepResult 정의를 찾았으나 없었다.\n'
    expect('H4 비고 칸의 설명 줄', h3('review_main', tag, good + '## 비고\n' + explain), 0)
    expect('H4 비고 칸의 폴더 밖 경로 (검사 대상 아님)', h3('review_main', tag, good + '## 비고\n- docs/worklog.md 는 받지 못함\n'), 0)
    expect('H4 읽은 파일의 설명 줄은 계속 막음 (10-22 실사용 차단 문구)', h3('review_main', tag, good + explain + '## 비고\n- 없음\n'), 2, 'subagent_in/ 밖')
    expect('H4 두 번째 읽은 파일 절의 폴더 밖 경로', h3('review_main', tag, good + '## 비고\n- 없음\n## 읽은 파일\n- docs/worklog.md:1-5\n'), 2, 'subagent_in/ 밖')
    # 검토형 서브에이전트 추가
    expect('H4 perf-reviewer 태그', h3('review_main perf', '[ownReview:perf-reviewer] 이유', good), 0)
    expect('H4 perf-reviewer 요약은 막음', h3('review_main perf', '[ownReview:perf-reviewer] 이유', '## 지적\n- C1 요약'), 2, 'perf-reviewer 결과 원문이 아니다')
    expect('H4 perf-reviewer 태그인데 kind 없음', h3('review_main', '[ownReview:perf-reviewer] 이유', good), 2, 'kind에 "perf"')
    both = good + '\n' + good
    expect('H4 두 서브에이전트 이어 붙임', h3('review_main', '[ownReview:self-reviewer+security-reviewer] 이유', both), 0)
    expect('H4 두 서브에이전트인데 결과 하나', h3('review_main', '[ownReview:self-reviewer+security-reviewer] 이유', good), 2, "'## 지적' 절이 1개")
    expect('H4 두 번째 결과의 폴더 밖 경로', h3('review_main', '[ownReview:self-reviewer+security-reviewer] 이유',
                                          good + '\n' + good.replace('subagent_in/2026-10-19_x/a.cs', 'docs/worklog.md')), 2, 'subagent_in/ 밖')
    expect('H4 모르는 서브에이전트', h3('review_main', '[ownReview:web-searcher] 이유', good), 2, '모른다')
    expect('H4 겹친 이름', h3('review_main', '[ownReview:self-reviewer+self-reviewer] 이유', both), 2, '두 번')
    # /self-review fffbc4440a 반영: 블록마다 원문 · 대소문자 · 들여쓴 제목
    expect('H4 둘째 결과가 요약', h3('review_main', '[ownReview:self-reviewer+security-reviewer] 이유', good + '\n## 지적\n- C1 요약\n'), 2, '2번째 결과')
    expect('H4 들여쓴 지적 줄은 절 아님', h3('review_main', '[ownReview:self-reviewer+security-reviewer] 이유', good + '## 비고\n  ## 지적\n'), 2, "'## 지적' 절이 1개")
    expect('H4 소문자 접두어도 검사', h3('review_main', '[ownreview:self-reviewer] 이유', '## 지적\n- C1 요약'), 2, '결과 원문이 아니다')
    expect('H4 대문자 이름 받음', h3('review_main', '[ownReview:Self-Reviewer] 이유', good), 0)
    expect('H4 빈 태그', h3('review_main', '[ownReview:] 이유', good), 2, '모른다')
    # 태그 빠짐 · '- ' 아닌 줄 (security-reviewer 7282089076 C10 · C11)
    expect('H4 review_main 태그 없는 ownReview', h3('review_main', '이유', good), 2, 'reason 맨 앞')
    expect('H4 태그 없는 서브에이전트 원문 (성능 리뷰)', h3('review_main perf', '이유', good), 2, '태그가 없다')
    expect('H4 성능 리뷰 태그 없는 지휘자 의견 (설계안)', h3('review_main perf', '이유', '설계안 검토: 할당 줄이기'), 0)
    expect('H4 성능 리뷰 태그 없는 지휘자 의견 제목', h3('review_main perf', '이유', '## 지휘자 의견\n- 할당 줄이기'), 0)
    expect("H4 성능 리뷰 태그 없는 요약('## 지적'만)", h3('review_main perf', '이유', '## 지적\n- C1 요약'), 2, '지휘자 의견')
    expect("H4 crash_main 지휘자 조사의 '## 지적'은 그대로", h3('crash_main', '이유', '## 지적\n- 의심 1'), 0)
    expect("H4 성능 리뷰 태그 없는 '# 지적'(h1)", h3('review_main perf', '이유', '# 지적\n- C1 요약'), 2, '지휘자 의견')
    expect("H4 읽은 파일의 번호 줄", h3('review_main', tag, good + '1. docs/worklog.md\n'), 2, "'- '로 시작하지 않는")
    expect('H4 읽은 파일의 맨 경로 줄', h3('review_main', tag, good + 'docs/worklog.md:1-5\n'), 2, "'- '로 시작하지 않는")
    expect('H4 변형 제목 읽은 파일 절도 검사', h3('review_main', tag, good + '## 읽은 파일 (추가)\n- docs/worklog.md:1-5\n'), 2, 'subagent_in/ 밖')
    expect('H4 태그 없는 변형 제목', h3('review_main perf', '이유', '## 지적\n- x\n## 읽은 파일 (추가)\n- subagent_in/x/a.cs\n'), 2, '태그가 없다')
    expect('H4 들여쓴 · ### 읽은 파일 절도 검사', h3('review_main', tag, good + '## 비고\n- 없음\n  ### 읽은 파일\n- docs/worklog.md:1-5\n'), 2, 'subagent_in/ 밖')
    # Codex 리뷰(sub_main) 결과 — 작업 폴더 기준 상대 경로 (2차 리뷰 9ea51e562a 뒤 결정)
    api = good.replace('subagent_in/2026-10-19_x/a.cs', 'Orchestration/src/a.cs')
    api_tag = '[ownReview:sub_main:self] 이유'
    expect('H4 Codex 리뷰 상대 경로', h3('review_main', api_tag, api), 0)
    expect('H4 Codex 리뷰 perf', h3('review_main perf', '[ownReview:sub_main:perf] 이유', api), 0)
    expect('H4 Codex 성능 리뷰 태그인데 kind=code', h3('review_main code', '[ownReview:sub_main:perf] 이유', api), 2, 'kind에 "perf"')
    expect('H4 Codex 리뷰 둘 이어 붙임', h3('review_main', '[ownReview:sub_main:self+sub_main:security] 이유', api + '\n' + api), 0)
    expect('H4 Codex 리뷰 요약은 막음', h3('review_main', api_tag, '## 지적\n- C1 요약'), 2, "'## 지적'부터")
    expect('H4 Codex 리뷰 절대 경로', h3('review_main', api_tag, api.replace('Orchestration/src/a.cs', 'C:\\Users\\x\\review_in\\a.cs')), 2, '상대 경로가 아닌')
    expect('H4 Codex 리뷰 / 로 시작', h3('review_main', api_tag, api.replace('Orchestration/src/a.cs', '/tmp/a.cs')), 2, '상대 경로가 아닌')
    expect('H4 Codex 리뷰 .. 로 나감', h3('review_main', api_tag, api.replace('Orchestration/src/a.cs', 'src/../../a.cs')), 2, '상대 경로가 아닌')
    expect('H4 Codex 리뷰 ~ 경로', h3('review_main', api_tag, api.replace('Orchestration/src/a.cs', '~/a.cs')), 2, '상대 경로가 아닌')
    expect('H4 Codex 리뷰 읽은 파일의 머리 줄', h3('review_main', api_tag, api + 'runId: abc\n'), 2, "'- '로 시작하지 않는")
    expect('H4 서브에이전트와 Codex 리뷰 섞음', h3('review_main', '[ownReview:self-reviewer+sub_main:security] 이유', good + '\n' + api), 2, '섞였다')
    expect('H4 옛 태그 이름은 새 이름을 알려 줌', h3('review_main', '[ownReview:sub_self] 이유', api), 2, 'sub_main:self')
    expect('H4 옛 이름 perf_main도 요약을 막음', h3('perf_main', '이유', '## 지적\n- C1 요약'), 2, '지휘자 의견')
    expect('H4 옛 이름 review_high도 태그가 있어야 함', h3('review_high', '이유', good), 2, 'reason 맨 앞')
    expect('H4 direction은 모름', h3('review_main', '[ownReview:sub_main:direction] 이유', api), 2, '모른다')
    expect('H4 서브에이전트 태그에 상대 경로는 계속 막음', h3('review_main', tag, api), 2, 'subagent_in/ 밖')

    # 나가는 글 (모든 모드) · diff는 파일로 (review_main · direction이 아닌 sub_main)
    def rm(mode: str, text: str, context=None) -> tuple[int, str]:
        ti = {**named(mode), 'input': text, 'reason': '이유'}
        if context is not None:
            ti['context'] = context
        return run('run_mode_guard.py', {'tool_name': 'mcp__hb-orchestration__run_mode', 'tool_input': ti}, env)

    expect('나가는 글 사용자 폴더 경로', rm('design_lite', '로그: C:\\Users\\kim\\AppData\\Local\\HB_Chat\\x.log'), 2, '사용자 폴더 경로')
    expect('나가는 글 Git Bash 사용자 폴더', rm('crash_main', '스택: /c/Users/kim/proj/a.cs:12'), 2, '사용자 폴더 경로')
    expect('나가는 글 비밀 값', rm('research_main', 'key=sk-' + 'Z' * 30), 2, '비밀')
    expect('나가는 글 가짜 값 표식도 막음', rm('design_lite', 'sk-abcdefghijklmnopqrstu'), 2, '비밀')
    expect('나가는 글 작업 경로는 통과', rm('design_lite', '대상 F:\\AI\\ToolWithCS\\Orchestration\\a.cs'), 0)
    expect('나가는 글 환경 변수 꼴은 통과', rm('design_lite', '데이터 폴더 기본값은 %LOCALAPPDATA%\\HB_Chat'), 0)
    expect('나가는 글 @추가 루트는 통과', rm('sub_main self', '중심: @orch/src/Foo.cs', [{'path': '@orch/src/Foo.cs', 'startLine': 1, 'endLine': 9}]), 0)
    os.makedirs(os.path.join(tmp, '.claude'), exist_ok=True)
    open(os.path.join(tmp, '.claude', 'share_guard.local.txt'), 'w', encoding='utf-8').write('# 사내 이름\nAcmeInternal\n')
    expect('나가는 글 프로젝트 패턴', rm('design_lite', 'AcmeInternal 서버 구조'), 2, '프로젝트 패턴')
    open(os.path.join(tmp, '.claude', 'share_guard.local.txt'), 'a', encoding='utf-8').write('allow: ^AcmeInternal-공개$\n')
    expect('나가는 글 프로젝트 패턴 allow 예외', rm('design_lite', 'AcmeInternal-공개 서버 구조'), 0)
    expect('나가는 글 allow 밖은 그대로 막음', rm('design_lite', 'AcmeInternal-비공개 서버 구조'), 2, '프로젝트 패턴')
    os.remove(os.path.join(tmp, '.claude', 'share_guard.local.txt'))
    hunk = 'diff --git a/x.cs b/x.cs\n--- a/x.cs\n+++ b/x.cs\n@@ -1,2 +1,3 @@\n+a\n'
    expect('diff 본문 sub_main', rm('sub_main', '의도: x\n' + hunk), 2, 'diff 본문')
    expect('diff 본문 옛 이름 sub_security', rm('sub_security', '의도: x\n' + hunk), 2, 'diff 본문')
    expect('diff 본문 sub_main direction은 대상 아님', rm('sub_main direction', hunk), 0)
    expect('diff 본문 성능 리뷰', rm('review_main perf', '@@ -10 +10,2 @@\n+b'), 2, 'diff 본문')
    expect('diff 본문 design_lite는 대상 아님', rm('design_lite', hunk), 0)
    expect('diff 글자를 설명한 줄은 통과', rm('sub_main self', '변경은 `diff --git` 파일로 첨부'), 0)
    first = {'path': 'review_tmp/2026-11-07_x.diff', 'startLine': 1, 'endLine': 40}
    other = {'path': 'src/a.cs', 'startLine': 1, 'endLine': 9}
    expect('.diff 첫 항목', rm('sub_main self', '의도: x', [first, other]), 0)
    expect('.diff 둘째 항목', rm('sub_main self', '의도: x', [other, first]), 2, '첫 항목')
    expect('.diff 없음', rm('sub_main security', '의도: x', [other]), 0)
    expect('context가 JSON 글', rm('sub_main perf', '의도: x', json.dumps([other, first])), 2, '첫 항목')
finally:
    remove_tree(tmp)

# ── H6 subagent_input_guard ──
proj6 = tempfile.mkdtemp(prefix='h6-')
try:
    env6 = dict(os.environ, CLAUDE_PROJECT_DIR=proj6)
    run_dir = os.path.join(proj6, 'subagent_in', '2026-10-27_x')
    os.makedirs(os.path.join(run_dir, 'src', 'deep'))
    open(os.path.join(run_dir, 'src', 'a.cs'), 'w').close()

    # CLAUDE.md 검사는 서브에이전트 종류와 상관없다 — 입력 준비물 검사(검토형)는 아래 따로
    def h6(prompt, tool: str = 'Agent', agent: str = 'general-purpose') -> tuple[int, str]:
        return run('subagent_input_guard.py', {'tool_name': tool, 'tool_input': {'subagent_type': agent, 'prompt': prompt}}, env6)

    def put(rel: str, is_dir: bool = False) -> str:
        p = os.path.join(proj6, rel)
        os.makedirs(p) if is_dir else open(p, 'w').close()
        return p

    win = f'폴더: {run_dir}\\ (이 폴더 안만 읽는다)\n대상: src/a.cs'
    rel = '폴더: `subagent_in/2026-10-27_x/`\n대상: src/a.cs:1-10'
    expect('H6 깨끗한 폴더 (Windows 경로)', h6(win), 0)
    expect('H6 깨끗한 폴더 (상대 경로)', h6(rel), 0)
    expect('H6 subagent_in 언급 없음', h6('웹에서 X를 찾아 요약'), 0)
    expect('H6 자리표시 <실행>만', h6('`subagent_in/<실행>/` 밖은 읽지 않는다'), 0)
    expect('H6 없는 실행 폴더', h6('폴더: subagent_in/없는폴더/'), 0)
    expect('H6 이름 바꾼 CLAUDE.md.txt', (put('subagent_in/2026-10-27_x/CLAUDE.md.txt'), h6(win))[1], 0)
    for name, rel_path, is_dir in [('CLAUDE.md', 'subagent_in/2026-10-27_x/CLAUDE.md', False),
                                   ('소문자 claude.md', 'subagent_in/2026-10-27_x/src/claude.md', False),
                                   ('깊은 곳', 'subagent_in/2026-10-27_x/src/deep/CLAUDE.md', False),
                                   ('CLAUDE.local.md', 'subagent_in/2026-10-27_x/CLAUDE.local.md', False),
                                   ('.claude 폴더', 'subagent_in/2026-10-27_x/.claude', True),
                                   ('subagent_in 바로 아래', 'subagent_in/CLAUDE.md', False)]:
        p = put(rel_path, is_dir)
        expect(f'H6 막음 {name} (Windows 경로)', h6(win), 2, '[입력 차단]')
        expect(f'H6 막음 {name} (상대 경로)', h6(rel), 2, 'CLAUDE.md.txt' if 'subagent_in/2026' in rel_path else '[입력 차단]')
        os.rmdir(p) if is_dir else os.remove(p)
    if os.name == 'nt':
        put('subagent_in/2026-10-27_x/CLAUDE.md')
        gb = '/' + proj6[0].lower() + proj6[2:].replace('\\', '/')
        expect('H6 Git Bash 경로', h6(f'폴더: {gb}/subagent_in/2026-10-27_x/'), 2, '[입력 차단]')
        os.remove(os.path.join(run_dir, 'CLAUDE.md'))
    # /self-review security 78e1a3aaca C1 · C2: 경로 해석이 빗나가도 subagent_in/ 전체를 검사한다
    p = put('subagent_in/2026-10-27_x/CLAUDE.md')
    for name, prompt in [('붙여 쓴 콜론', '폴더:subagent_in/2026-10-27_x/'), ('path= 꼴', 'path=subagent_in/2026-10-27_x'),
                         ('대소문자', f'폴더: {proj6}\\Subagent_In\\2026-10-27_x\\'), ('한국어 조사', 'subagent_in/2026-10-27_x에서 읽는다'),
                         ('자리표시만', '`subagent_in/<실행>/` 안만 읽는다'), ('띄어 쓴 설명', 'subagent_in 폴더의 2026-10-27_x')]:
        expect(f'H6 해석 빗나가도 막음 {name}', h6(prompt), 2, '[입력 차단]')
    os.remove(p)
    other = put('subagent_in/2026-10-26_old', True)
    put('subagent_in/2026-10-26_old/CLAUDE.md')
    expect('H6 다른 실행 폴더의 CLAUDE.md도 막음', h6(win), 2, '2026-10-26_old')
    shutil.rmtree(other)
    expect('H6 SendMessage 이어 부르기 (깨끗)', run('subagent_input_guard.py', {'tool_name': 'SendMessage', 'tool_input': {'to': 'a1', 'message': rel}}, env6), 0)
    p = put('subagent_in/2026-10-27_x/CLAUDE.md')
    expect('H6 SendMessage 이어 부르기 (CLAUDE.md)', run('subagent_input_guard.py', {'tool_name': 'SendMessage', 'tool_input': {'to': 'a1', 'message': rel}}, env6), 2, '[입력 차단]')
    expect('H6 SendMessage 언급 없음', run('subagent_input_guard.py', {'tool_name': 'SendMessage', 'tool_input': {'to': 'peer', 'message': '테스트 끝났어'}}, env6), 0)
    os.remove(p)
    # C3: 폴더 링크 · 정션은 안을 볼 수 없으니 막는다 (Python 3.10 os.walk는 정션 안으로 들어감)
    outside = tempfile.mkdtemp(prefix='h6-out-')
    open(os.path.join(outside, 'CLAUDE.md'), 'w').close()
    link = os.path.join(run_dir, 'linked')
    made = False
    if os.name == 'nt':
        made = subprocess.run(['cmd', '/c', 'mklink', '/J', link, outside], capture_output=True).returncode == 0
    else:
        os.symlink(outside, link, target_is_directory=True)
        made = True
    if made:
        expect('H6 폴더 링크 · 정션 막음', h6(win), 2, '링크')
        os.rmdir(link) if os.name == 'nt' else os.remove(link)
    else:
        expect('H6 정션 만들기 (시험 준비)', (1, 'mklink /J 실패'), 0)
    shutil.rmtree(outside, ignore_errors=True)
    expect('H6 Task 이름', h6(rel, tool='Task'), 0)
    expect('H6 .. 로 밖', h6('폴더: subagent_in/../docs/'), 2, '밖이다')
    expect('H6 다른 프로젝트의 subagent_in', h6('폴더: F:\\Other\\subagent_in\\x\\' if os.name == 'nt' else '폴더: /other/subagent_in/x/'), 2, '밖이다')
    expect('H6 비슷한 낱말은 경로 아님', h6('not_subagent_in/x 와 subagent_inbox'), 0)
    # 문자열이 아닌 prompt는 JSON 글로 바꿔 언급을 찾는다 (형식이 바뀌어도 놓치지 않게)
    expect('H6 prompt가 문자열 아님 (언급 없음)', run('subagent_input_guard.py', {'tool_name': 'Agent', 'tool_input': {'prompt': ['x']}}, env6), 0)
    p = put('subagent_in/2026-10-27_x/CLAUDE.md')
    expect('H6 prompt가 문자열 아님 (언급 있음)', run('subagent_input_guard.py', {'tool_name': 'Agent', 'tool_input': {'prompt': {'folder': 'subagent_in/2026-10-27_x'}}}, env6), 2, '[입력 차단]')
    os.remove(p)
    expect('H6 깨진 입력은 막음', (lambda r: (r.returncode, r.stderr.decode('utf-8', 'replace')))(subprocess.run([sys.executable, '-I', os.path.join(HERE, 'subagent_input_guard.py')], input=b'{', capture_output=True, env=env6)), 2)
    # 입력 준비물: 리뷰 지침 · 실수 목록 사본
    expect('H6 self-reviewer 지침 없음', h6(rel, agent='self-reviewer'), 2, 'REVIEW_GUIDELINES.md')
    expect('H6 perf-reviewer 지침 없음 (Windows 경로)', h6(win, agent='perf-reviewer'), 2, 'REVIEW_GUIDELINES.md')
    expect('H6 self-reviewer 폴더 언급 없음', h6('대상: src/a.cs', agent='self-reviewer'), 2, '폴더가 없다')
    expect('H6 self-reviewer 없는 폴더', h6('폴더: subagent_in/없는폴더/', agent='self-reviewer'), 2, '폴더가 없다')
    put('subagent_in/2026-10-27_x/REVIEW_GUIDELINES.md')
    expect('H6 self-reviewer 지침 있음', h6(rel, agent='self-reviewer'), 0)
    expect('H6 SendMessage는 준비물 안 봄', run('subagent_input_guard.py', {'tool_name': 'SendMessage', 'tool_input': {'to': 'a1', 'message': '대상: x'}}, env6), 0)
    os.makedirs(os.path.join(proj6, '.claude', 'mistakes'))
    mk = os.path.join(proj6, '.claude', 'mistakes', 'self-reviewer.md')
    open(mk, 'w', encoding='utf-8').write('# self-reviewer 실수\n<!--\n- 주석 안 예시\n-->\n')
    expect('H6 실수 목록이 주석뿐', h6(rel, agent='self-reviewer'), 0)
    open(mk, 'a', encoding='utf-8').write('- 하지 말 것 → 대신 할 것 (2026-11-07, 시험)\n')
    expect('H6 실수 목록 사본 없음', h6(rel, agent='self-reviewer'), 2, '_SUBAGENT_MISTAKES.md')
    put('subagent_in/2026-10-27_x/_SUBAGENT_MISTAKES.md')
    expect('H6 실수 목록 사본 있음', h6(rel, agent='self-reviewer'), 0)
    open(os.path.join(proj6, '.claude', 'mistakes', 'direction-reviewer.md'), 'w', encoding='utf-8').write('- 항목 (2026-11-07, 시험)\n')
    os.makedirs(os.path.join(proj6, 'subagent_in', '2026-11-07_d'))
    expect('H6 direction 실수 사본 없음 (지침은 안 봄)', h6('폴더: subagent_in/2026-11-07_d/', agent='direction-reviewer'), 2, '_SUBAGENT_MISTAKES.md')
    expect('H6 direction 폴더 언급 없음은 통과', h6('요청 원문과 계획서', agent='direction-reviewer'), 0)
    # web-searcher 위임 메시지: 비밀 · 사용자 폴더 경로
    expect('H6 web-searcher 사용자 폴더 경로', h6('C:\\Users\\kim\\AppData\\x 크래시 원인 검색', agent='web-searcher'), 2, '사용자 폴더 경로')
    expect('H6 web-searcher 비밀 값', h6('키 sk-' + 'Q' * 24 + ' 로 된 오류', agent='web-searcher'), 2, '비밀')
    expect('H6 web-searcher 보통 검색', h6('Unity 6 IL2CPP NullReferenceException in Addressables 사례, 범위: 2025~', agent='web-searcher'), 0)
    expect('H6 web-searcher 환경 변수 꼴 경로', h6('%LOCALAPPDATA%\\Unity 로그 위치 문서', agent='web-searcher'), 0)
    expect('H6 web-searcher WSL 사용자 폴더', h6('/mnt/c/Users/kim/x.log 오류', agent='web-searcher'), 2, '사용자 폴더 경로')
    expect('H6 web-searcher UNC 사용자 폴더', h6('\\\\localhost\\c$\\Users\\kim\\x.log 오류', agent='web-searcher'), 2, '사용자 폴더 경로')
    expect('H6 SendMessage 사용자 폴더 경로', run('subagent_input_guard.py', {'tool_name': 'SendMessage', 'tool_input': {'to': 'a1', 'message': 'C:\\Users\\kim\\AppData\\x 로 다시 찾아봐'}}, env6), 2, 'SendMessage')
    expect('H6 SendMessage 보통 글', run('subagent_input_guard.py', {'tool_name': 'SendMessage', 'tool_input': {'to': 'a1', 'message': 'Unity 6 사례를 더 찾아봐'}}, env6), 0)
    expect('H6 general-purpose 첫 위임의 사용자 경로는 안 봄', h6('C:\\Users\\kim\\.claude\\projects 기록을 집계', agent='general-purpose'), 0)
finally:
    remove_tree(proj6)

# ── H7 habit_guard ──
# (가) 백슬래시 코드: 셸 종류와 상관없이 돈다. (나) cd: Windows 경로 기준이라 Windows에서만.
ROOT7 = 'F:\\AI\\Proj' if os.name == 'nt' else '/proj'
KEEP7 = 'CLAUDE_BASH_MAINTAIN_PROJECT_WORKING_DIR'
env7 = dict({k: v for k, v in os.environ.items() if k != KEEP7}, CLAUDE_PROJECT_DIR=ROOT7, LOCALAPPDATA='C:\\Users\\x\\AppData\\Local', TEMP='C:\\Users\\x\\AppData\\Local\\Temp')


def h7(cmd: str, tool: str = 'Bash', cwd: str | None = ROOT7, env: dict | None = None) -> tuple[int, str]:
    payload = {'tool_name': tool, 'tool_input': {'command': cmd}}
    if cwd is not None:
        payload['cwd'] = cwd
    return run('habit_guard.py', payload, env or env7)


expect('H7 따옴표 heredoc은 그대로 간다', h7("python -I - <<'EOF'\nprint('a\\nb', 'C:\\\\x')\nEOF"), 0)
expect('H7 따옴표 없는 heredoc의 백슬래시 두 개', h7("python -I - <<EOF\nprint('C:\\\\x')\nEOF"), 2, '[셸 습관 차단]')
expect('H7 python heredoc 백슬래시 없음', h7("python -I - <<'EOF'\nprint(1)\nEOF"), 0)
expect('H7 cat | python heredoc 백슬래시', h7("cat <<EOF | python -\nx = '\\\\t'\nEOF"), 2, '실행기')
expect('H7 bash heredoc 백슬래시', h7("bash <<EOF\necho a\\\\b\nEOF"), 2)
expect('H7 따옴표 없는 heredoc도 백슬래시 하나는 그대로', h7("python - <<EOF\nprint('\\n')\nEOF"), 0)
expect('H7 python -c 백슬래시 하나는 그대로', h7('python -c "print(\'a\\nb\')"'), 0)
expect('H7 python -c 큰따옴표의 백슬래시 두 개', h7('python -c "print(\'a\\\\b\')"'), 2, '-c')
expect("H7 python -c '…'는 그대로 간다", h7("python -c 'print(\"a\\\\b\")'"), 0)
expect("H7 python -c $'…'의 백슬래시 두 개", h7("python -c $'print(1) # \\\\'"), 2, '-c')
expect('H7 python -I -X utf8 -c 백슬래시', h7('python -I -X utf8 -c "print(\'\\\\t\')"'), 2)
expect('H7 "$( … )" 속 따옴표 heredoc은 그대로 간다', h7('python -c "$(cat <<\'EOF\'\nprint(\'a\\\\b\')\nEOF\n)"'), 0)
expect('H7 python -c와 커밋 메시지 "$(cat <<\'EOF\' …)"', h7('python -c \'print(1)\' && git commit -m "$(cat <<\'EOF\'\nC:\\\\x\nEOF\n)"'), 0)
expect('H7 "$( … )" 밖의 백슬래시 두 개', h7('python -c "$(echo)print(\'a\\\\b\')"'), 2, '-c')
expect('H7 "$( … )" 속 큰따옴표의 백슬래시 두 개', h7('python -c "$(echo "a\\\\b")"'), 2, '-c')
expect('H7 묶음 뒤 python -c 백슬래시', h7('ls && python -c "import re; re.compile(\'\\\\d\')"'), 2)
expect('H7 python -c 백슬래시 없음', h7('python -c "print(1)"'), 0)
expect('H7 node -e 백슬래시', h7('node -e "console.log(\'a\\\\n\')"'), 2)
expect('H7 python 스크립트 실행', h7('python -I F:/x/run.py "C:\\in.txt"'), 0)
expect('H7 따옴표 heredoc으로 코드 파일 쓰기', h7("cat > /f/x/a.py <<'EOF'\ns = 'C:\\\\x'\nEOF"), 0)
expect('H7 cat으로 코드 파일 쓰기', h7("cat > /f/x/a.py <<EOF\ns = 'C:\\\\x'\nEOF"), 2, '코드 파일')
expect('H7 cat heredoc | tee 코드 파일', h7("cat <<EOF | tee a.cs\nvar s = \"C:\\\\x\";\nEOF"), 2, '코드 파일')
expect('H7 작업 로그 heredoc 뒤 다른 명령의 .py 쓰기', h7("cat >> docs/worklog.md <<'EOF'\n- F:\\AI\\x\nEOF\ngit show HEAD:a.py > b.py"), 0)
expect('H7 작업 로그 heredoc 백슬래시',h7("cat >> docs/worklog.md <<'EOF'\n- 경로 F:\\AI\\x\nEOF"), 0)
expect('H7 git commit heredoc 백슬래시', h7("git commit -F - <<'EOF'\nfix C:\\x path\nEOF"), 0)
expect('H7 cat heredoc 뒤 git add', h7("cat > docs/a.md <<'EOF'\nF:\\AI\nEOF\ngit add docs/a.md"), 0)
expect('H7 grep 인자의 py 낱말', h7("cat <<'EOF' | grep py\nC:\\x\nEOF"), 0)
expect('H7 PS here-string → python', h7("$c = @'\nprint('a\\n')\n'@\n$c | python -", tool='PowerShell'), 2)
expect('H7 PS here-string 커밋 메시지', h7("git commit -m @'\nfix C:\\x\n'@", tool='PowerShell'), 0)
expect('H7 PS here-string 작업 로그', h7("@'\n- F:\\AI\\x\n'@ | Add-Content docs/worklog.md", tool='PowerShell'), 0)
expect('H7 PS python -c 백슬래시', h7('python -c "print(\'\\n\')"', tool='PowerShell'), 2)
expect('H7 PS 코드 파일로 Set-Content', h7("@'\nx = '\\n'\n'@ | Set-Content -Path a.py", tool='PowerShell'), 2, '코드 파일')
expect('H7 다른 도구는 무시', run('habit_guard.py', {'tool_name': 'Read', 'tool_input': {}}, env7), 0)
expect('H7 깨진 입력은 막음', (lambda r: (r.returncode, r.stderr.decode('utf-8', 'replace')))(subprocess.run([sys.executable, '-I', os.path.join(HERE, 'habit_guard.py')], input=b'{', capture_output=True, env=env7)), 2)

if os.name == 'nt':
    SUB7 = 'F:\\AI\\Proj\\src'
    expect('H7 cd 상대 하위', h7('cd docs && ls'), 2, '하위 폴더')
    expect('H7 cd 절대 하위 (Git Bash)', h7('cd /f/AI/Proj/src && dotnet build'), 2)
    expect('H7 cd 하위 ; 묶음', h7('cd src; grep -n x y'), 2)
    expect('H7 cd 하위 단독', h7('cd src'), 2)
    keep7 = dict(env7, **{KEEP7: '1'})  # HB_Chat 방: 명령마다 셸 폴더가 되돌아온다
    expect('H7 폴더 되돌리기 켬: 하위 cd', h7('cd src && ls', env=keep7), 0)
    expect('H7 폴더 되돌리기 켬: PS 하위 cd', h7('Set-Location src; ls', tool='PowerShell', env=keep7), 0)
    expect('H7 폴더 되돌리기 켬: 풀 수 없는 cd', h7('S=src; cd $S && ls', env=keep7), 0)
    expect('H7 폴더 되돌리기 0은 막음', h7('cd src && ls', env=dict(env7, **{KEEP7: '0'})), 2, '하위 폴더')
    expect('H7 폴더 되돌리기 켬: cd 뒤 사용자용 앱은 막음', h7('cd Orchestration/HB_Chat && ./HB_Chat.bat', env=keep7), 2)
    expect('H7 폴더 되돌리기 켬: 풀 수 없는 cd 뒤 dotnet run은 막음', h7('cd $S && dotnet run', env=keep7), 2)
    expect('H7 폴더 되돌리기 켬: 백슬래시 코드는 막음', h7('cd src && python -c "print(\'\\\\n\')"', env=keep7), 2, '-c')
    expect('H7 서브셸 cd', h7('(cd docs && ls)'), 0)
    expect('H7 명령 치환 안 cd', h7('x=$(cd src && pwd); echo $x'), 0)
    expect('H7 bash -c 안 cd', h7('bash -c "cd src && ls"'), 0)
    expect('H7 밖 cd /tmp', h7('cd /tmp && ls'), 0)
    expect('H7 다른 드라이브', h7('cd /c/Users/x && ls'), 0)
    expect('H7 하위에서 루트로 돌아감', h7('cd /f/AI/Proj', cwd=SUB7), 0)
    expect('H7 하위에서 cd 없음', h7('ls', cwd=SUB7), 0)
    expect('H7 하위에서 다른 하위로', h7('cd ../docs && ls', cwd=SUB7), 2)
    expect('H7 하위에서 갔다가 돌아옴', h7('cd /f/AI/Proj/docs && ls && cd /f/AI/Proj/src', cwd=SUB7), 0)
    expect('H7 갔다가 루트로', h7('cd src && make && cd /f/AI/Proj'), 0)
    expect('H7 ~ 밖', h7('cd ~/.claude/projects && ls'), 0)
    expect('H7 인자 없는 cd', h7('cd'), 0)
    expect('H7 환경 변수 밖', h7('cd "$LOCALAPPDATA/Temp" && ls'), 0)
    expect('H7 환경 변수가 하위', h7('cd "$CLAUDE_PROJECT_DIR/src"'), 2, '하위 폴더')
    expect('H7 셸 변수는 못 풂', h7('S=/f/AI/Proj/src; cd $S && ls'), 2, '풀 수 없다')
    expect('H7 같은 이름 환경 변수도 대입하면 못 풂', h7('LOCALAPPDATA=/f/AI/Proj; cd $LOCALAPPDATA'), 2, '풀 수 없다')
    expect('H7 cd -', h7('cd -'), 2, '풀 수 없다')
    expect('H7 pushd popd 짝', h7('pushd src && make && popd'), 0)
    expect('H7 pushd만', h7('pushd src && make'), 2)
    expect('H7 git -C', h7('git -C src status'), 0)
    expect('H7 if 안 cd 하위', h7('if true; then cd src; fi'), 2)
    expect('H7 if 안 cd 밖', h7('if true; then cd /tmp; fi'), 0)
    expect('H7 heredoc 본문의 cd 글자', h7("cat >> docs/a.md <<'EOF'\ncd src && ls\nEOF"), 0)
    expect('H7 따옴표 없는 heredoc 본문의 cd 글자', h7("cat >> docs/a.md <<EOF\ncd src\nEOF"), 0)
    expect('H7 따옴표 안 cd 글자', h7('echo "cd src && ls"'), 0)
    expect('H7 주석의 cd', h7('ls # cd src'), 0)
    expect('H7 ${#x} 뒤 cd도 봄', h7('a=(1 2); echo ${#a}; cd src'), 2)
    expect('H7 cwd 없이 상대 cd', h7('cd src', cwd=None), 2, '셸 현재 폴더를 몰라')
    expect('H7 cwd 없이 절대 밖 cd', h7('cd /tmp', cwd=None), 0)
    expect('H7 CLAUDE_PROJECT_DIR 없음', h7('cd src', env={k: v for k, v in env7.items() if k != 'CLAUDE_PROJECT_DIR'}), 2, 'CLAUDE_PROJECT_DIR')
    expect('H7 PS Set-Location 하위', h7('Set-Location src; Get-ChildItem', tool='PowerShell'), 2, '하위 폴더')
    expect('H7 PS cd 절대 하위', h7('cd F:\\AI\\Proj\\src', tool='PowerShell'), 2)
    expect('H7 PS -Path 하위', h7('Set-Location -Path src', tool='PowerShell'), 2)
    expect('H7 PS $env 밖', h7('Set-Location $env:TEMP', tool='PowerShell'), 0)
    expect('H7 PS 셸 변수 못 풂', h7('$d = "src"; Set-Location $d', tool='PowerShell'), 2, '풀 수 없다')
    expect('H7 PS Push/Pop 짝', h7('Push-Location src; dotnet build; Pop-Location', tool='PowerShell'), 0)
    expect('H7 PS 드라이브 상대 \\', h7('cd \\Windows', tool='PowerShell'), 0)
    expect('H7 PS 공급자 경로', h7('Set-Location HKCU:\\Software', tool='PowerShell'), 0)
    expect('H7 PS 스크립트 블록 안 cd', h7('& { Set-Location src }', tool='PowerShell'), 2)
    expect('H7 PS 하위에서 루트로', h7('Set-Location F:\\AI\\Proj', tool='PowerShell', cwd=SUB7), 0)

# (다) 사용자용 HB 앱 실행 · (라) Sync -Force — 명령 자리만
CHAT = '/f/AI/X/HB_Chat/src/HB.Chat'
DASH = 'F:\\AI\\X\\HB_Orchestration\\src\\HB.Orchestration.Dashboard'
expect('H7 HB_Chat.bat', h7('/f/AI/X/HB_Chat/HB_Chat.bat'), 2, '사용자용')
expect('H7 cmd /c HB_Chat_Desktop.bat', h7('cmd /c F:\\AI\\X\\HB_Chat\\HB_Chat_Desktop.bat'), 2, '사용자용')
expect('H7 PS Start-Process 데스크톱 exe', h7("Start-Process -FilePath 'F:\\AI\\X\\bin\\HB.Chat.Desktop.exe'", tool='PowerShell'), 2, '사용자용')
expect('H7 dotnet run 데스크톱', h7('dotnet run --project /f/AI/X/HB_Chat/src/HB.Chat.Desktop'), 2, '데스크톱')
expect('H7 HB_Orchestration.bat dashboard', h7('/f/AI/X/HB_Orchestration/HB_Orchestration.bat dashboard'), 2, '대시보드')
expect('H7 HB_Orchestration.bat 메뉴', h7('cmd /c F:\\AI\\X\\HB_Orchestration\\HB_Orchestration.bat'), 2, '메뉴')
expect('H7 HB_Orchestration.bat all', h7('HB_Orchestration.bat all', tool='PowerShell'), 2)
expect('H7 HB_Orchestration.bat publish', h7('echo Y| /f/AI/X/HB_Orchestration/HB_Orchestration.bat publish'), 0)
expect('H7 대시보드 5290', h7(f'dotnet run --project {DASH} --no-build -- --urls http://localhost:5290', tool='PowerShell'), 2, '사용자 포트')
expect('H7 대시보드 urls 없음', h7(f'dotnet run --project {DASH}', tool='PowerShell'), 2, '--urls 없이')
expect('H7 대시보드 시험 포트', h7(f'dotnet run --project {DASH} -c Release --urls http://localhost:5299', tool='PowerShell'), 0)
expect('H7 대시보드 exe 5280', h7('./HB.Orchestration.Dashboard.exe --Urls http://localhost:5280'), 2, '사용자 포트')
expect('H7 대시보드 exe 시험 포트', h7('/f/AI/X/bin/HB.Orchestration.Dashboard.exe --Urls http://localhost:5299 --contentRoot /f/AI/X'), 0)
expect('H7 HB.Chat 현재 폴더 run 포트 없음', h7(f'( cd {CHAT} && dotnet run -c Debug --no-build )'), 2, '--urls 없이')
expect('H7 HB.Chat DataDir 없음', h7(f'dotnet run --project {CHAT} -- --Urls=http://localhost:5297'), 2, 'DataDir')
expect('H7 HB.Chat 시험 서버', h7(f'( cd {CHAT} && S=/c/Users/x/AppData/Local/Temp/t && dotnet run -c Debug --no-build -- --Urls=http://localhost:5291 "--Chat:DataDir=$S/data" )'), 0)
expect('H7 HB.Chat 환경 변수 DataDir', h7(f'Chat__DataDir=/tmp/d dotnet run --project {CHAT} -- --urls=http://localhost:5291'), 0)
expect('H7 HB.Chat ASPNETCORE_URLS 5290', h7(f'ASPNETCORE_URLS=http://localhost:5290 Chat__DataDir=/tmp/d dotnet run --project {CHAT}'), 2, '사용자 포트')
expect('H7 HB.Chat exe 시험 서버', h7('F:\\AI\\X\\bin\\HB.Chat.exe --urls http://localhost:5293 --Chat:DataDir=C:\\t', tool='PowerShell'), 0)
expect('H7 cmd /c 안 dotnet run', h7(f'cmd /c "dotnet run --project {CHAT}"'), 2, '--urls 없이')
expect('H7 dotnet build HB.Chat', h7(f'dotnet build {CHAT} -c Release'), 0)
expect('H7 dotnet test HB.Chat', h7('dotnet test /f/AI/X/HB_Chat/tests/HB.Chat.Tests'), 0)
expect('H7 dotnet run 다른 프로젝트', h7('dotnet run --project /f/AI/X/tools/Show -- a b'), 0)
expect('H7 dotnet run 파일 앱', h7('dotnet run show.cs -- src/a.cs', cwd='C:\\Users\\x\\AppData\\Local\\Temp\\idx'), 0)
expect('H7 bat 읽기', h7('cat /f/AI/X/HB_Chat/HB_Chat.bat; grep -n 5290 /f/AI/X/HB_Chat/HB_Chat.bat'), 0)
expect('H7 작업 로그 heredoc 속 실행 글', h7(f"cat >> docs/a.md <<'EOF'\ndotnet run --project {CHAT} -- --urls http://localhost:5290\nHB_Chat.bat\nEOF"), 0)
expect('H7 따옴표 속 실행 글', h7('git commit -m "HB_Chat.bat 고침 · dotnet run 5290"'), 0)
SYNC = 'F:\\AI\\X\\tools\\Sync-ProjectFiles.ps1'
expect('H7 Sync -Force', h7(f'powershell -ExecutionPolicy Bypass -File {SYNC} -UnityProject F:\\AI\\T -Apply -Force'), 2, '-Force')
expect('H7 Sync & -force', h7(f"& '{SYNC}' -All -Apply -force", tool='PowerShell'), 2, '-Force')
expect('H7 Sync 줄임 -Fo', h7(f'powershell -File {SYNC} -Apply -Fo'), 2)
expect('H7 Sync -Force:$true', h7(f'& {SYNC} -Apply -Force:$true', tool='PowerShell'), 2)
expect('H7 Sync 긴 대시 –Force', h7(f'& {SYNC} -Apply –Force', tool='PowerShell'), 2)
expect('H7 Sync -Force:$false', h7(f'& {SYNC} -Apply -Force:$false', tool='PowerShell'), 0)
expect('H7 Sync -All 비교', h7(f'powershell -ExecutionPolicy Bypass -File {SYNC} -All'), 0)
expect('H7 Sync -Apply', h7(f'powershell -File {SYNC} -UnityProject F:\\AI\\T -Apply'), 0)
expect('H7 Sync 글 grep -Force', h7(f"grep -n -- '-Force' {SYNC}"), 0)
# /cross-review 2cb5d051ff 반영: 감싸개 · 본문 · 형식
DESK = 'F:\\AI\\X\\HB_Chat\\src\\HB.Chat.Desktop'
expect('H7 powershell.exe -File Sync -Force', h7(f"powershell.exe -ExecutionPolicy Bypass -File '{SYNC}' -UnityProject F:\\T -Apply -Force"), 2, '-Force')
expect('H7 cmd.exe /c HB_Chat.bat', h7("cmd.exe /c 'F:\\AI\\X\\HB_Chat\\HB_Chat.bat'"), 2, '사용자용')
expect('H7 powershell -Command 속 & Sync -Force', h7(f'powershell -Command "& \'{SYNC}\' -Apply -Force"'), 2, '-Force')
expect('H7 bash -c 속 bat', h7("bash -c '/f/AI/X/HB_Chat/HB_Chat.bat'"), 2, '사용자용')
expect('H7 iex 속 dotnet run', h7(f'iex "dotnet run --project {DESK}"', tool='PowerShell'), 2, '데스크톱')
expect('H7 env 뒤 dotnet run', h7(f'env FOO=1 dotnet run --project {CHAT}'), 2, '--urls 없이')
expect('H7 nohup dotnet run', h7(f'nohup dotnet run --project {CHAT} &'), 2, '--urls 없이')
expect('H7 Start-Process -ArgumentList 한 덩어리', h7(f"Start-Process dotnet -ArgumentList 'run --project {DESK}'", tool='PowerShell'), 2, '데스크톱')
expect('H7 Start-Process -ArgumentList 쉼표', h7(f"Start-Process dotnet -ArgumentList 'run','--project','{DESK}'", tool='PowerShell'), 2, '데스크톱')
expect('H7 bash heredoc 본문 속 bat', h7("bash <<'EOF'\n/f/AI/X/HB_Chat/HB_Chat.bat\nEOF"), 2, '사용자용')
expect('H7 here-string | powershell -Command -', h7("@'\ndotnet run --project F:/AI/X/HB_Chat/src/HB.Chat.Desktop\n'@ | powershell -Command -", tool='PowerShell'), 2, '데스크톱')
expect('H7 확장자 없는 HB_Chat', h7('cmd /c F:\\AI\\X\\HB_Chat\\HB_Chat', tool='PowerShell'), 2, '사용자용')
expect('H7 감싸개 폴더 인자는 대상 아님 (cmd dir)', h7('cmd /c dir F:\\AI\\X\\Orchestration\\HB_Orchestration', tool='PowerShell'), 0)
expect('H7 감싸개 폴더 인자는 대상 아님 (-File 뒤 인자)', h7('powershell -File build.ps1 -Root F:\\AI\\X\\HB_Orchestration', tool='PowerShell'), 0)
expect('H7 Start-Process explorer 폴더', h7(f"Start-Process explorer '{DESK}'", tool='PowerShell'), 0)
expect('H7 powershell -EncodedCommand', h7('powershell -EncodedCommand ZABpAHIA'), 2, 'EncodedCommand')
expect('H7 --urls 여러 번 (마지막 5290)', h7(f'dotnet run --project {DASH} --urls http://localhost:5299 --urls http://localhost:5290', tool='PowerShell'), 2, '사용자 포트')
expect('H7 --urls :05290', h7(f'dotnet run --project {DASH} --urls http://localhost:05290', tool='PowerShell'), 2, '사용자 포트')
expect('H7 ASPNETCORE_URLS만은 근거 아님', h7(f'ASPNETCORE_URLS=http://localhost:5299 dotnet run --project {DASH}'), 2, '--urls 없이')
expect('H7 다른 조각의 ASPNETCORE_URLS', h7(f'ASPNETCORE_URLS=http://localhost:5299 true; dotnet run --project {DASH}'), 2, '--urls 없이')
expect('H7 다른 조각의 Chat__DataDir', h7(f'export Chat__DataDir=/tmp/d; dotnet run --project {CHAT} -- --urls=http://localhost:5291'), 2, 'DataDir')
expect('H7 빈 --Chat:DataDir=', h7(f'dotnet run --project {CHAT} -- --urls=http://localhost:5299 --Chat:DataDir='), 2, 'DataDir')
expect('H7 --Chat:DataDir 값 따로', h7(f'dotnet run --project {CHAT} -- --urls=http://localhost:5299 --Chat:DataDir /tmp/d'), 0)
expect('H7 --project . (데스크톱 폴더)', h7('( cd /f/AI/X/HB_Chat/src/HB.Chat.Desktop && dotnet run --project . )'), 2, '데스크톱')
expect('H7 --project a/../HB.Chat.Desktop', h7('dotnet run --project /f/AI/X/HB_Chat/src/HB.Chat/../HB.Chat.Desktop'), 2, '데스크톱')
expect('H7 dotnet watch만', h7(f'dotnet watch --project {CHAT}'), 2, '--urls 없이')
expect('H7 dotnet 앱.dll', h7('dotnet /f/AI/X/bin/HB.Chat.dll'), 2, '--urls 없이')
expect('H7 dotnet exec 대시보드 시험 포트', h7('dotnet exec /f/AI/X/bin/HB.Orchestration.Dashboard.dll --urls http://localhost:5299'), 0)
expect('H7 dotnet run -p 프로젝트', h7(f'dotnet run -p {CHAT}'), 2, '--urls 없이')
expect('H7 dotnet run -p:속성은 프로젝트 아님', h7('dotnet run -p:Configuration=Release', cwd='C:\\Users\\x\\AppData\\Local\\Temp\\idx'), 0)
expect('H7 서브셸 변수 cd 뒤 dotnet run', h7('P=/f/AI/X/HB_Chat/src/HB.Chat; ( cd "$P" && dotnet run )'), 2, '풀 수 없어')
# 보안 재리뷰 5c04b8aca1 반영
expect('H7 bash -c 글 속 묶음 뒤 실행', h7("bash -c 'ls; /f/AI/X/HB_Chat/HB_Chat.bat'"), 2, '사용자용')
expect('H7 powershell -Command 글 속 묶음 뒤 Sync -Force', h7(f'powershell -Command "Get-Date; & \'{SYNC}\' -Apply -Force"'), 2, '-Force')
expect('H7 cmd /c 글 속 & 뒤 실행', h7('cmd /c "dir & F:\\AI\\X\\HB_Chat\\HB_Chat.bat"', tool='PowerShell'), 2, '사용자용')
expect('H7 감싸개 너무 깊음', h7('nohup env nohup env nohup env dotnet --info'), 2, '너무 깊게')
expect('H7 Start-Process -WorkingDirectory 데스크톱', h7(f"Start-Process dotnet -ArgumentList 'run' -WorkingDirectory '{DESK}'", tool='PowerShell'), 2, '데스크톱')
expect('H7 env -C 데스크톱', h7('env -C /f/AI/X/HB_Chat/src/HB.Chat.Desktop dotnet run'), 2, '데스크톱')
expect('H7 bash -c 글 속 cd 뒤 dotnet run', h7("bash -c 'cd /f/AI/X/HB_Chat/src/HB.Chat.Desktop && dotnet run'"), 2, '데스크톱')
expect('H7 -p 드라이브 경로', h7(f'dotnet run -p {DESK}', tool='PowerShell'), 2, '데스크톱')
expect('H7 -p 이름=값 속성은 프로젝트 아님', h7('dotnet run -p Configuration=Release', cwd='C:\\Users\\x\\AppData\\Local\\Temp\\idx'), 0)
expect('H7 powershell -enco 줄임', h7('powershell -enco ZABpAHIA'), 2, 'EncodedCommand')
expect('H7 powershell -ex Bypass는 EncodedCommand 아님', h7('powershell -ex Bypass -File build.ps1'), 0)

# ── commit_notice (PostToolUse) ──
repo9 = tempfile.mkdtemp(prefix='hb-notice-')
try:
    def g9(*args: str) -> None:
        subprocess.run(['git', '-C', repo9, *args], check=True, capture_output=True)

    def notice9(cmd: str, cwd: str = repo9, tool: str = 'Bash', event: str = 'PostToolUse') -> tuple[int, str]:
        payload = {'hook_event_name': event, 'tool_name': tool, 'tool_input': {'command': cmd}, 'cwd': cwd}
        r = subprocess.run([sys.executable, '-I', os.path.join(HERE, 'commit_notice.py')], input=json.dumps(payload, ensure_ascii=False).encode('utf-8'),
                           capture_output=True)
        return r.returncode, r.stdout.decode('utf-8', 'replace').strip()

    def commit9(rel: str, msg: str = 'x') -> None:
        p = os.path.join(repo9, rel)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        open(p, 'a', encoding='utf-8').write('x\n')
        g9('add', '-A')
        g9('-c', 'user.name=t', '-c', 'user.email=t@t', 'commit', '-q', '-m', msg)

    g9('init', '-q')
    commit9('Orch/tools/Sync-ProjectFiles.ps1')
    commit9('Orch/tools/sync-targets.local.txt')
    expect('알림 project-files 밖 커밋은 조용', (0, notice9('git commit -m x')[1] or 'empty'), 0, 'empty')
    commit9('Orch/project-files/.claude/scripts/한글.py')
    expect('알림 project-files 커밋 (따옴표 경로)', notice9('git add -A && git commit -q -F - <<\'EOF\'\nmsg\nEOF'), 0, "Sync-ProjectFiles.ps1' -All")
    out9 = notice9('git commit -m x')[1]
    expect('알림 파일 이름은 싣지 않고 개수만 · UTF-8', (0, 'ok' if '한글.py' not in out9 and '파일 1개' in out9 else out9), 0, 'ok')
    expect('알림 커밋 뒤 명령이 실패한 호출 (PostToolUseFailure)', notice9('git commit -m x; false', event='PostToolUseFailure'), 0, '"hookEventName": "PostToolUseFailure"')
    expect('알림 git -C', notice9(f'git -C "{repo9}" commit -m x', cwd=tempfile.gettempdir()), 0, '[커밋 알림]')
    expect('알림 PowerShell', notice9('git commit -m x', tool='PowerShell'), 0, '[커밋 알림]')
    away = tempfile.gettempdir()
    msys9 = '/' + repo9[0].lower() + repo9[2:].replace('\\', '/') if os.name == 'nt' else repo9
    expect('알림 cd 뒤 커밋', notice9(f'cd "{msys9}" && git add -A && git commit -q -F m.txt && cd /', cwd=away), 0, '[커밋 알림]')
    expect('알림 변수에 담은 git -C 경로', notice9(f'W="{msys9}"; git -C "$W" -c user.name=t commit -m x', cwd=away), 0, '[커밋 알림]')
    expect('알림 PowerShell Set-Location 뒤 커밋', notice9(f'Set-Location "{repo9}"; git commit -m x', cwd=away, tool='PowerShell'), 0, '[커밋 알림]')
    expect('알림 PowerShell 변수에 담은 git -C 경로', notice9(f'$w = "{repo9}"; git -C $w commit -m x', cwd=away, tool='PowerShell'), 0, '[커밋 알림]')
    expect('알림 다른 폴더의 commit 글자는 조용', (0, notice9('git log --grep commit', cwd=away)[1] or 'empty'), 0, 'empty')
    expect('알림 commit 없는 명령', (0, notice9('git log -1')[1] or 'empty'), 0, 'empty')
    commit9('Other/project-files/a.md')  # 같은 폴더에 tools/Sync-ProjectFiles.ps1이 없음
    expect('알림 Sync 없는 project-files는 조용', (0, notice9('git commit -m x')[1] or 'empty'), 0, 'empty')
    commit9('NoList/tools/Sync-ProjectFiles.ps1')
    commit9('NoList/project-files/a.md')  # 대상 목록(sync-targets.local.txt)이 없는 받은 저장소 모양
    expect('알림 대상 목록 없는 Sync는 조용', (0, notice9('git commit -m x')[1] or 'empty'), 0, 'empty')
    future_env = dict(os.environ, GIT_COMMITTER_DATE='2099-01-01T00:00:00')
    open(os.path.join(repo9, 'Orch', 'project-files', 'f.md'), 'w').write('x')
    subprocess.run(['git', '-C', repo9, 'add', '-A'], check=True, capture_output=True)
    subprocess.run(['git', '-C', repo9, '-c', 'user.name=t', '-c', 'user.email=t@t', 'commit', '-q', '-m', 'future'], check=True, capture_output=True, env=future_env)
    expect('알림 미래 시각 HEAD는 조용', (0, notice9('git commit -m x')[1] or 'empty'), 0, 'empty')
    commit9("Q'x/tools/Sync-ProjectFiles.ps1")
    commit9("Q'x/tools/sync-targets.local.txt")
    commit9("Q'x/project-files/a.md")
    out9 = notice9('git commit -m x')[1]
    expect('알림 경로에 작은따옴표면 명령을 적지 않음', (0, 'ok' if '셸 제어 글자' in out9 and '-File' not in out9 else out9), 0, 'ok')
    old_env = dict(os.environ, GIT_COMMITTER_DATE='2020-01-01T00:00:00')
    p = os.path.join(repo9, 'Orch', 'project-files', 'c.md')
    open(p, 'w').write('x')
    subprocess.run(['git', '-C', repo9, 'add', '-A'], check=True, capture_output=True)
    subprocess.run(['git', '-C', repo9, '-c', 'user.name=t', '-c', 'user.email=t@t', 'commit', '-q', '-m', 'old'], check=True, capture_output=True, env=old_env)
    expect('알림 오래된 HEAD는 조용 (커밋 실패 등)', (0, notice9('git commit -m x')[1] or 'empty'), 0, 'empty')
    expect('알림 저장소 아님은 조용', (0, notice9('git commit -m x', cwd=tempfile.gettempdir())[1] or 'empty'), 0, 'empty')
    expect('알림 깨진 입력도 exit 0', (subprocess.run([sys.executable, '-I', os.path.join(HERE, 'commit_notice.py')], input=b'{', capture_output=True).returncode, ''), 0)
finally:
    remove_tree(repo9)

# ── H8 plan_ref_guard ──
ROOT8 = 'F:\\AI\\Proj' if os.name == 'nt' else '/proj'
env8 = dict(os.environ, CLAUDE_PROJECT_DIR=ROOT8)


def h8(tool: str, ti: dict, cwd: str = ROOT8) -> tuple[int, str]:
    return run('plan_ref_guard.py', {'tool_name': tool, 'tool_input': ti, 'cwd': cwd}, env8)


def at(*parts: str) -> str:
    return os.path.join(ROOT8, *parts)


REF8 = 'docs/plans/2026-11-07_훅-추가.md'
expect('H8 코드 주석에 계획서 경로', h8('Write', {'file_path': at('src', 'a.py'), 'content': f'# 이유는 {REF8} 참고\n'}), 2, '[계획서 참조 차단]')
expect('H8 역슬래시 작업 로그 경로', h8('Edit', {'file_path': at('README.md'), 'old_string': 'a', 'new_string': 'Orchestration\\docs\\worklog\\2026-11-05_x.md'}), 2)
expect('H8 MultiEdit', h8('MultiEdit', {'file_path': at('.claude', 'commands', 'x.md'), 'edits': [{'old_string': 'a', 'new_string': 'b'}, {'old_string': 'c', 'new_string': REF8}]}), 2)
expect('H8 NotebookEdit', h8('NotebookEdit', {'notebook_path': at('n.ipynb'), 'new_source': REF8}), 2)
expect('H8 상대 경로 파일', h8('Write', {'file_path': 'src/b.cs', 'content': f'// {REF8}'}), 2)
expect('H8 규칙 글 docs/plans/…', h8('Edit', {'file_path': at('CLAUDE.md'), 'old_string': 'a', 'new_string': '("계획서 …", `docs/plans/…`)'}), 0)
expect('H8 규칙 글 YYYY-MM-DD 꼴', h8('Write', {'file_path': at('.claude', 'commands', 'record-rules.md'), 'content': '`docs/plans/YYYY-MM-DD_제목.md`'}), 0)
expect('H8 docs 안 계획서 · 색인', h8('Write', {'file_path': at('Orchestration', 'X', 'docs', 'worklog.md'), 'content': f'[계획서]({REF8})'}), 0)
expect('H8 review_tmp 안', h8('Write', {'file_path': at('review_tmp', 'p.py'), 'content': REF8}), 0)
expect('H8 프로젝트 밖 (메모리)', h8('Write', {'file_path': 'C:\\Users\\x\\.claude\\memory\\m.md' if os.name == 'nt' else '/home/x/m.md', 'content': REF8}), 0)
expect('H8 이미 있던 경로를 고침', h8('Edit', {'file_path': at('src', 'a.py'), 'old_string': f'# {REF8} 참고', 'new_string': f'# {REF8} 참고함'}), 0)
expect('H8 경로 없는 글', h8('Write', {'file_path': at('src', 'a.py'), 'content': 'print(1)'}), 0)
expect('H8 다른 도구는 무시', h8('Read', {'file_path': at('src', 'a.py')}), 0)
expect('H8 깨진 입력은 막음', (lambda r: (r.returncode, r.stderr.decode('utf-8', 'replace')))(subprocess.run([sys.executable, '-I', os.path.join(HERE, 'plan_ref_guard.py')], input=b'{', capture_output=True, env=env8)), 2)


# ── H9 ~ H13 경고 훅 ──
try:
    # ── H9 text_guard ──
    LS, PS2 = chr(0x2028), chr(0x2029)

    def h9(tool: str, ti: dict) -> tuple[int, str]:
        return run('text_guard.py', {'tool_name': tool, 'tool_input': ti})

    expect('H9 Write에 U+2028', h9('Write', {'file_path': 'a.cs', 'content': f'var s = "a{LS}b";'}), 2, '[글자 차단]')
    expect('H9 Edit에 U+2029', h9('Edit', {'file_path': 'a.md', 'old_string': 'a', 'new_string': f'a{PS2}'}), 2)
    expect('H9 MultiEdit 둘째', h9('MultiEdit', {'file_path': 'a.md', 'edits': [{'old_string': 'a', 'new_string': 'b'}, {'old_string': 'c', 'new_string': LS}]}), 2)
    expect('H9 NotebookEdit', h9('NotebookEdit', {'notebook_path': 'n.ipynb', 'new_source': LS}), 2)
    expect('H9 Bash 명령', h9('Bash', {'command': f"printf '{LS}' > x"}), 2)
    expect('H9 PowerShell 명령', h9('PowerShell', {'command': f"Set-Content x '{LS}'"}), 2)
    expect('H9 이미 있던 문자를 지우는 Edit', h9('Edit', {'file_path': 'a.md', 'old_string': f'a{LS}b', 'new_string': 'ab'}), 0)
    expect('H9 이미 있던 문자를 그대로 두는 Edit', h9('Edit', {'file_path': 'a.md', 'old_string': f'a{LS}b', 'new_string': f'a{LS}c'}), 0)
    expect('H9 MultiEdit 한쪽은 지우고 다른 쪽은 넣음', h9('MultiEdit', {'file_path': 'a.md', 'edits': [
        {'old_string': f'x{LS}', 'new_string': 'x'}, {'old_string': 'y', 'new_string': f'y{LS}'}]}), 2)
    BOM9 = chr(0xFEFF)
    expect('H9 Write 글 중간 U+FEFF', h9('Write', {'file_path': 'a.py', 'content': f"x = s.lstrip('{BOM9}')\n"}), 2, '[글자 차단]')
    expect('H9 Edit 새 U+FEFF', h9('Edit', {'file_path': 'a.py', 'old_string': 'a', 'new_string': f'a{BOM9}'}), 2)
    expect('H9 Bash 명령 U+FEFF', h9('Bash', {'command': f'echo {BOM9}x'}), 2)
    expect('H9 Write 파일 맨 앞 BOM은 통과', h9('Write', {'file_path': 'a.cs', 'content': f'{BOM9}using System;\n'}), 0)
    expect('H9 Edit 맨 앞이어도 새 U+FEFF는 막음', h9('Edit', {'file_path': 'a.cs', 'old_string': 'a', 'new_string': f'{BOM9}a'}), 2)
    expect('H9 "chr(0xFEFF)" 글자는 통과', h9('Write', {'file_path': 'a.py', 'content': 'BOM = chr(0xFEFF)  # U+FEFF'}), 0)
    expect('H9 "U+2028" 글자는 통과', h9('Write', {'file_path': 'a.md', 'content': 'U+2028 · (char)0x2028 · chr(0x2028)'}), 0)
    expect('H9 다른 도구는 무시', h9('Read', {'file_path': LS}), 0)
    expect('H9 깨진 입력은 막음', (lambda r: (r.returncode, r.stderr.decode('utf-8', 'replace')))(subprocess.run([sys.executable, '-I', os.path.join(HERE, 'text_guard.py')], input=b'{', capture_output=True)), 2)

    # ── H3 확장: 결함 리뷰 context의 요청 · 계획서 (경고만) ──
    proj3 = tempfile.mkdtemp(prefix='hb-h3ctx-')
    env3 = dict(os.environ, CLAUDE_PROJECT_DIR=proj3, HB_ORCH_HOOK_STATE_DIR=STATE)

    def h3c(mode: str, paths: list[str]) -> tuple[int, str]:
        return run_out('run_mode_guard.py', {'tool_name': 'mcp__hb-orchestration__run_mode', 'tool_input': {
            **named(mode), 'input': 'x', 'reason': '이유', 'context': [{'path': p, 'startLine': 1, 'endLine': 9} for p in paths]}}, env3)

    before = warned('review-origin-context')
    code, out = h3c('sub_main self', ['src/a.cs', 'Orchestration/X/docs/plans/2026-11-20_x.md'])
    expect_true('H3 sub_main context에 계획서 → 경고 · 통과', code == 0 and '[H3 경고]' in out and 'additionalContext' in out, out)
    code, out = h3c('review_main perf', ['docs\\worklog\\2026-11-20_x.md'])
    expect_true('H3 성능 리뷰 역슬래시 작업 로그 → 경고', code == 0 and '[H3 경고]' in out, out)
    code, out = h3c('sub_perf', ['docs/preflight/x/request.md'])
    expect_true('H3 옛 이름 sub_perf request.md → 경고', code == 0 and '[H3 경고]' in out, out)
    expect_true('H3 경고 기록 3줄', warned('review-origin-context') == before + 3, str(warned('review-origin-context')))
    for mode in ('design_main', 'preflight_p1', 'sub_main direction', 'sub_direction', 'work_order_main'):
        code, out = h3c(mode, ['docs/plans/2026-11-20_x.md'])
        expect_true(f'H3 {mode}는 원문 넣어도 조용', code == 0 and out == '', out)
    code, out = h3c('sub_main self', ['src/request.md.bak', 'src/myrequest.md', 'docs/plansX/a.md'])
    expect_true('H3 비슷한 이름은 조용', code == 0 and out == '', out)
    # 짝 없는 서로게이트는 UTF-8로 못 보내 \u 글자로 보낸다 (Claude Code의 JSON도 그렇다)
    r = subprocess.run([sys.executable, '-I', os.path.join(HERE, 'run_mode_guard.py')], capture_output=True, env=env3, input=json.dumps(
        {'tool_name': 'mcp__hb-orchestration__run_mode', 'tool_input': {'mode': 'sub_main', 'input': 'x', 'reason': '이유', 'context': [
            {'path': 'docs/plans/\ud800.md', 'startLine': 1, 'endLine': 9}]}}).encode('ascii'))
    expect_true('H3 경고를 쓰다 실패해도 막지 않음 (UTF-8로 못 쓰는 경로)', r.returncode == 0, r.stderr.decode('utf-8', 'replace'))

    # ── H10 subagent_result_check · H11 stop_check ──
    proj11 = tempfile.mkdtemp(prefix='hb-h11-')
    verdicts = os.path.join(STATE, 'verdicts.jsonl')
    env11 = dict(os.environ, CLAUDE_PROJECT_DIR=proj11, HB_ORCH_HOOK_STATE_DIR=STATE, HB_ORCH_VERDICTS_PATH=verdicts)
    GOOD = '## 지적\n문제 없음\n\n## 자료 부족\n\n## 읽은 파일\n- subagent_in/r/a.cs:1-9\n\n## 비고\n'

    def h10(agent: str, text: str, session: str = 's1') -> tuple[int, str]:
        return run_out('subagent_result_check.py', {'hook_event_name': 'SubagentStop', 'session_id': session, 'agent_type': agent,
                                                    'agent_id': 'a1', 'last_assistant_message': text}, env11)

    def h11(session: str = 's1', active: bool = False, bg: list | None = None, transcript: str = '') -> tuple[int, str]:
        return run_out('stop_check.py', {'hook_event_name': 'Stop', 'session_id': session, 'stop_hook_active': active,
                                         'background_tasks': bg or [], 'transcript_path': transcript, 'cwd': proj11}, env11)

    expect('H10 형식 맞음은 조용', h10('self-reviewer', GOOD), 0)
    expect_true('H11 알릴 것 없으면 조용', h11() == (0, ''), str(h11()))
    expect('H10 요약만 (## 읽은 파일 없음)', h10('perf-reviewer', '## 지적\n- C1 x'), 0)
    code, out = h11()
    expect_true('H11 형식 위반을 턴 끝에 알림', code == 0 and '"decision": "block"' in out and 'perf-reviewer' in out, out)
    expect_true('H11 같은 위반은 한 번만 (쌓인 것 비움)', h11() == (0, ''), str(h11()))
    expect('H10 폴더 밖 읽기', h10('direction-reviewer', GOOD.replace('subagent_in/r/a.cs', 'F:/AI/x.cs')), 0)
    expect('H10 evidence 요약 절 없음', h10('evidence-collector', '| R1 | 있음 |\n\n## 읽은 파일\n- subagent_in/r/a.cs:1\n'), 0)
    expect('H10 evidence 맞음', h10('evidence-collector', '| R1 | 있음 |\n\n## 읽은 파일\n- subagent_in/r/a.cs:1\n\n## 요약\n있음 1', 's9'), 0)
    expect('H10 대상 아닌 서브에이전트', h10('web-searcher', '아무거나', 's9'), 0)
    code, out = h11(active=True)
    expect_true('H11 stop_hook_active면 조용 (고리 없음)', (code, out) == (0, ''), out)
    code, out = h11()
    expect_true('H11 위반 둘을 한 번에', code == 0 and 'direction-reviewer' in out and 'evidence-collector' in out, out)
    expect_true('H11 대상 아님 · 맞음은 쌓이지 않음', h11('s9') == (0, ''), str(h11('s9')))
    expect_true('H10 · H11 경고 기록', warned('subagent-format') == 3, str(warned('subagent-format')))

    trdir = tempfile.mkdtemp(prefix='hb-h11tr-')

    def transcript(rows: list[dict], started: float | None = None) -> str:
        """세션 기록. 첫 줄은 세션 시작 시각(기본: 1분 전)."""
        path = os.path.join(trdir, f'tr{len(os.listdir(trdir))}.jsonl')
        when = datetime.datetime.fromtimestamp(started if started is not None else datetime.datetime.now().timestamp() - 60,
                                               datetime.timezone.utc)
        with open(path, 'w', encoding='utf-8') as f:
            f.write(json.dumps({'type': 'user', 'timestamp': when.isoformat().replace('+00:00', 'Z')}) + '\n')
            for r in rows:
                f.write(json.dumps(r, ensure_ascii=False) + '\n')
        return path

    old_dir = os.path.join(proj11, 'review_tmp', 'old-probe')
    os.makedirs(old_dir)
    os.utime(old_dir, (0, 0))  # 세션보다 오래된 것 (다른 세션 · 오래 둔 실측)
    tr0 = transcript([{'type': 'assistant', 'message': {'role': 'assistant', 'content': [
        {'type': 'tool_use', 'id': 'w1', 'name': 'Write', 'input': {'file_path': os.path.join(proj11, 'review_tmp', 'mine-probe', 'a.diff'), 'content': 'x'}}]}}])
    expect_true('H11 세션 전부터 있던 것은 말 안 함', h11('s2', transcript=tr0) == (0, ''), str(h11('s2', transcript=tr0)))
    os.makedirs(os.path.join(proj11, 'review_tmp', 'other-room'))
    expect_true('H11 이 세션 도구 호출에 이름이 없는 것(다른 방)은 말 안 함', h11('s2', transcript=tr0) == (0, ''), str(h11('s2', transcript=tr0)))
    os.makedirs(os.path.join(proj11, 'review_tmp', 'mine-probe'))
    open(os.path.join(proj11, 'review_tmp', 'mine-probe', 'a.diff'), 'w').close()
    code, out = h11('s2', bg=[{'id': 'b1'}], transcript=tr0)
    expect_true('H11 백그라운드가 돌면 남은 폴더는 말 안 함', (code, out) == (0, ''), out)
    code, out = h11('s2', transcript=tr0)
    expect_true('H11 이 세션에서 만든 review_tmp 남음', code == 0 and 'review_tmp/에 mine-probe' in out and 'old-probe' not in out and 'other-room' not in out, out)
    expect_true('H11 같은 남음은 세션에 한 번만', h11('s2', transcript=tr0) == (0, ''), str(h11('s2', transcript=tr0)))
    code, out = h11('s3', transcript=tr0)
    expect_true('H11 다른 세션은 다시 알림', code == 0 and 'review_tmp/' in out, out)
    expect_true('H11 세션 시작을 모르면 남은 폴더는 말 안 함', h11('s3b') == (0, ''), str(h11('s3b')))

    def use(i: str, name: str, inp: dict) -> dict:
        return {'type': 'assistant', 'message': {'role': 'assistant', 'content': [{'type': 'tool_use', 'id': i, 'name': name, 'input': inp}]}}

    def res(i: str, text: str, as_list: bool = False) -> dict:
        content = [{'type': 'text', 'text': text}] if as_list else text
        return {'type': 'user', 'message': {'role': 'user', 'content': [{'type': 'tool_result', 'tool_use_id': i, 'content': content}]}}

    def note(text: str) -> dict:
        return {'type': 'user', 'message': {'role': 'user', 'content': text}}

    RM, RV = 'mcp__hb-orchestration__run_mode', 'mcp__hb-orchestration__record_verdicts'
    shutil.rmtree(os.path.join(proj11, 'review_tmp'))
    A, B, C, D, E, F, G, H = (f'{c * 9}{i}' for i, c in enumerate('abcdefab', 1))
    BG = 'MCP tool "mcp__hb-orchestration__run_mode" is still running after 120s. It was moved to the background as task {}.'
    tr = transcript([use('t1', RM, {'mode': 'review_main'}), res('t1', f'runId: {A}\n### 1. x\n1-F1 [high] a.cs:3 문제', True),
                     use('t2', RM, {'mode': 'design_lite'}), res('t2', f'runId: {B}\n### 1. x\n의견만'),
                     use('t3', RM, {'mode': 'sub_main'}), res('t3', f'runId: {C}\n자료 요청 1-N1: 호출부'),
                     use('t4', RM, {'mode': 'sub_main'}), res('t4', f'runId: {D}\n1-F2 x'),
                     use('t5', RV, {'runId': D, 'items': []}), res('t5', '기록 2건'),
                     # 백그라운드로 넘어간 실행 — 결과는 나중 user 문자열의 task-notification
                     use('t6', RM, {'mode': 'review_main', 'second': True}), res('t6', BG.format('bgtask1')),
                     note(f'<task-notification>\n<task-id>bgtask1</task-id>\n<status>completed</status>\n<result>\nrunId: {E}\n### 1. x\n1-F3 y\n</result>\n</task-notification>'),
                     # 큰 결과 — persisted 미리보기
                     use('t7', RM, {'mode': 'review_main', 'kind': 'perf'}), res('t7', f'<persisted-output>\nOutput too large. Full output saved to: x.txt\n\nPreview (first 2KB):\nrunId: {F}\n### 1. x\n1-F1 z'),
                     # 판정 기록이 실패한 실행 — 판정으로 세지 않는다
                     use('t8', RM, {'mode': 'sub_main', 'kind': 'security'}), res('t8', f'runId: {G}\n1-F1 w'),
                     use('t9', RV, {'runId': G, 'items': []}), res('t9', '[판정 기록 불가] verdict 값이 틀림'),
                     # 머리말이 첫 줄이 아닌 결과는 실행으로 보지 않는다 (본문에 인용된 runId)
                     use('t10', RM, {'mode': 'sub_main'}), res('t10', f'[reason 필요] … runId: {H}\n1-F1')])
    with open(verdicts, 'w', encoding='utf-8') as f:
        f.write(json.dumps({'runId': C, 'verdict': 'supplied'}) + '\n')
    code, out = h11('s4', transcript=tr)
    expect_true('H11 판정 없는 지적 실행만 알림', code == 0 and f'{A}(review_main)' in out and B not in out
                and C not in out and D not in out and H not in out, out)
    expect_true('H11 백그라운드 알림으로 온 실행', f'{E}(review_main)' in out, out)
    expect_true('H11 큰 결과 미리보기 실행', f'{F}(review_main perf)' in out, out)
    expect_true('H11 판정 기록이 실패한 실행은 판정 없음', f'{G}(sub_main security)' in out, out)
    expect_true('H11 판정 알림도 세션에 한 번', h11('s4', transcript=tr) == (0, ''), str(h11('s4', transcript=tr)))
    expect_true('H11 기록 없는 transcript는 조용', h11('s5', transcript=os.path.join(proj11, 'none.jsonl')) == (0, ''), '')
    with open(tr, 'ab') as f:
        f.write(bytes([0xFF, 0xFE]) + b'\n')  # 깨진 바이트 줄이 있어도 앞 계산 · H10 pending을 잃지 않는다
    h10('perf-reviewer', '요약만', 's6')
    code, out = h11('s6', transcript=tr)
    expect_true('H11 깨진 기록 줄이 있어도 pending 알림', code == 0 and 'perf-reviewer' in out and A in out, out)

    # H10: HB_Chat(Agent SDK)은 보고를 SubagentHandback 도구로 넘긴다 — last_assistant_message가 빔
    def agent_tr(message: str) -> str:
        return transcript([{'type': 'assistant', 'message': {'role': 'assistant', 'content': [
            {'type': 'tool_use', 'id': 'h1', 'name': 'SubagentHandback', 'input': {'message': message}}]}}])

    before = warned('subagent-format')
    run_out('subagent_result_check.py', {'hook_event_name': 'SubagentStop', 'session_id': 's7', 'agent_type': 'self-reviewer', 'agent_id': 'a2',
                                         'last_assistant_message': '', 'agent_transcript_path': agent_tr(GOOD)}, env11)
    expect_true('H10 도구로 넘긴 보고가 맞으면 조용', warned('subagent-format') == before, str(warned('subagent-format')))
    run_out('subagent_result_check.py', {'hook_event_name': 'SubagentStop', 'session_id': 's7', 'agent_type': 'self-reviewer', 'agent_id': 'a3',
                                         'last_assistant_message': '', 'agent_transcript_path': agent_tr('## 지적\n- C1 요약')}, env11)
    expect_true('H10 도구로 넘긴 보고의 형식 위반', warned('subagent-format') == before + 1, str(warned('subagent-format')))

    # ── H12 · H13 record_check ──
    proj12 = tempfile.mkdtemp(prefix='hb-h12-')
    env12 = dict(os.environ, CLAUDE_PROJECT_DIR=proj12, HB_ORCH_HOOK_STATE_DIR=STATE)

    def h12(tool: str, ti: dict) -> tuple[int, str]:
        return run_out('record_check.py', {'tool_name': tool, 'tool_input': ti, 'cwd': proj12}, env12)

    FULL = '\n'.join(f'## {s}\n내용\n' for s in ['요약', '배경', '계획', '버린 대안과 이유', '위험', '테스트', '실제 확인', '사용자에게 물을 것 (없음)'])
    plan12 = os.path.join(proj12, 'docs', 'plans', '2026-11-20_x.md')
    expect_true('H12 계획서 절 다 있음은 조용', h12('Write', {'file_path': plan12, 'content': '# x\n\n' + FULL}) == (0, ''), '')
    code, out = h12('Write', {'file_path': plan12, 'content': FULL.replace('## 위험', '## 위험하지 않음').replace('## 테스트\n', '')})
    expect_true('H12 계획서 절 빠짐 (테스트)', code == 0 and '[H12 경고]' in out and '테스트' in out, out)
    expect_true('H12 계획서 Edit은 보지 않음', h12('Edit', {'file_path': plan12, 'old_string': 'a', 'new_string': '## 결정\n'}) == (0, ''), '')
    log12 = os.path.join(proj12, 'docs', 'worklog', '2026-11-20_x.md')
    expect_true('H12 로그 첫 줄 링크', h12('Write', {'file_path': log12, 'content': '계획서: [x](../plans/2026-11-20_x.md)\n'}) == (0, ''), '')
    code, out = h12('Write', {'file_path': log12, 'content': '# 작업 로그\n계획서: [x](../plans/x.md)'})
    expect_true('H12 로그 첫 줄에 링크 없음', code == 0 and '[H12 경고]' in out and '첫 줄' in out, out)
    expect_true('H12 _archive_ 로그는 조용', h12('Write', {'file_path': os.path.join(proj12, 'docs', 'worklog', '_archive_~1.md'), 'content': '# x'}) == (0, ''), '')
    def written(path: str, tool: str, ti: dict, disk: str) -> tuple[int, str]:
        """PostToolUse: 도구가 쓴 뒤의 디스크 내용을 만들어 두고 부른다."""
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, 'w', encoding='utf-8') as f:
            f.write(disk)
        return h12(tool, dict(ti, file_path=path))

    # 방향서(구현: 사용자): 절 구성 대신 요구 사항 번호 꼴을 본다
    guide12 = os.path.join(proj12, 'docs', 'plans', '2026-12-24_방향서.md')
    GUIDE12 = '# 방향서: x\n\n구현: 사용자\n\n## 목적\n- R 없는 줄\n\n## 요구 사항\n### 묶음\nR1. 체력이 0이 되면 부활한다\n  이어 쓴 줄\nR2. 3초 뒤\n\n## 테스트 항목\n- R1 — 손으로\n'
    expect_true('H12 방향서 맞음은 조용 (계획서 절 없어도)', written(guide12, 'Write', {'content': GUIDE12}, GUIDE12) == (0, ''), '')
    for label, disk, want in (('요구 줄 꼴', GUIDE12.replace('R2. 3초', '- R2: 3초'), '꼴이 아니다'), ('번호 건너뜀', GUIDE12.replace('R2.', 'R3.'), 'R1 · R3'),
                              ('번호 겹침', GUIDE12.replace('R2.', 'R1.'), 'R1 · R1'), ('절 없음', GUIDE12.replace('## 요구 사항', '## 요구'), '절이 없다'),
                              ('빈 절', GUIDE12.split('### 묶음')[0], '비어 있다'), ('구현 줄 굵게', GUIDE12.replace('구현: 사용자', '**구현**: 사용자'), '그대로 있어야')):
        code, out = written(guide12, 'Write', {'content': disk}, disk)
        expect_true(f'H12 방향서 {label}', code == 0 and '방향서' in out and want in out and '절이 없다: 요약' not in out, out)
    code, out = written(guide12, 'Edit', {'old_string': 'a', 'new_string': 'b'}, GUIDE12.replace('R2.', 'R4.'))
    expect_true('H12 방향서는 Edit 뒤에도 봄', 'R1 · R4' in out, out)
    for label, line in (('제목이 방향서로 시작하는 계획서', '# 방향서 검사 넣기'), ('구현: 사용자 화면…으로 이어지는 줄', '구현: 사용자 화면 고치기')):
        disk = line + '\n\n' + FULL
        expect_true(f'H12 방향서 아님: {label}', written(plan12, 'Write', {'content': disk}, disk) == (0, ''), '')
    wide = GUIDE12.replace('# 방향서: x', '# x').replace('구현: 사용자', '구현\uff1a 사용자')
    code, out = written(guide12, 'Write', {'content': wide}, wide)
    expect_true('H12 전각 콜론도 방향서로 봄', '그대로 있어야' in out and '절이 없다: 요약' not in out, out)
    late = FULL + '\n' * 20 + '- 구현: 사용자 방향서 이야기\n'
    expect_true('H12 본문에 구현: 사용자를 말한 계획서는 방향서 아님', written(plan12, 'Write', {'content': late}, late) == (0, ''), '')

    mist = os.path.join(proj12, 'MISTAKES.md')
    HEAD12 = '# x\n\n<!--\n서식: 한 줄에 하나\n- 예시 줄은 항목이 아니다 (YYYY-MM-DD, 출처)\n-->\n\n'
    good = '- 하지 말 것 → 대신 할 것 (2026-11-20, 사용자 지적)'
    expect_true('H12 실수 서식 맞음', written(mist, 'Edit', {'old_string': 'a', 'new_string': good}, HEAD12 + good + '\n') == (0, ''), '')
    expect_true('H12 주석 안 예시 줄은 항목 아님 (Write)', written(mist, 'Write', {'content': HEAD12 + good + '\n'}, HEAD12 + good + '\n') == (0, ''), '')
    code, out = written(mist, 'Edit', {'old_string': 'a', 'new_string': '- 날짜 없는 실수 → 고침'}, HEAD12 + '- 날짜 없는 실수 → 고침\n')
    expect_true('H12 실수 서식 틀림', code == 0 and '실수 목록' in out, out)
    sub_m = os.path.join(proj12, '.claude', 'mistakes', 'self-reviewer.md')
    body = '# x\n\n<!--\n서식\n-->\n- 화살표 없음 (2026-11-20, x)\n'
    code, out = written(sub_m, 'Write', {'content': body}, body)
    expect_true('H12 서브에이전트 실수 서식 틀림', code == 0 and '실수 목록' in out, out)
    expect_true('H12 다른 md는 조용', h12('Write', {'file_path': os.path.join(proj12, 'README.md'), 'content': '- 아무 줄'}) == (0, ''), '')

    agents12 = os.path.join(proj12, '.claude', 'agents')
    os.makedirs(agents12)
    bad_agent = os.path.join(agents12, 'x-reviewer.md')
    open(bad_agent, 'w', encoding='utf-8').write('---\nname: x-reviewer\ndescription: x\n---\n본문\n')
    code, out = h12('Write', {'file_path': bad_agent, 'content': '…'})
    expect_true('H13 tools 없는 정의 → 경고', code == 0 and '[H13 경고]' in out, out)
    open(bad_agent, 'w', encoding='utf-8').write('---\nname: x-reviewer\ndescription: x\ntools: Read, Grep, Glob\nmodel: sonnet\n---\n본문\n')
    expect_true('H13 맞는 정의는 조용', h12('Edit', {'file_path': bad_agent, 'old_string': 'a', 'new_string': 'b'}) == (0, ''), '')
    expect_true('H12 · H13 경고 기록', warned('plan-sections') == 1 and warned('worklog-link') == 1 and warned('mistake-format') == 2
                and warned('agents-check') == 1, '')
    expect_true('경고 훅 깨진 입력은 조용히 통과', all(subprocess.run([sys.executable, '-I', os.path.join(HERE, s)], input=b'{', capture_output=True, env=env12).returncode == 0
                                         for s in ('record_check.py', 'subagent_result_check.py', 'stop_check.py', 'commit_gate.py')), '')
finally:
    for d in ('proj3', 'proj11', 'proj12', 'trdir'):
        if d in globals():
            remove_tree(globals()[d])

# ── H14 commit_gate ──
import commit_gate  # noqa: E402
import hook_common  # noqa: E402

repo14 = tempfile.mkdtemp(prefix='hb-gate-')
bare14 = tempfile.mkdtemp(prefix='hb-gate-remote-')
env14 = dict(os.environ, CLAUDE_PROJECT_DIR=repo14, GIT_AUTHOR_NAME=os.path.basename(repo14), GIT_AUTHOR_EMAIL='t@t',  # 이름: 같은 초에 도는 다른 시험과 커밋 id가 겹치지 않게
             GIT_COMMITTER_NAME='t', GIT_COMMITTER_EMAIL='t@t')
try:
    def g14(*args: str) -> str:
        return subprocess.run(['git', '-C', repo14, *args], check=True, capture_output=True, env=env14).stdout.decode('utf-8').strip()

    def put14(rel: str, data: bytes) -> None:
        os.makedirs(os.path.dirname(os.path.join(repo14, rel)) or repo14, exist_ok=True)
        with open(os.path.join(repo14, rel), 'wb') as f:
            f.write(data)

    def commit14(rel: str, data: bytes) -> str:
        """그 파일만 커밋하고 커밋 id를 돌려준다."""
        put14(rel, data)
        g14('add', rel)
        g14('commit', '-q', '-m', 'x')
        return g14('rev-parse', 'HEAD')

    def gate14(session: str = 'g1', cmd: str = 'git commit -m x', event: str = 'PostToolUse') -> subprocess.Popen:
        p = subprocess.Popen([sys.executable, '-I', os.path.join(HERE, 'commit_gate.py')], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                             stderr=subprocess.PIPE, env=env14)
        p.stdin.write(json.dumps({'hook_event_name': event, 'session_id': session, 'tool_name': 'Bash', 'tool_input': {'command': cmd}, 'cwd': repo14}).encode('utf-8'))
        p.stdin.close()
        return p

    def ended(p: subprocess.Popen) -> tuple[int, str]:
        code = p.wait(60)
        return code, (p.stdout.read() + p.stderr.read()).decode('utf-8', 'replace').strip()

    def state14(commit: str) -> str | None:
        return (commit_gate.load(commit) or {}).get('state')

    def until(check, seconds: int = 30) -> bool:
        limit = time.time() + seconds
        while time.time() < limit:
            if check():
                return True
            time.sleep(0.1)
        return False

    def edit14(commit: str, older: int = 0, **fields) -> None:
        """결과 파일을 직접 고친다 (updated를 older초 앞으로)."""
        result = commit_gate.load(commit)
        result.update(fields, updated=result['updated'] - older)
        commit_gate.write_json(os.path.join(commit_gate.results_dir(), f'{commit}.json'), result)

    def stop14(session: str, transcript: str = '', room: str = '1') -> tuple[int, str]:
        return run_out('stop_check.py', {'hook_event_name': 'Stop', 'session_id': session, 'stop_hook_active': False, 'background_tasks': [],
                                         'transcript_path': transcript, 'cwd': repo14}, dict(env14, CLAUDE_BASH_MAINTAIN_PROJECT_WORKING_DIR=room))

    def push14(session: str = 'p1', cmd: str = 'git push origin main') -> tuple[int, str]:
        return run('push_guard.py', {'session_id': session, 'tool_name': 'Bash', 'tool_input': {'command': cmd}, 'cwd': repo14}, env14)

    def alive(pid: str) -> bool:
        if os.name != 'nt':
            return os.path.exists(f'/proc/{pid}')
        return pid in subprocess.run(['tasklist', '/NH', '/FI', f'PID eq {pid}'], capture_output=True).stdout.decode('ascii', 'replace').split()

    def launched(commit: str) -> bool:
        """그 커밋의 실행기만 떠 있는가 (띄우는 중간 프로세스는 끝났다)."""
        ps = f"(Get-CimInstance Win32_Process -Filter \"Name like 'python%' and CommandLine like '%{commit}%'\").CommandLine"
        r = subprocess.run(['powershell', '-NoProfile', '-Command', ps] if os.name == 'nt' else ['ps', '-eo', 'args'], capture_output=True)
        mine = [l for l in r.stdout.decode('utf-8', 'replace').splitlines() if commit in l]
        return len(mine) == 1 and '--run' in mine[0]

    subprocess.run(['git', 'init', '--bare', '-q', bare14], check=True, capture_output=True)
    g14('init', '-q', '-b', 'main')
    g14('config', 'core.autocrlf', 'true')  # 이 PC의 Git 기본값과 같게
    g14('remote', 'add', 'origin', bare14)
    # 스위트 시험: 사본 안 app/value.txt가 줄바꿈까지 'good\n'이면 통과, 아니면 FAIL 줄을 내고 실패
    commit14('check.py', b"import sys\nb = open('app/value.txt', 'rb').read()\nok = b == b'good\\n'\nprint('FAIL value=' + repr(b)) if not ok else None\nsys.exit(0 if ok else 1)\n")
    c = commit14('app/value.txt', b'good\n')
    expect_true('H14 설정 없음은 조용', ended(gate14()) == (0, '') and state14(c) is None)
    c = commit14('commit-gate.json', json.dumps({'suites': [{'name': 'app', 'paths': ['app/', 'check.py'], 'run': [[sys.executable, '-I', 'check.py']]}]}).encode())
    expect_true('H14 스위트 밖 파일만이면 조용', ended(gate14()) == (0, '') and state14(c) is None)
    c = commit14('app/other.txt', b'1\n')
    expect_true('H14 커밋 명령이 아니면 조용', ended(gate14(cmd='git status')) == (0, '') and state14(c) is None)
    expect_true('H14 PreToolUse(옛 등록)면 아무것도 안 함', ended(gate14(event='PreToolUse')) == (0, '') and state14(c) is None)
    put14('app/value.txt', b'bad\n')  # 커밋하지 않은 작업 트리 변경은 보지 않는다
    expect_true('H14 통과는 조용', ended(gate14()) == (0, '') and state14(c) == 'passed' and 'seconds' in commit_gate.load(c), str(commit_gate.load(c)))
    g14('commit', '-q', '--amend', '-m', '메시지만 바꿈')
    c = g14('rev-parse', 'HEAD')
    expect_true('H14 같은 내용은 다시 안 돌림', ended(gate14()) == (0, '') and state14(c) == 'passed' and 'seconds' not in commit_gate.load(c))
    put14('commit-gate.json', b'{"suites": [{"name": "app", "paths": ["app/"], "run": [["no-such-command"]]}]}')
    c = commit14('app/other.txt', b'2\n')
    code, out = ended(gate14())
    expect_true('H14 커밋하지 않은 commit-gate.json은 보지 않음', (code, out) == (0, '') and state14(c) == 'passed', out)
    g14('checkout', '--', 'commit-gate.json')
    g14('push', '-q', 'origin', 'main')

    # 실패 → 지휘자에게 알림 · 턴 끝 · push
    before = warned('commit-gate-fail')
    bad = commit14('app/value.txt', b'bad\n')
    code, out = ended(gate14())
    expect_true('H14 실패는 exit 2 + stderr (asyncRewake)', code == 2 and '[H14 커밋 시험 실패 commit-gate:' + bad[:10] in out and "FAIL value=b'bad" in out, out)
    expect_true('H14 실패는 경고 기록', warned('commit-gate-fail') == before + 1, str(warned('commit-gate-fail')))
    expect_true('H14 방금 끝난 실패는 턴 끝에 말 안 함 (훅이 전하는 중)', stop14('g1') == (0, ''), str(stop14('g1')))
    edit14(bad, older=60)
    told = os.path.join(repo14, 'told.jsonl')
    with open(told, 'w', encoding='utf-8') as f:
        f.write(json.dumps({'type': 'user', 'message': {'role': 'user', 'content': out}}, ensure_ascii=False) + '\n')
    expect_true('H14 이미 전한 실패는 턴 끝에 말 안 함', stop14('g1', told) == (0, ''), str(stop14('g1', told)))
    commit14('docs/a.md', b'1\n')
    expect_true('H14 실패 뒤 스위트 밖 커밋은 조용', ended(gate14()) == (0, ''))
    expect('H14 push: --dry-run은 시험을 보지 않음', push14(cmd='git push --dry-run origin main'), 0)
    expect('H14 push: 실패한 시험이 있으면 멈춤', push14(), 2, 'app (' + bad[:10] + '): 실패')
    expect('H14 push: 같은 상태로 다시 부르면 지나감', push14(), 0)
    expect('H14 push: 다른 세션이면 다시 멈춤', push14('p2'), 2, 'app (' + bad[:10] + '): 실패')
    fixed = commit14('app/value.txt', b'good\r\n')
    expect_true('H14 고친 커밋 통과 (커밋된 바이트로 시험 — CRLF는 LF로 들어감)', ended(gate14()) == (0, '') and state14(fixed) == 'passed')
    expect('H14 push: 뒤 커밋이 통과했으면 멈추지 않음', push14(), 0)
    unseen = commit14('app/other.txt', b'unseen\n')  # 훅이 못 본 커밋 (병합 · 다른 곳에서 한 커밋)
    commit14('docs/a.md', b'unseen\n')
    expect('H14 push: 시험 기록이 없는 커밋이 있으면 멈춤', push14(), 2, 'app (' + unseen[:10] + '): 시험 기록 없음')
    expect('H14 push: 시험 기록이 없어도 다시 부르면 지나감', push14(), 0)
    commit14('app/other.txt', b'seen\n')
    expect_true('H14 뒤 커밋이 통과', ended(gate14()) == (0, ''))
    expect('H14 push: 기록 없는 커밋 뒤에 통과한 시험이 있으면 멈추지 않음', push14(), 0)

    # 커밋한 뒤 같은 명령의 다른 조각이 실패하면 PostToolUse 대신 PostToolUseFailure가 온다
    broken = commit14('app/value.txt', b'broken\n')
    code, out = ended(gate14(cmd='git commit -m x; false', event='PostToolUseFailure'))
    expect_true('H14 실패로 끝난 호출의 커밋도 시험', code == 2 and broken[:10] in out, out)
    commit14('app/value.txt', b'good\n')
    expect_true('H14 고친 커밋 통과', ended(gate14()) == (0, ''))

    # 앞 시험이 도는 동안(잠금을 쥠) 커밋이 이어지면 마지막 커밋만 돈다
    with commit_gate.RunLock() as lock:
        lock.take(wait=True)
        first = commit14('app/other.txt', b'2\n')
        p1 = gate14()
        expect_true('H14 차례를 기다림', until(lambda: state14(first) == 'waiting'), str(state14(first)))
        expect('H14 push: 아직 도는 중이면 멈춤', push14(), 2, '아직 도는 중')
        second = commit14('docs/a.md', b'2\n')
        p2 = gate14()
        expect_true('H14 이어진 커밋이 앞 커밋의 시험을 이어받음', until(lambda: state14(first) == 'dropped') and ended(p1) == (0, ''), str(state14(first)))
    expect_true('H14 이어받은 시험이 돎', ended(p2) == (0, '') and state14(second) == 'passed' and list(commit_gate.load(second)['suites']) == ['app'], str(commit_gate.load(second)))

    # 방이 닫힘: 턴이 끝나면 훅은 먼저 끝나고 시험은 계속 돈다 → 다음 턴 끝에 알린다
    with commit_gate.RunLock() as lock:
        lock.take(wait=True)
        bad = commit14('app/value.txt', b'bad2\n')
        p1 = gate14('g2')
        until(lambda: state14(bad) == 'waiting')
        stop14('g2', room='')
        expect_true('H14 HB_Chat 방이 아니면 턴이 끝나도 기다림', not os.path.exists(commit_gate.turn_path('g2')))
        time.sleep(1.2)
        expect_true('H14 턴 끝 표시 (HB_Chat 방)', stop14('g2') == (0, ''))
        expect_true('H14 턴이 끝나면 훅이 먼저 끝남', ended(p1) == (0, '') and state14(bad) == 'waiting', str(state14(bad)))
    expect_true('H14 훅이 끝나도 시험은 끝까지', until(lambda: state14(bad) == 'failed'), str(state14(bad)))
    edit14(bad, older=60)
    code, out = stop14('g2')
    expect_true('H14 못 전한 실패는 다음 턴 끝에 알림', '"decision": "block"' in out and 'commit-gate:' + bad[:10] in out, out)
    expect_true('H14 턴 끝 알림은 한 번', stop14('g2') == (0, ''), str(stop14('g2')))

    # Claude를 트리째 강제로 끝내도 시험은 끝까지 돈다
    with commit_gate.RunLock() as lock:
        lock.take(wait=True)
        commit14('app/value.txt', b'good\n')
        c = commit14('app/other.txt', b'3\n')
        p1 = gate14('g3')
        expect_true('H14 실행기가 뜸', until(lambda: launched(c)))
        if os.name == 'nt':
            subprocess.run(['taskkill', '/F', '/T', '/PID', str(p1.pid)], capture_output=True)
        else:
            p1.kill()
        ended(p1)
    expect_true('H14 강제로 끝내도 시험은 끝까지', until(lambda: state14(c) == 'passed'), str(commit_gate.load(c)))

    # 같은 순간에 남긴 표시는 시계 반올림으로 조금 이르게 읽힐 수 있다 (실측 4,000번 중 542번, 0.24µs)
    missed = 0
    for _ in range(100):
        began = time.time()
        commit_gate.end_turn('g8')
        missed += not commit_gate.turn_ended('g8', began)
        time.sleep(0.001)
    expect('H14 같은 순간의 턴 끝 표시도 봄', (missed, ''), 0)

    # 훅이 시험을 띄우기 전에 턴이 끝나도 닫기를 붙잡지 않는다
    began = time.time()
    commit_gate.end_turn('g7')
    edit14(c, state='waiting')
    expect_true('H14 시작하는 사이 턴이 끝나면 기다리지 않음', commit_gate.wait(c, 'g7', began) == 0 and time.time() - began < 10, f'{time.time() - began:.1f}초')
    edit14(c, state='passed')

    # 남은 커밋을 보는 사이 다른 훅이 덧붙인 커밋을 잃지 않는다
    real = commit_gate.load
    commit_gate.load = lambda commit: hook_common.add_pending('g6', 'f' * 40, 'gate.jsonl') or real(commit)
    hook_common.add_pending('g6', c, 'gate.jsonl')
    commit_gate.undelivered('g6', '')
    commit_gate.load = real
    expect_true('H14 보는 사이 덧붙인 커밋은 남음', hook_common.take_pending('g6', 'gate.jsonl') == ['f' * 40])

    # 다른 프로세스가 결과를 바꿔 놓는 순간에는 열기가 잠깐 거절된다 (Windows)
    tries = []

    def busy(*args, **kw):
        tries.append(1)
        if len(tries) < 3:
            raise PermissionError
        return open(*args, **kw)
    commit_gate.open = busy
    expect_true('H14 잠깐 못 여는 결과는 다시 읽음', state14(c) == 'passed' and len(tries) == 3, str(tries))
    del commit_gate.open

    # 시험이 남긴 손자 프로세스가 출력 · 제한 시간을 붙잡지 않는다
    pid_file = os.path.join(STATE, 'pid')
    stay = f"import subprocess, sys, time; p = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(20)']); open({pid_file!r}, 'w').write(str(p.pid)); "
    began = time.time()
    good, detail = commit_gate.run_suite([[sys.executable, '-c', stay]], STATE)
    expect_true('H14 손자가 남아도 시험이 끝나면 끝', good and time.time() - began < 10, f'{time.time() - began:.1f}초 {detail}')
    try:
        os.kill(int(open(pid_file).read()), signal.SIGTERM)  # 두면 STATE를 현재 폴더로 쥐고 있어 끝날 때 지우지 못한다
    except OSError:
        pass  # 느린 PC에서는 이미 끝났을 수 있다
    commit_gate.SUITE_TIMEOUT, limit, began = 2, commit_gate.SUITE_TIMEOUT, time.time()
    good, detail = commit_gate.run_suite([[sys.executable, '-c', stay + 'time.sleep(20)']], STATE)
    commit_gate.SUITE_TIMEOUT = limit
    expect_true('H14 제한 시간을 넘으면 손자까지 끝냄', not good and '2초 넘음' in detail and time.time() - began < 10 and until(lambda: not alive(open(pid_file).read()), 5),
                f'{time.time() - began:.1f}초 {detail}')

    # 앱 · PC가 꺼져 시험이 끊김
    suites = commit_gate.load(c)['suites']
    suites['app']['state'] = 'waiting'
    edit14(c, older=60, state='running', suites=suites)
    code, out = stop14('g3')
    expect_true('H14 끊긴 시험은 턴 끝에 알림', '끝나지 못했다' in out and c[:10] in out and state14(c) == 'cut', out)
    expect('H14 push: 끊긴 시험이면 멈춤', push14(), 2, '끝나지 못함')
    commit14('app/value.txt', b'good')  # 스위트 파일이 아닌 커밋이 이어받는지 보려고 내용이 다른 트리로
    c = commit14('docs/a.md', b'3\n')
    code, out = ended(gate14('g3'))
    expect_true('H14 다음 커밋이 끊긴 시험을 이어받음', code == 2 and "FAIL value=b'good'" in out and list(commit_gate.load(c)['suites']) == ['app'], out)

    # 오래된 결과 치우기: 다른 프로세스가 쥔 파일은 넘기고 나머지는 지운다
    held = sorted((os.path.join(commit_gate.results_dir(), n) for n in os.listdir(commit_gate.results_dir()) if len(n) == 45), key=os.path.getmtime)
    commit_gate.KEEP_RESULTS = 1
    with open(held[0], encoding='utf-8'):
        commit_gate.prune()
    left = [p for p in held if os.path.exists(p)]
    expect_true('H14 쥐고 있는 결과는 넘기고 나머지를 지움', left in ([held[0], held[-1]], [held[-1]]), str(len(left)))
finally:
    for d in (repo14, bare14):
        remove_tree(d)
