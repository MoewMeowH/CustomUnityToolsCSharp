# Sync-ProjectFiles.ps1 시험 (외부 호출 없음, 임시 폴더만). 사용: powershell -ExecutionPolicy Bypass -File tools\Test-SyncProjectFiles.ps1
# 서로 상관없는 묶음(one · all · allapply · history)을 자식 프로세스로 동시에 돌린다. -Part <묶음>이면 그 묶음만.
param([ValidateSet('', 'one', 'all', 'allapply', 'history')][string]$Part = '')

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

if (-not $Part) {
    $logs = Join-Path ([System.IO.Path]::GetTempPath()) ('sync-test-logs-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $logs | Out-Null
    try {
        $running = foreach ($name in @('one', 'all', 'allapply', 'history')) {
            $p = Start-Process powershell -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -Part $name" -NoNewWindow -PassThru `
                -RedirectStandardOutput (Join-Path $logs "$name.out") -RedirectStandardError (Join-Path $logs "$name.err")
            $null = $p.Handle   # 잡아 두지 않으면 끝난 뒤 ExitCode가 비어 있다 (PowerShell 5.1)
            [pscustomobject]@{ Name = $name; Process = $p }
        }
        $bad = @()
        foreach ($r in $running) {
            $r.Process.WaitForExit()
            Write-Host "--- $($r.Name)"
            foreach ($f in @('out', 'err')) { $text = [System.IO.File]::ReadAllText((Join-Path $logs "$($r.Name).$f")).TrimEnd(); if ($text) { Write-Host $text } }
            if ($r.Process.ExitCode -ne 0) { $bad += $r.Name }
        }
    }
    finally { Remove-Item -Recurse -Force -LiteralPath $logs -ErrorAction SilentlyContinue }
    if ($bad.Count -eq 0) { Write-Host 'ALL PASS'; exit 0 } else { Write-Host "실패한 묶음: $($bad -join ', ')"; exit 1 }
}

$sync = Join-Path $PSScriptRoot 'Sync-ProjectFiles.ps1'
$orig = (Resolve-Path (Join-Path $PSScriptRoot '..\project-files')).ProviderPath
$root = Join-Path ([System.IO.Path]::GetTempPath()) ('sync-test-' + [guid]::NewGuid().ToString('N'))
$src = Join-Path $root 'src'
$fail = 0

function Run([string[]]$a) {
    $env:SYNC_PROJECTFILES_MACHINE = '1'   # 출력을 UTF-8로 — 콘솔 코드 페이지와 무관하게
    try { $out = @(& powershell -NoProfile -ExecutionPolicy Bypass -File $sync @a 2>&1 | ForEach-Object { "$_" }) }
    finally { Remove-Item Env:\SYNC_PROJECTFILES_MACHINE }
    return [pscustomobject]@{ Code = $LASTEXITCODE; Out = (($out | Where-Object { -not $_.StartsWith('##SYNC|') }) -join "`n") }
}
function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if ($ok) { Write-Host "PASS $name" } else { Write-Host "FAIL $name $detail"; $script:fail++ }
}
function Read([string]$p) { return [System.IO.File]::ReadAllText($p) }
function Set-Text([string]$p, [string]$text) { [System.IO.File]::WriteAllText($p, $text) }
function New-Target([string]$name) { $t = Join-Path $root $name; New-Item -ItemType Directory -Path $t | Out-Null; return $t }
# 이미 맞춰진 대상
function New-SyncedTarget([string]$name) {
    $t = New-Target $name
    $r = Run @('-UnityProject', $t, '-Source', $src, '-Apply')
    Check "시험 준비 $name(0)" ($r.Code -eq 0) $r.Out
    return $t
}
# git 경고(stderr)가 Stop 설정에서 종료 오류가 되지 않게 · 임시 저장소는 줄 끝 변환 없이 (blob = 파일 바이트)
function Save-Source([string]$message) {
    $ErrorActionPreference = 'Continue'
    & git -C $src -c core.autocrlf=false add -A 2>&1 | Out-Null
    & git -C $src -c core.autocrlf=false -c user.email=t@example.com -c user.name=t commit -q -m $message 2>&1 | Out-Null
}

