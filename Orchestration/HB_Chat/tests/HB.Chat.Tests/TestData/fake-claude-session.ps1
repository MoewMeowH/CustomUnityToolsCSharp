# Fake claude for resting runs (ClaudeSessionTests): one process, many turns, stream-json in and out with --replay-user-messages.
# Line shapes follow the 2.1.316 probe (2026-11-03): every turn starts with system init; the user line comes back as
# {"type":"user","isReplay":true,"uuid":...} inside its turn; background_tasks_changed carries the whole task list.
# Behaviour copied from the probe:
#  - a message that arrives while a turn runs waits in the CLI queue; queued messages are merged into ONE turn.
#  - a task that ends while a turn runs is folded into that turn (no extra turn).
#  - a task that ends while idle starts an automatic turn. If a message is queued at that moment, the automatic turn goes first.
#  - stop_task: task stopped at once, no automatic turn.
#  - stdin closed with tasks still running: keeps running until the tasks end ('server' never ends -> the app must kill it).
# Commands (first word of a user message):
#   say <text>            answer <text>
#   bg <ms> <id>          start background task <id> that ends after <ms>
#   bgfile <file> <id>    start background task <id> that ends once <file> exists (the test decides when, so load cannot change the order)
#   bgnow <id>            start background task <id> that ends when the next user message arrives
#   server <id>           start a background task that never ends
#   agent <id>            start a background subagent that never ends and reports progress all the time, also after stdin is closed (2.1.355 probe 2026-12-26)
#   fg <ms>               a turn that takes <ms> (foreground command)
#   fgfile <file>         a turn that ends once <file> exists
#   ask                   a permission request inside the turn; answer 'allow' -> result 'allowed', else 'denied'
#   bgask <file> <id>     background task that asks for permission once <file> exists (the test makes it while idle), then ends
#   die                   exit 3 in the middle of the turn
#   leave <text>          answer <text>, leaving an orphan program that holds our stdout and stderr for about 20 seconds
#   leavedie              leave the orphan, write to stderr, then exit 3 in the middle of the turn
#   leavejson             leave an orphan that keeps writing JSON lines to our stdout, then exit 3 in the middle of the turn
#   leavefg <ms>          leave the orphan, then a turn that takes <ms>
#   child                 start a program that does not hold our output (ends by itself in about 20 seconds) and answer its process id
#   sayquit <text>        answer <text> and exit at once
#   lateanswer <file> <word>  write one JSON line and exit at once; a program we leave behind answers <word> on our stdout once <file> exists
#   odd <text>            write JSON lines of unexpected shapes, then answer <text>
#   tail <file>           once stdin is closed, append one line to <file> (the real CLI writes to the transcript then) and stay until killed
#   nostop                from now on the stop_task control answers error and the task lives on
#   nostopend             the same, but the refused task ends by itself 300 ms later
#   nostopok              from now on the stop_task control answers success but the task lives on
#   nostopanswer          from now on stop_task stops the task but never answers the control
#   nointerrupt           from now on the interrupt control answers error (the app must fall back)
# Controls: interrupt (ends the running turn with error_during_execution, tasks live on), stop_task, set_model, apply_flag_settings.
# ASCII only - Windows PowerShell reads this file as ANSI.
param([string]$Sid)
[Console]::OutputEncoding = [Text.Encoding]::UTF8
[Console]::InputEncoding = [Text.Encoding]::UTF8

function Emit([string]$line) { [Console]::Out.WriteLine($line); [Console]::Out.Flush() }
function J([string]$s) { ConvertTo-Json $s -Compress }
# milliseconds (TickCount64 is not in Windows PowerShell's .NET Framework)
function Now { [long]([DateTime]::UtcNow.Ticks / 10000) }

$cost = 0.0
$model = 'claude-sonnet-5-5'
$tasks = [ordered]@{}        # id -> @{ End = tick or -1 (never); EndFile = file or $null; Ask = file or $null; Asked = bool }
$queue = New-Object System.Collections.ArrayList   # queued user messages (objects with uuid, text)
$turn = $null                # running turn: @{ End = tick; EndFile = file or $null; Text = answer; Folded = list }
$asks = @{}                  # request id -> $true while waiting for a control_response
$answers = @{}               # request id -> response object
$eof = $false
$tail = $null                # 'tail' sets the file to append to after stdin is closed
$refuseStop = $null          # 'nostop' / 'nostopend' / 'nostopok' / 'nostopanswer' set this (how stop_task fails)
$refuseInterrupt = $false    # 'nointerrupt' turns this on (interrupt answers error)
$autoPending = New-Object System.Collections.ArrayList   # ended task ids waiting for an automatic turn

