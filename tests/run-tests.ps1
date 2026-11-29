<#
.SYNOPSIS
    End-to-end tests for Lantern.exe's hook handler and status/title/output parsing.
    Runs against a throwaway CLAUDE_CONFIG_DIR / LANTERN_HOME, never your real settings.
.PARAMETER Exe
    Lantern.exe to test. Defaults to ..\bin\Lantern.exe.
#>
param([string]$Exe = (Join-Path $PSScriptRoot '..\bin\Lantern.exe'))

$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ('lantern-tests-' + [guid]::NewGuid().ToString('N'))
$claude = Join-Path $work 'claude'
$data = Join-Path $work 'data'
$registry = Join-Path $claude 'sessions'
$projects = Join-Path $claude 'projects\demo'
New-Item -ItemType Directory -Force $registry, $projects, $data | Out-Null
$env:CLAUDE_CONFIG_DIR = $claude
$env:LANTERN_HOME = $data

$script:passed = 0
$script:failed = 0
function Check([string]$name, $actual, $expected) {
    if ("$actual" -ceq "$expected") { $script:passed++; Write-Host "  PASS  $name" }
    else { $script:failed++; Write-Host "  FAIL  $name`n        expected: $expected`n        actual:   $actual" }
}

# Feeds raw bytes to "Lantern.exe <mode>" on stdin and returns stdout + exit code.
function Invoke-Lantern([string]$mode, [byte[]]$stdin = @()) {
    $psi = New-Object Diagnostics.ProcessStartInfo $Exe, $mode
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $psi.EnvironmentVariables['CLAUDE_CONFIG_DIR'] = $claude
    $psi.EnvironmentVariables['LANTERN_HOME'] = $data
    $p = [Diagnostics.Process]::Start($psi)
    if ($stdin.Length -gt 0) { $p.StandardInput.BaseStream.Write($stdin, 0, $stdin.Length) }
    $p.StandardInput.Close()
    $out = $p.StandardOutput.ReadToEnd()
    $p.WaitForExit()
    [pscustomobject]@{ Out = $out; Code = $p.ExitCode }
}

function Send-Hook([hashtable]$payload, [switch]$Bom) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Compress -Depth 10))
    if ($Bom) { $bytes = [byte[]](0xEF, 0xBB, 0xBF) + $bytes }
    (Invoke-Lantern 'hook' $bytes).Code
}

function Get-Record([string]$sid) {
    $f = Join-Path $data "sessions\$sid.json"
    if (Test-Path $f) { [IO.File]::ReadAllText($f, [Text.Encoding]::UTF8) | ConvertFrom-Json } else { $null }
}

# Windows PowerShell 5.1 does not unroll a top-level JSON array; the pipeline does.
function Get-Dump { (Invoke-Lantern 'dump').Out | ConvertFrom-Json | ForEach-Object { $_ } }

function Write-Jsonl([string]$path, [object[]]$entries) {
    $lines = $entries | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 20 }
    [IO.File]::WriteAllText($path, (($lines -join "`n") + "`n"), (New-Object Text.UTF8Encoding $false))
}

function Write-Registry([int]$procId, [string]$sid, [string]$status, [int]$offsetSeconds = 0) {
    $ms = [DateTimeOffset]::UtcNow.AddSeconds($offsetSeconds).ToUnixTimeMilliseconds()
    $json = @{ pid = $procId; sessionId = $sid; cwd = 'C:\work\demo'; status = $status; statusUpdatedAt = $ms } | ConvertTo-Json -Compress
    [IO.File]::WriteAllText((Join-Path $registry "$procId.json"), $json)
}

# Long-running dummy processes stand in for live claude.exe processes in the registry.
$dummies = 1..3 | ForEach-Object {
    Start-Process powershell -ArgumentList '-NoProfile', '-Command', 'Start-Sleep 300' -WindowStyle Hidden -PassThru
}