$custom = "# 프로젝트 전용 지침`n- 시험`n"
$list = Join-Path $root 'targets.txt'
try {
    New-Item -ItemType Directory -Force -Path $root | Out-Null
    Copy-Item -Recurse -LiteralPath $orig -Destination $src

    if ($Part -eq 'one') {
        # 1. 빈 대상: 비교 1 → -Apply로 지침까지 만듦 → 비교 0
        $t1 = New-Target 't1'
        $r = Run @('-UnityProject', $t1, '-Source', $src)
        Check '빈 대상 비교는 1' ($r.Code -eq 1) $r.Out
        # 코드 페이지 949인 따로 된 콘솔에서 한 대상만 봐도 (UTF-8로 맞춘 -All의 자식이 아니어도) 정의 검사 줄이 깨지지 않는다
        $cp949 = Join-Path $root 'cp949.txt'
        Start-Process cmd -WindowStyle Hidden -Wait -ArgumentList "/c chcp 949>nul & powershell -NoProfile -ExecutionPolicy Bypass -File `"$sync`" -UnityProject `"$t1`" -Source `"$src`" > `"$cp949`""
        $text = [System.IO.File]::ReadAllText($cp949, [System.Text.Encoding]::GetEncoding(949))
        Check '코드 페이지 949에서도 정의 검사 한글' ($text -match '\[통과\] self-reviewer\.md' -and $text -match '원본:') $text
        $r = Run @('-UnityProject', $t1, '-Source', $src, '-Apply')
        Check '빈 대상 -Apply는 0' ($r.Code -eq 0) $r.Out
        Check '지침이 없으면 만듦' ((Read (Join-Path $t1 'REVIEW_GUIDELINES.md')) -eq (Read (Join-Path $src 'REVIEW_GUIDELINES.md')))
        $r = Run @('-UnityProject', $t1, '-Source', $src)
        Check '맞춘 뒤 비교는 0' ($r.Code -eq 0) $r.Out
        # 2026-10-27: 서브에이전트 실수 목록은 퍼지고, 외부 에이전트 덧붙임(prompts)은 서버 전용이라 퍼지지 않는다
        Check '서브에이전트 실수 목록 복사' ((Read (Join-Path $t1 '.claude\mistakes\self-reviewer.md')) -eq (Read (Join-Path $src '.claude\mistakes\self-reviewer.md')))
        Check 'prompts는 복사 안 함' (-not (Test-Path -LiteralPath (Join-Path $t1 'prompts')))

        # 2. 지침만 프로젝트에 맞춰 고침: 비교 0 · 프로젝트 지침 표시 · -Apply가 덮지 않음
        Set-Text (Join-Path $t1 'REVIEW_GUIDELINES.md') $custom
        $r = Run @('-UnityProject', $t1, '-Source', $src)
        Check '고친 지침만 다르면 비교 0' ($r.Code -eq 0) $r.Out
        Check '프로젝트 지침으로 표시' ($r.Out -match '프로젝트 지침') $r.Out
        $r = Run @('-UnityProject', $t1, '-Source', $src, '-Apply')
        Check '고친 지침 -Apply는 0' ($r.Code -eq 0) $r.Out
        Check '고친 지침을 덮지 않음' ((Read (Join-Path $t1 'REVIEW_GUIDELINES.md')) -eq $custom)

        # 3. 동기화 대상(CLAUDE.md)을 직접 고침 + 고친 지침: -Apply 멈춤(1) · -Force는 CLAUDE.md만 덮고 백업, 지침은 그대로
        Set-Text (Join-Path $t1 'CLAUDE.md') "# 직접 고침`n"
        # 2026-10-27: 비교 요약이 '다름'이 있으면 -Apply가 멈춘다고 안내 (예전엔 "-Apply로 맞출 수 있습니다")
        $r = Run @('-UnityProject', $t1, '-Source', $src)
        Check "'다름'이 있으면 요약이 -Force 안내" ($r.Code -eq 1 -and $r.Out -match '-Apply는 멈춥니다' -and $r.Out -match '-Apply -Force' -and $r.Out -notmatch '-Apply로 맞출 수 있습니다') $r.Out
        # 다른 파일이 하나뿐일 때 결과 줄에 개수가 나옴 (PowerShell 5.1 원소 하나 배열 풀림)
        Check '하나만 다를 때 개수 1' ($r.Out -match '동기화 대상 1개가') $r.Out
        $r = Run @('-UnityProject', $t1, '-Source', $src, '-Apply')
        Check '고친 CLAUDE.md면 -Apply 멈춤' ($r.Code -eq 1 -and $r.Out -match '멈춤') $r.Out
        Check '멈춤 때 아무것도 안 바뀜' ((Read (Join-Path $t1 'CLAUDE.md')) -eq "# 직접 고침`n")
        $r = Run @('-UnityProject', $t1, '-Source', $src, '-Apply', '-Force')
        Check '-Force는 0' ($r.Code -eq 0) $r.Out
        Check '-Force가 CLAUDE.md를 맞춤' ((Read (Join-Path $t1 'CLAUDE.md')) -eq (Read (Join-Path $src 'CLAUDE.md')))
        Check '-Force도 고친 지침은 그대로' ((Read (Join-Path $t1 'REVIEW_GUIDELINES.md')) -eq $custom)
        Check '-Force 백업에 고친 CLAUDE.md' (@(Get-ChildItem -Recurse -LiteralPath (Join-Path $t1 'review_tmp\sync-backup') -Filter 'CLAUDE.md').Count -eq 1)
    }

    if ($Part -eq 'all') {
        # 4. -All: 같은 대상 · 뒤처진 대상 · 없는 폴더 → 종료 2(가장 나쁜 값), 요약에 각각
        $t1 = New-SyncedTarget 't1'
        Set-Text (Join-Path $t1 'REVIEW_GUIDELINES.md') $custom
        $t3 = Join-Path $root 't3'; Copy-Item -Recurse -LiteralPath $t1 -Destination $t3
        Set-Text (Join-Path $t3 '.claude\commands\self-review.md') "직접 고침`n"
        [System.IO.File]::WriteAllLines($list, @('# 시험 대상', $t1, $t3, (Join-Path $root 'no-such')))
        $r = Run @('-All', '-Source', $src, '-TargetsFile', $list)
        Check '-All 종료 코드는 가장 나쁜 값(2)' ($r.Code -eq 2) $r.Out
        Check '-All 같은 대상 표시' ($r.Out -match "\[같음\s*\] $([regex]::Escape($t1))") $r.Out
        Check '-All 뒤처진 대상과 파일 표시' ($r.Out -match "\[뒤처짐\] $([regex]::Escape($t3))" -and $r.Out -match 'self-review\.md') $r.Out
        Check '-All 오류 대상 표시' ($r.Out -match '\[오류\s*\]') $r.Out
        [System.IO.File]::WriteAllLines($list, @($t1, $t3))
        $r = Run @('-All', '-Source', $src, '-TargetsFile', $list)
        Check '-All 뒤처짐만 있으면 1' ($r.Code -eq 1) $r.Out

        # -All 요약에 참고(프로젝트 지침) · 설정(빠진 훅 이름)과 등록 명령이 보이고, 대상 줄의 상대 경로 · 끝 구분자를 처리
        Set-Text (Join-Path $t1 '.claude\settings.json') '{ "hooks": {} }'
        [System.IO.File]::WriteAllLines($list, @('t1\'))   # 목록 파일 폴더 기준 상대 경로 + 끝 \
        $r = Run @('-All', '-Source', $src, '-TargetsFile', $list)
        Check '-All 참고 · 설정만 있으면 0' ($r.Code -eq 0) $r.Out
        Check '-All 참고: 프로젝트 지침' ($r.Out -match '참고:\s+REVIEW_GUIDELINES\.md \(project-guide\)') $r.Out
        Check '-All 설정: 빠진 훅 · 허용 줄 이름' ($r.Out -match '설정:\s+빠진 훅 Stop stop_check\.py \(\*\)' -and $r.Out -match '설정:\s+빠진 허용 Bash\(unity status:\*\)') $r.Out
        Check '-All 파일이 다 맞으면 등록 명령' ($r.Out -match '설정 맞추기.*python -I ".*add_hooks\.py" -All' -and $r.Out -notmatch '파일 맞추기') $r.Out
        Check '-All 상대 경로 대상 찾음' ($r.Out -match "\[같음\s*\] $([regex]::Escape($t1)) ") $r.Out

        # 잘못된 조합
        $r = Run @('-All', '-Force', '-Source', $src, '-TargetsFile', $list)
        Check '-All -Force(-Apply 없음) 거절(2)' ($r.Code -eq 2) $r.Out
        $r = Run @('-Source', $src)
        Check '대상 없음 거절(2)' ($r.Code -eq 2) $r.Out
    }

    if ($Part -eq 'allapply') {
        # 5. -All -Apply: 없음만 있는 대상은 맞추고, '다름'이 있는 대상은 멈춤(손대지 않음) → -Force면 둘 다 맞추고 백업
        $t5 = New-Target 't5'
        $t6 = New-SyncedTarget 't6'
        Set-Text (Join-Path $t6 'CLAUDE.md') "# 직접 고침`n"
        [System.IO.File]::WriteAllLines($list, @($t5, $t6))
        $r = Run @('-All', '-Apply', '-Source', $src, '-TargetsFile', $list)
        Check '-All -Apply 멈춘 대상이 있으면 1' ($r.Code -eq 1) $r.Out
        Check '-All -Apply 요약: 맞춤 · 멈춤' ($r.Out -match "\[맞춤\s*\] $([regex]::Escape($t5)) " -and $r.Out -match "\[멈춤\s*\] $([regex]::Escape($t6)) " -and $r.Out -match '맞출 것: CLAUDE\.md \(differ\)' -and $r.Out -match '멈춤 1 · 복사 후 다름 0 · 오류 0' -and $r.Out -notmatch '\[복사 후 다름\]') $r.Out
        Check '-All -Apply 없음만 있던 대상은 맞춰짐' ((Run @('-UnityProject', $t5, '-Source', $src)).Code -eq 0)
        Check '-All -Apply 멈춘 대상은 그대로' ((Read (Join-Path $t6 'CLAUDE.md')) -eq "# 직접 고침`n")
        $r = Run @('-All', '-Apply', '-Force', '-Source', $src, '-TargetsFile', $list)
        Check '-All -Apply -Force는 0' ($r.Code -eq 0) $r.Out
        Check '-All -Apply -Force 덮고 백업' ((Read (Join-Path $t6 'CLAUDE.md')) -eq (Read (Join-Path $src 'CLAUDE.md')) -and (Test-Path -LiteralPath (Join-Path $t6 'review_tmp\sync-backup')) -and $r.Out -match '백업: ') $r.Out
    }

    if ($Part -eq 'history') {
        # 6. 원본 이력으로 가름. v1 → 대상을 맞춤 → v2(기본 지침 · CLAUDE.md 바뀜, 스크립트 둘 지움)
        $gone = '.claude\scripts\gone_guard.py'; $gone2 = '.claude\scripts\gone_used.py'; $gone3 = '.claude\scripts\gone_helper.py'
        foreach ($f in @($gone, $gone3)) { Set-Text (Join-Path $src $f) "pass`n" }
        Set-Text (Join-Path $src $gone2) "from gone_helper import x`n"
        & git -C $src init -q
        Save-Source 'v1'
        $t7 = New-SyncedTarget 't7'
        $oldClaude = Read (Join-Path $t7 'CLAUDE.md')
        Set-Text (Join-Path $src 'REVIEW_GUIDELINES.md') "# 기본 지침 v2`n"
        Set-Text (Join-Path $src 'CLAUDE.md') "# 새 판`n"
        foreach ($f in @($gone, $gone2, $gone3)) { Remove-Item -LiteralPath (Join-Path $src $f) }
        Save-Source 'v2'
        Set-Text (Join-Path $t7 '.claude\settings.json') '{ "hooks": { "Stop": [ { "hooks": [ { "type": "command", "command": "python -I \"$CLAUDE_PROJECT_DIR/.claude/scripts/gone_used.py\"" } ] } ] } }'
        # 줄 끝만 바뀐 사본도 옛 판으로 (원본이 LF면 CRLF로, 원본이 CRLF로 받은 것이면 그대로)
        $crlf = $oldClaude.Replace("`r`n", "`n").Replace("`n", "`r`n")
        Set-Text (Join-Path $t7 'CLAUDE.md') $crlf
        [System.IO.File]::WriteAllLines($list, @($t7))
        $r = Run @('-All', '-Source', $src, '-TargetsFile', $list)
        Check '손대지 않은 기본 지침은 옛 판(1)' ($r.Code -eq 1 -and $r.Out -match 'REVIEW_GUIDELINES\.md \(old-default\)') $r.Out
        Check '손대지 않은 동기화 파일은 옛 판' ($r.Out -match 'CLAUDE\.md \(old\)') $r.Out
        Check '원본에서 지운 파일은 지울 것, 등록이 남았으면 참고' ($r.Out -match '맞출 것: \S*gone_guard\.py \(removed\)' -and $r.Out -match '참고:\s+\S*gone_used\.py \(removed-in-use\)') $r.Out
        Check '등록이 남은 훅이 부르는 도우미도 지우지 않음' ($r.Out -match '참고:\s+\S*gone_helper\.py \(removed-in-use\)') $r.Out
        Check '파일이 덜 맞으면 복사 명령만' ($r.Out -match '파일 맞추기.*Sync-ProjectFiles\.ps1" -All -Apply' -and $r.Out -notmatch 'add_hooks\.py" -All') $r.Out

        $review = Join-Path $t7 '.claude\commands\self-review.md'
        Set-Text $review "직접 고침`n"
        $r = Run @('-UnityProject', $t7, '-Source', $src, '-Apply')
        Check '직접 고친 파일이 섞이면 멈춤 · 그 파일만 말함' ($r.Code -eq 1 -and $r.Out -match '멈춤' -and $r.Out -match '(?m)^  \.claude/commands/self-review\.md' -and $r.Out -notmatch '(?m)^  CLAUDE\.md') $r.Out
        Check '멈추면 옛 판도 지울 것도 그대로' ((Test-Path -LiteralPath (Join-Path $t7 $gone)) -and (Read (Join-Path $t7 'CLAUDE.md')) -eq $crlf)

        Copy-Item -Force -LiteralPath (Join-Path $src '.claude\commands\self-review.md') -Destination $review
        $r = Run @('-All', '-Apply', '-Source', $src, '-TargetsFile', $list)
        Check '옛 판은 -Force 없이 갱신 · 백업 없음' ($r.Code -eq 0 -and (Read (Join-Path $t7 'CLAUDE.md')) -eq "# 새 판`n" -and (Read (Join-Path $t7 'REVIEW_GUIDELINES.md')) -eq "# 기본 지침 v2`n" -and -not (Test-Path -LiteralPath (Join-Path $t7 'review_tmp'))) $r.Out
        Check '원본에서 지운 파일은 지움, 등록이 남은 것은 둠' (-not (Test-Path -LiteralPath (Join-Path $t7 $gone)) -and (Test-Path -LiteralPath (Join-Path $t7 $gone2)) -and (Test-Path -LiteralPath (Join-Path $t7 $gone3))) $r.Out
        Check '요약: 복사한 것과 지운 것을 가름' ($r.Out -match '복사:\s+CLAUDE\.md' -and $r.Out -match '지움:\s+\S*gone_guard\.py' -and $r.Out -notmatch '복사:\s+\S*gone_guard\.py') $r.Out
        Check '맞춘 뒤에는 등록 명령' ($r.Out -match '남은 훅 Stop gone_used\.py' -and $r.Out -match 'add_hooks\.py" -All') $r.Out

        Set-Text (Join-Path $t7 $gone) "my own`n"
        Set-Text (Join-Path $t7 'REVIEW_GUIDELINES.md') $custom
        $r = Run @('-UnityProject', $t7, '-Source', $src)
        Check '같은 이름이라도 내용이 다르면 대상 것' ($r.Code -eq 0 -and $r.Out -match 'Unity에만 있음\s+\.claude/scripts/gone_guard\.py') $r.Out
        Check '고친 기본 지침은 프로젝트 지침(0)' ($r.Out -match '프로젝트 지침\s+REVIEW_GUIDELINES\.md') $r.Out
    }
}
finally {
    Remove-Item -Recurse -Force -LiteralPath $root -ErrorAction SilentlyContinue
}
if ($fail -eq 0) { exit 0 } else { Write-Host "실패 $fail"; exit 1 }
