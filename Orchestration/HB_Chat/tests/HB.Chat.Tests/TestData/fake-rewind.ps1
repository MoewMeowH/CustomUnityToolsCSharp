# fake claude for rewinding files (RoomUndoTests): answers initialize and rewind_files on stdin like CLI 2.1.355 and ends when stdin closes.
# It reads what fake-claude.ps1 'edit' kept in <root>/file-history/<session>. Like the real one it overwrites files changed later without a word,
# says success for a file it could not write, and lets the transcript grow a little just by starting.
# -Break: 'fail' = the real rewind answers with an error after the files were written, 'silent' = ends without an answer,
# 'empty' = leaves the files empty and says success (2.1.355 does that to a file another program holds a lock on). ASCII only.
param([string]$Sid, [string]$Root, [string]$Transcript, [string]$Break)
[Console]::OutputEncoding = [Text.Encoding]::UTF8
[Console]::InputEncoding = [Text.Encoding]::UTF8
function Emit([string]$line) { [Console]::Out.WriteLine($line); [Console]::Out.Flush() }
function Answer([string]$id, $response) { Emit (ConvertTo-Json @{ type = 'control_response'; response = @{ subtype = 'success'; request_id = $id; response = $response } } -Depth 6 -Compress) }

[IO.File]::AppendAllText($Transcript, '{"type":"mode","mode":"normal","sessionId":"' + $Sid + '"}' + "`n")
while ($null -ne ($line = [Console]::In.ReadLine())) {
    if (-not $line.Trim()) { continue }
    $msg = $line | ConvertFrom-Json
    if ($msg.request.subtype -eq 'initialize') { Answer $msg.request_id @{}; continue }
    if ($msg.request.subtype -ne 'rewind_files') { continue }
    if ($Break -eq 'silent') { [Console]::Error.WriteLine('no such session'); exit 1 }
    # the oldest copy of each file from that message on is what the file was before it
    $was = [ordered]@{}
    $found = $false
    foreach ($kept in @(Get-ChildItem (Join-Path $Root "file-history\$Sid") -Filter *.json -ErrorAction SilentlyContinue | Sort-Object Name)) {
        $turn = Get-Content -Raw -Encoding UTF8 $kept.FullName | ConvertFrom-Json
        if ($turn.message -eq $msg.request.user_message_id) { $found = $true }
        if ($found) { foreach ($f in $turn.files) { if (-not $was.Contains($f.path)) { $was[$f.path] = $f.was } } }
    }
    if (-not $found) { Answer $msg.request_id @{ canRewind = $false; error = 'No file checkpoint found for this message.' }; continue }
    $changed = @()
    foreach ($path in $was.Keys) {
        $now = if (Test-Path -LiteralPath $path) { [Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) } else { $null }
        if ($now -ne $was[$path]) { $changed += $path }
    }
    if ($msg.request.dry_run) { Answer $msg.request_id @{ canRewind = $true; filesChanged = @($changed); insertions = 0; deletions = 0 }; continue }
    foreach ($path in $changed) {
        try {
            if ($Break -eq 'empty') { [IO.File]::WriteAllBytes($path, [byte[]]@()) }
            elseif ($null -eq $was[$path]) { [IO.File]::Delete($path) } else { [IO.File]::WriteAllBytes($path, [Convert]::FromBase64String($was[$path])) }
        } catch { }
    }
    if ($Break -eq 'fail') { Emit ('{"type":"control_response","response":{"subtype":"error","request_id":"' + $msg.request_id + '","error":"disk full"}}') }
    else { Answer $msg.request_id @{ canRewind = $true; skippedLinks = @() } }
}
