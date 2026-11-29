<#
.SYNOPSIS
    Renders docs/screenshot.png from made-up demo chats (no real chat data).
    Temporarily stops a running Lantern and restarts it afterwards.
#>
param([string]$Exe = (Join-Path $PSScriptRoot '..\bin\Lantern.exe'))

$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path $Exe).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ('lantern-demo-' + [guid]::NewGuid().ToString('N'))
$claude = Join-Path $work 'claude'; $data = Join-Path $work 'data'; $proj = Join-Path $claude 'projects\demo'
New-Item -ItemType Directory -Force (Join-Path $claude 'sessions'), $proj, $data | Out-Null

function Write-Jsonl([string]$path, [object[]]$entries) {
    $lines = $entries | ForEach-Object { $_ | ConvertTo-Json -Compress -Depth 20 }
    [IO.File]::WriteAllText($path, (($lines -join "`n") + "`n"), (New-Object Text.UTF8Encoding $false))
}
function Send-Hook([hashtable]$payload) {
    $psi = New-Object Diagnostics.ProcessStartInfo $Exe, 'hook'
    $psi.UseShellExecute = $false; $psi.RedirectStandardInput = $true
    $psi.EnvironmentVariables['CLAUDE_CONFIG_DIR'] = $claude; $psi.EnvironmentVariables['LANTERN_HOME'] = $data
    $p = [Diagnostics.Process]::Start($psi)
    $b = [Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Compress)); $p.StandardInput.BaseStream.Write($b, 0, $b.Length)
    $p.StandardInput.Close(); $p.WaitForExit()
}

$demo = @(
    @{ id = 'd1'; title = 'Add retry policy to payment client'; cwd = 'C:\src\payments'; events = @('UserPromptSubmit', 'Stop')
       text = "Done. **PaymentClient** now retries transient failures (timeouts, 502, 503) up to 3 times with exponential backoff and jitter.`n`n- Idempotency keys are reused across retries`n- New tests: ``RetryPolicyTests`` (6 cases, all passing)`n- Build is clean" },
    @{ id = 'd2'; title = 'Pick a caching strategy'; cwd = 'C:\src\catalog'; events = @('UserPromptSubmit', 'PreToolUse:AskUserQuestion') },
    @{ id = 'd3'; title = 'Migrate settings page to new theme'; cwd = 'C:\src\web'; events = @('UserPromptSubmit', 'PreToolUse:Bash') },
    @{ id = 'd4'; title = 'Write release notes for 2.4'; cwd = 'C:\src\docs'; events = @('SessionStart') }
)
foreach ($d in $demo) {
    $t = Join-Path $proj "$($d.id).jsonl"
    $entries = @(@{ type = 'ai-title'; aiTitle = $d.title; sessionId = $d.id })
    if ($d.text) { $entries += @{ type = 'assistant'; message = @{ role = 'assistant'; content = @(@{ type = 'text'; text = $d.text }) } } }
    Write-Jsonl $t $entries
    foreach ($e in $d.events) {
        $name, $tool = $e -split ':'
        $payload = @{ session_id = $d.id; hook_event_name = $name; cwd = $d.cwd; transcript_path = $t }
        if ($tool) { $payload.tool_name = $tool }
        Send-Hook $payload
    }
}

Add-Type -AssemblyName System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public class LanternShot {
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, int m, IntPtr w, IntPtr l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string c, string t);
  public struct RECT { public int L,T,R,B; }
}
"@
[LanternShot]::SetProcessDPIAware() | Out-Null

$running = Get-Process Lantern -ErrorAction SilentlyContinue | Select-Object -First 1
$runningPath = if ($running) { $running.Path }
Get-Process Lantern -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
$savedHome = $env:LANTERN_HOME; $savedClaude = $env:CLAUDE_CONFIG_DIR
try {
    $env:LANTERN_HOME = $data; $env:CLAUDE_CONFIG_DIR = $claude
    $proc = Start-Process $Exe -PassThru
    Start-Sleep -Seconds 3
    $h = [LanternShot]::FindWindow([NullString]::Value, 'Lantern')
    # expand the second row (the completed chat; rows sort waiting, completed, working, idle)
    $lp = [IntPtr]((96 -shl 16) -bor 100)
    [LanternShot]::PostMessage($h, 0x0201, [IntPtr]1, $lp) | Out-Null
    [LanternShot]::PostMessage($h, 0x0202, [IntPtr]0, $lp) | Out-Null
    Start-Sleep -Milliseconds 1500
    $r = New-Object LanternShot+RECT; [LanternShot]::GetWindowRect($h, [ref]$r) | Out-Null
    $bmp = New-Object Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T)
    $g = [Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen($r.L, $r.T, 0, 0, $bmp.Size)
    $out = Join-Path $PSScriptRoot 'screenshot.png'
    $bmp.Save($out, [Drawing.Imaging.ImageFormat]::Png)
    "Saved $out"
}
finally {
    if ($proc) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    $env:LANTERN_HOME = $savedHome; $env:CLAUDE_CONFIG_DIR = $savedClaude
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    if ($runningPath) { Start-Process $runningPath }
}