try {
    # ------------------------------------------------------------------ hook state machine
    Write-Host 'Hook state machine'
    $sid = 'sess-a'
    $base = @{ session_id = $sid; cwd = 'C:\work\demo'; transcript_path = (Join-Path $projects 'sess-a.jsonl') }
    $steps = @(
        @{ e = @{ hook_event_name = 'SessionStart'; source = 'startup' }; want = 'idle' },
        @{ e = @{ hook_event_name = 'UserPromptSubmit' }; want = 'working' },
        @{ e = @{ hook_event_name = 'PreToolUse'; tool_name = 'Bash' }; want = 'working' },
        @{ e = @{ hook_event_name = 'Notification'; notification_type = 'permission_prompt'; message = 'needs permission' }; want = 'waiting' },
        @{ e = @{ hook_event_name = 'PostToolUse'; tool_name = 'Bash' }; want = 'working' },
        @{ e = @{ hook_event_name = 'PreToolUse'; tool_name = 'AskUserQuestion' }; want = 'waiting' },
        @{ e = @{ hook_event_name = 'PostToolUse'; tool_name = 'AskUserQuestion' }; want = 'working' },
        @{ e = @{ hook_event_name = 'PreToolUse'; tool_name = 'ExitPlanMode' }; want = 'waiting' },
        @{ e = @{ hook_event_name = 'PostToolUse'; tool_name = 'ExitPlanMode' }; want = 'working' },
        @{ e = @{ hook_event_name = 'Stop' }; want = 'completed' },
        @{ e = @{ hook_event_name = 'Notification'; notification_type = 'idle_prompt'; message = 'waiting for input' }; want = 'completed' },
        @{ e = @{ hook_event_name = 'SessionStart'; source = 'compact' }; want = 'completed' },
        @{ e = @{ hook_event_name = 'SessionStart'; source = 'clear' }; want = 'idle' }
    )
    $i = 0
    foreach ($s in $steps) {
        $i++
        $payload = $base.Clone(); foreach ($k in $s.e.Keys) { $payload[$k] = $s.e[$k] }
        $code = Send-Hook $payload
        $label = $s.e.hook_event_name + $(if ($s.e.tool_name) { " $($s.e.tool_name)" } elseif ($s.e.notification_type) { " $($s.e.notification_type)" } elseif ($s.e.source) { " $($s.e.source)" } else { '' })
        Check "step $i $label -> $($s.want)" (Get-Record $sid).state $s.want
        if ($code -ne 0) { Check "step $i exit code" $code 0 }
    }
    $payload = $base.Clone(); $payload.hook_event_name = 'SessionEnd'
    Send-Hook $payload | Out-Null
    Check 'SessionEnd removes the record' (Test-Path (Join-Path $data "sessions\$sid.json")) $false

    Write-Host 'Hook robustness'
    Check 'UTF-8 BOM on stdin is accepted' (Send-Hook @{ session_id = 'sess-bom'; hook_event_name = 'UserPromptSubmit' } -Bom) 0
    Check 'record written despite BOM' (Get-Record 'sess-bom').state 'working'
    Check 'garbage stdin exits 0' (Invoke-Lantern 'hook' ([Text.Encoding]::UTF8.GetBytes('not json'))).Code 0
    Check 'empty stdin exits 0' (Invoke-Lantern 'hook').Code 0
    Check 'missing session_id writes nothing' ((Send-Hook @{ hook_event_name = 'Stop' }) -eq 0 -and (Get-ChildItem (Join-Path $data 'sessions')).Count -eq 1) $true
    Check 'unicode cwd round-trips' ((Send-Hook @{ session_id = 'sess-bom'; hook_event_name = 'Stop'; cwd = 'C:\work\caf' + [char]0xE9 }) -eq 0 -and (Get-Record 'sess-bom').cwd -eq ('C:\work\caf' + [char]0xE9)) $true
    Remove-Item (Join-Path $data 'sessions\sess-bom.json')

    # ------------------------------------------------------------------ dump: titles, output, registry merge
    Write-Host 'Titles, last output and registry merge'

    # B: hook-tracked, custom title overrides AI title, markdown is cleaned
    $tB = Join-Path $projects 'sess-b.jsonl'
    Write-Jsonl $tB @(
        @{ type = 'ai-title'; aiTitle = 'Refactor billing sync'; sessionId = 'sess-b' },
        @{ type = 'user'; message = @{ role = 'user'; content = 'go' } },
        @{ type = 'assistant'; message = @{ role = 'assistant'; content = @(@{ type = 'text'; text = "## Done`n**Build** passed and ``3 tests`` added. See [the docs](https://example.com)." }) } },
        @{ type = 'assistant'; message = @{ role = 'assistant'; content = @(@{ type = 'tool_use'; name = 'Bash'; input = @{ command = 'ls' } }) } },
        @{ type = 'custom-title'; customTitle = 'Billing sync v2'; sessionId = 'sess-b' }
    )
    Send-Hook @{ session_id = 'sess-b'; hook_event_name = 'UserPromptSubmit'; cwd = 'C:\work\billing'; transcript_path = $tB } | Out-Null
    Send-Hook @{ session_id = 'sess-b'; hook_event_name = 'Stop'; cwd = 'C:\work\billing'; transcript_path = $tB } | Out-Null

    # C: registry only (opened before Lantern), busy, transcript found by session id, pending question
    Write-Jsonl (Join-Path $projects 'sess-c.jsonl') @(
        @{ type = 'ai-title'; aiTitle = 'Pick a database'; sessionId = 'sess-c' },
        @{ type = 'assistant'; message = @{ role = 'assistant'; content = @(@{ type = 'text'; text = 'Some earlier text' }) } },
        @{ type = 'assistant'; message = @{ role = 'assistant'; content = @(@{ type = 'tool_use'; name = 'AskUserQuestion'; input = @{ questions = @(@{ question = 'Which database?'; options = @(@{ label = 'Postgres' }, @{ label = 'SQLite' }) }) } }) } }
    )
    Write-Registry $dummies[0].Id 'sess-c' 'busy'

    # D: hook says working, registry later says idle (Esc interrupt: no Stop hook)
    Send-Hook @{ session_id = 'sess-d'; hook_event_name = 'UserPromptSubmit'; cwd = 'C:\work\d' } | Out-Null
    Write-Registry $dummies[1].Id 'sess-d' 'idle' 30

    # E -> F: same process moved to a new session (/clear); old record must go
    $recE = @{ sessionId = 'sess-e'; state = 'working'; since = [DateTime]::UtcNow.Ticks; updated = [DateTime]::UtcNow.Ticks; pid = $dummies[2].Id }
    [IO.File]::WriteAllText((Join-Path $data 'sessions\sess-e.json'), ($recE | ConvertTo-Json -Compress))
    Write-Registry $dummies[2].Id 'sess-f' 'idle'

    # G: owning process is gone
    $recG = @{ sessionId = 'sess-g'; state = 'working'; since = [DateTime]::UtcNow.Ticks; updated = [DateTime]::UtcNow.Ticks; pid = 999999 }
    [IO.File]::WriteAllText((Join-Path $data 'sessions\sess-g.json'), ($recG | ConvertTo-Json -Compress))

    # H: registry file for a dead process is ignored
    [IO.File]::WriteAllText((Join-Path $registry '999998.json'), (@{ pid = 999998; sessionId = 'sess-h'; status = 'busy' } | ConvertTo-Json -Compress))

    $rows = @(Get-Dump)
    $by = @{}; foreach ($r in $rows) { $by[$r.sessionId] = $r }

    Check 'chat count (b, c, d, f)' (($rows | ForEach-Object { $_.sessionId } | Sort-Object) -join ',') 'sess-b,sess-c,sess-d,sess-f'
    Check 'B state' $by['sess-b'].state 'completed'
    Check 'B custom title wins over AI title' $by['sess-b'].title 'Billing sync v2'
    Check 'B last output is cleaned markdown' $by['sess-b'].lastOutput "Done`nBuild passed and 3 tests added. See the docs."
    Check 'C registry-only busy -> working' $by['sess-c'].state 'working'
    Check 'C title from transcript found by id' $by['sess-c'].title 'Pick a database'
    Check 'C pending question shown' $by['sess-c'].lastOutput ("Question:`nWhich database?`n  " + [char]0x2022 + " Postgres`n  " + [char]0x2022 + " SQLite")
    Check 'D Esc interrupt -> idle' $by['sess-d'].state 'idle'
    Check 'D no transcript -> fallback title' $by['sess-d'].title 'New chat'
    Check 'E stale record deleted' (Test-Path (Join-Path $data 'sessions\sess-e.json')) $false
    Check 'G dead process record deleted' (Test-Path (Join-Path $data 'sessions\sess-g.json')) $false
    Check 'order: waiting, completed, working, idle' (($rows | ForEach-Object { $_.state }) -join ',') 'completed,working,idle,idle'
}
finally {
    $dummies | ForEach-Object { try { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue } catch { } }
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host "$($script:passed) passed, $($script:failed) failed"
if ($script:failed -gt 0) { throw "$($script:failed) test(s) failed" }