function TaskList {
    $items = @()
    foreach ($k in $tasks.Keys) { $items += '{"task_id":' + (J $k) + ',"task_type":' + $(if ($tasks[$k].Beat) { '"local_agent","subagent_type":"general-purpose"' } else { '"local_bash"' }) + ',"description":' + (J ('task ' + $k)) + '}' }
    Emit ('{"type":"system","subtype":"background_tasks_changed","tasks":[' + ($items -join ',') + ']}')
}

function Result([string]$text) {
    $script:cost += 0.01
    Emit ('{"type":"result","subtype":"success","is_error":false,"result":' + (J $text) + ',"total_cost_usd":' + $script:cost.ToString([Globalization.CultureInfo]::InvariantCulture) + ',"permission_denials":[]}')
}

# cmd starts ping and exits at once: killing our process tree cannot reach ping any more
function LeaveOrphan { Start-Process -NoNewWindow -Wait:$false cmd -ArgumentList '/c', 'start /b ping -n 20 127.0.0.1'; Start-Sleep -Milliseconds 700 }
function LeaveJsonOrphan { Start-Process -NoNewWindow -Wait:$false cmd -ArgumentList '/c', 'start /b cmd /c "for /l %i in (1,1,25) do @(echo {}& ping -n 2 127.0.0.1 >nul)"'; Start-Sleep -Milliseconds 700 }

function Init { Emit ('{"type":"system","subtype":"init","session_id":"' + $Sid + '","claude_code_version":"0.0.0-fake","model":"' + $script:model + '","mcp_servers":[]}') }

function EndTask([string]$id, [string]$status) {
    $tasks.Remove($id)
    Emit ('{"type":"system","subtype":"task_notification","task_id":' + (J $id) + ',"status":"' + $status + '","output_file":""}')
    TaskList
}

