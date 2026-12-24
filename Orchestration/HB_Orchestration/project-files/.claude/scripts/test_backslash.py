r"""Claude Code의 Bash 도구가 따옴표 heredoc · '…' 속 백슬래시를 글자 그대로 넘기는지 잰다 — habit_guard (가)가 기대는 동작이다.
CLI 판이 바뀌면 지휘자가 아래 네 줄을 Bash 도구로 그대로 돌린다 (터미널에서 돌리면 CLI를 거치지 않아 잰 것이 아니다).

{ printf '%s\n' 'one \ two \\ four \\\\ \n \t C:\\x'; cat <<'EOF'
one \ two \\ four \\\\ \n \t C:\\x
EOF
} | python -I .claude/scripts/test_backslash.py
"""
import sys

sys.stdout.reconfigure(encoding='utf-8')
WANT = [line for line in __doc__.splitlines() if line.startswith('one ')][0]
got = sys.stdin.buffer.read().decode('utf-8').splitlines()
for name, text in zip(("'…'", "<<'EOF'"), got):
    print('PASS' if text == WANT else 'FAIL', name, text)
ok = got == [WANT, WANT]
print('ALL', ok)
sys.exit(0 if ok else 1)