# start a user turn from the queue (all queued messages merge into one turn)
function StartUserTurn {
    Init
    $texts = @()
    foreach ($m in $queue) {
        $texts += $m.text
        Emit ('{"type":"user","message":{"role":"user","content":' + (J ($texts -join "`n")) + '},"session_id":"' + $Sid + '","parent_tool_use_id":null,"uuid":' + (J $m.uuid) + ',"isReplay":true}')
    }
    $queue.Clear()
    # the app may prepend system-reminder blocks (rules-changed note) - strip them to read the command
    $body = [regex]::Replace(($texts -join "`n"), '(?s)^(?:<system-reminder>.*?</system-reminder>\s*)+', '')
    $words = $body.Trim() -split '\s+'
    $script:turn = @{ End = (Now); Text = $body; Folded = New-Object System.Collections.ArrayList }
    switch ($words[0]) {
        'say' { $script:turn.Text = ($body.Trim().Substring(3)).Trim() }
        'bg' {
            $tasks[$words[2]] = @{ End = (Now) + [int]$words[1]; Ask = $null; Asked = $false }
            TaskList
            Emit ('{"type":"system","subtype":"task_started","task_id":' + (J $words[2]) + ',"description":"bg","is_backgrounded":true,"task_type":"local_bash"}')
            $script:turn.Text = 'started ' + $words[2]
        }
        'bgfile' {
            $tasks[$words[2]] = @{ End = -1; EndFile = $words[1]; Ask = $null; Asked = $false }
            TaskList
            $script:turn.Text = 'started ' + $words[2]
        }
        'bgnow' {
            # ends exactly when the next user message arrives (the notification and the message race; the automatic turn goes first)
            $tasks[$words[1]] = @{ End = -2; Ask = $null; Asked = $false }
            TaskList
            $script:turn.Text = 'started ' + $words[1]
        }
        'server' {
            $tasks[$words[1]] = @{ End = -1; Ask = $null; Asked = $false }
            TaskList
            $script:turn.Text = 'server ' + $words[1]
        }
        'agent' {
            $tasks[$words[1]] = @{ End = -1; Ask = $null; Asked = $false; Beat = (Now) }
            TaskList
            Emit ('{"type":"system","subtype":"task_started","task_id":' + (J $words[1]) + ',"tool_use_id":' + (J ('toolu_' + $words[1])) + ',"description":' + (J ('task ' + $words[1])) + ',"subagent_type":"general-purpose","is_backgrounded":true,"task_type":"local_agent"}')
            $script:turn.Text = 'agent ' + $words[1]
        }
        'bgask' {
            $tasks[$words[2]] = @{ End = -1; Ask = $words[1]; Asked = $false }
            TaskList
            $script:turn.Text = 'agent ' + $words[2]
        }
        'fg' { $script:turn.End = (Now) + [int]$words[1]; $script:turn.Text = 'fg done' }
        'fgfile' { $script:turn.End = [long]::MaxValue; $script:turn.EndFile = $words[1]; $script:turn.Text = 'fg done' }
        'ask' {
            $asks['req_t'] = $true
            Emit '{"type":"control_request","request_id":"req_t","request":{"subtype":"can_use_tool","tool_name":"Bash","input":{"command":"git status"},"tool_use_id":"toolu_t"}}'
            $script:turn.End = [long]::MaxValue
            $script:turn.Wait = 'req_t'
        }
        'tail' { $script:tail = $words[1]; $script:turn.Text = 'tail set' }
        { $_ -in 'nostop', 'nostopend', 'nostopok', 'nostopanswer' } { $script:refuseStop = $_; $script:turn.Text = 'refusing stops' }
        'nointerrupt' { $script:refuseInterrupt = $true; $script:turn.Text = 'refusing interrupts' }
        'leave' { LeaveOrphan; $script:turn.Text = ($body.Trim().Substring(5)).Trim() }
        'leavedie' { LeaveOrphan; [Console]::Error.WriteLine('fake died'); exit 3 }
        'leavejson' { LeaveJsonOrphan; exit 3 }
        'child' { $script:turn.Text = [string](Start-Process ping.exe -ArgumentList '-n','20','127.0.0.1' -WindowStyle Hidden -PassThru).Id }
        'sayquit' { Result ($body.Trim().Substring(7)).Trim(); exit 0 }
        'lateanswer' {
            $gate = $words[1]
            [IO.File]::WriteAllText("$gate.line", '{"type":"result","subtype":"success","is_error":false,"result":"' + $words[2] + '","session_id":"' + $Sid + '"}' + "`n")
            [IO.File]::WriteAllText("$gate.cmd", "@echo off`r`n:w`r`nif not exist `"$gate`" (ping -n 1 -w 50 127.0.0.1 >nul & goto w)`r`ntype `"$gate.line`"`r`n")
            Emit '{"type":"last"}'
            Start-Process -NoNewWindow cmd -ArgumentList '/d', '/c', "`"$gate.cmd`""
            exit 0
        }
        'leavefg' { LeaveOrphan; $script:turn.End = (Now) + [int]$words[1]; $script:turn.Text = 'fg done' }
        'odd' {
            Emit '{"type":"stream_event","event":{"type":"content_block_delta","delta":"x"}}'
            Emit '{"type":"stream_event","event":{"type":"content_block_start","content_block":[1]}}'
            Emit '{"type":"assistant","message":{"model":"\ud800","content":[{"type":"text","text":"\ud800"}]}}'
            $script:turn.Text = ($body.Trim().Substring(3)).Trim()
        }
        'die' { [Console]::Error.WriteLine('fake died'); exit 3 }
        default { $script:turn.Text = 'echo ' + $body }
    }
}

function AutoTurn {
    Init
    Emit ('{"type":"assistant","message":{"model":"' + $script:model + '","content":[{"type":"text","text":' + (J ('auto ' + ($autoPending -join ','))) + '}]}}')
    $text = 'auto ' + ($autoPending -join ',')
    $autoPending.Clear()
    Result $text
}

function HandleLine([string]$line) {
    $msg = $line | ConvertFrom-Json
    if ($msg.type -eq 'user') {
        foreach ($k in @($tasks.Keys)) { if ($tasks[$k].End -eq -2) { $tasks[$k].End = 0 } }
        [void]$queue.Add([pscustomobject]@{ uuid = [string]$msg.uuid; text = [string]$msg.message.content })
        return
    }
    if ($msg.type -eq 'control_response') { $answers[$msg.response.request_id] = $msg.response.response; return }
    if ($msg.type -ne 'control_request') { return }
    $id = $msg.request_id
    switch ($msg.request.subtype) {
        'initialize' { Emit ('{"type":"control_response","response":{"subtype":"success","request_id":' + (J $id) + ',"response":{}}}') }
        'set_model' {
            $script:model = 'claude-' + $msg.request.model
            Emit ('{"type":"control_response","response":{"subtype":"success","request_id":' + (J $id) + ',"response":{"model":' + (J $script:model) + '}}}')
        }
        'apply_flag_settings' { Emit ('{"type":"control_response","response":{"subtype":"success","request_id":' + (J $id) + '}}') }
        'stop_task' {
            $t = [string]$msg.request.task_id
            if ($tasks.Contains($t) -and -not $script:refuseStop) {
                EndTask $t 'stopped'
                Emit ('{"type":"control_response","response":{"subtype":"success","request_id":' + (J $id) + ',"response":{}}}')
            } elseif ($script:refuseStop -eq 'nostopanswer') {
                if ($tasks.Contains($t)) { EndTask $t 'stopped' }
            } elseif ($script:refuseStop -eq 'nostopok') {
                Emit ('{"type":"control_response","response":{"subtype":"success","request_id":' + (J $id) + ',"response":{}}}')
            } else {
                Emit ('{"type":"control_response","response":{"subtype":"error","request_id":' + (J $id) + ',"error":"invalid_task_id"}}')
                if ($script:refuseStop -eq 'nostopend' -and $tasks.Contains($t)) { $tasks[$t].End = (Now) + 300 }
            }
        }
        'interrupt' {
            # 2.1.316 probe (2026-11-04): success at once, the running turn ends with error_during_execution (no text), background tasks live on.
            # A user message whose first word is 'nointerrupt' makes the fake refuse (the app falls back to ending the process).
            if ($script:refuseInterrupt) {
                Emit ('{"type":"control_response","response":{"subtype":"error","request_id":' + (J $id) + ',"error":"refused"}}')
            } else {
                Emit ('{"type":"control_response","response":{"subtype":"success","request_id":' + (J $id) + ',"response":{"still_queued":[]}}}')
                if ($null -ne $script:turn) {
                    $script:turn = $null
                    $script:cost += 0.01
                    Emit ('{"type":"result","subtype":"error_during_execution","is_error":true,"total_cost_usd":' + $script:cost.ToString([Globalization.CultureInfo]::InvariantCulture) + ',"permission_denials":[]}')
                }
            }
        }
        default { Emit ('{"type":"control_response","response":{"subtype":"error","request_id":' + (J $id) + ',"error":"unsupported"}}') }
    }
}

# [Console]::In.ReadLineAsync() blocks in Windows PowerShell (synchronized reader) - read the raw stream so timers keep running
$stdin = New-Object IO.StreamReader([Console]::OpenStandardInput(), (New-Object Text.UTF8Encoding $false))
$read = $stdin.ReadLineAsync()
while ($true) {
    # input
    if (-not $eof -and $read.Wait(20)) {
        $line = $read.Result
        if ($null -eq $line) { $eof = $true } else { if ($line.Trim()) { HandleLine $line }; $read = $stdin.ReadLineAsync() }
    } elseif ($eof) { Start-Sleep -Milliseconds 20 }

    $now = Now
    # background tasks: permission asks and ends
    foreach ($k in @($tasks.Keys)) {
        $t = $tasks[$k]
        if ($t.Beat -and $now -ge $t.Beat) {
            # no task_type on progress lines (2.1.355 probe)
            $t.Beat = $now + 100
            Emit ('{"type":"system","subtype":"task_progress","task_id":' + (J $k) + ',"tool_use_id":' + (J ('toolu_' + $k)) + ',"description":"Running step","subagent_type":"general-purpose","usage":{"tool_uses":3}}')
        }
        if ($null -ne $t.Ask -and -not $t.Asked -and (Test-Path -LiteralPath $t.Ask)) {
            $t.Asked = $true
            $asks[('req_' + $k)] = $true
            Emit ('{"type":"control_request","request_id":' + (J ('req_' + $k)) + ',"request":{"subtype":"can_use_tool","tool_name":"Bash","input":{"command":"echo ' + $k + '"},"agent_id":"a1","tool_use_id":"toolu_' + $k + '"}}')
        }
        if ($t.Asked -and $answers.Contains('req_' + $k)) {
            $status = if ($answers['req_' + $k].behavior -eq 'allow') { 'completed' } else { 'failed' }
            $answers.Remove('req_' + $k)
            EndTask $k $status
            if ($null -ne $turn) { [void]$turn.Folded.Add($k) } else { [void]$autoPending.Add($k) }
            continue
        }
        if ($null -ne $t.EndFile -and (Test-Path -LiteralPath $t.EndFile)) { $t.End = 0 }
        if ($t.End -ge 0 -and $now -ge $t.End) {
            EndTask $k 'completed'
            if ($null -ne $turn) { [void]$turn.Folded.Add($k) } else { [void]$autoPending.Add($k) }
        }
    }

    # running turn
    if ($null -ne $turn) {
        if ($turn.Wait -and $answers.Contains($turn.Wait)) {
            $d = $answers[$turn.Wait]; $answers.Remove($turn.Wait)
            $turn.Text = if ($d.behavior -eq 'allow') { 'allowed' } else { 'denied' }
            $turn.Wait = $null
            $turn.End = $now
        }
        if ($null -ne $turn.EndFile -and (Test-Path -LiteralPath $turn.EndFile)) { $turn.End = $now }
        if ($now -ge $turn.End) {
            $text = $turn.Text
            if ($turn.Folded.Count -gt 0) { $text += ' (also ended: ' + ($turn.Folded -join ',') + ')' }
            $turn = $null
            Result $text
        }
        continue
    }

    # idle: automatic turn first, then queued user messages
    if ($autoPending.Count -gt 0) { AutoTurn; continue }
    if ($queue.Count -gt 0) { StartUserTurn; continue }
    if ($eof -and $null -ne $tail) { [IO.File]::AppendAllText($tail, '{"type":"last-prompt"}' + "`n"); Start-Sleep -Seconds 60 }
    if ($eof -and $tasks.Count -eq 0) { break }
}
