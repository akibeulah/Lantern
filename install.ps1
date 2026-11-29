<#
.SYNOPSIS
    Installs Lantern for the current user.
.DESCRIPTION
    1. Builds Lantern.exe from source (or uses the prebuilt Lantern.exe next to this script).
    2. Registers Lantern's hooks in your global Claude Code settings (a backup is written first).
    3. Adds a Startup shortcut so Lantern starts when you sign in.
    4. Starts Lantern.
    Safe to run again to upgrade.
.PARAMETER InstallDir
    Where Lantern.exe is installed. Defaults to %LOCALAPPDATA%\Lantern.
.PARAMETER NoStartup
    Do not create the Startup shortcut.
.PARAMETER NoLaunch
    Do not start Lantern after installing.
#>
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Lantern'),
    [switch]$NoStartup,
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot

# ---- 1. Lantern.exe
Get-Process Lantern -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300
if (Test-Path (Join-Path $here 'src\Lantern.cs')) {
    & (Join-Path $here 'build.ps1') -OutDir $InstallDir
}
elseif (Test-Path (Join-Path $here 'Lantern.exe')) {
    New-Item -ItemType Directory -Force $InstallDir | Out-Null
    $target = Join-Path $InstallDir 'Lantern.exe'
    if ((Resolve-Path (Join-Path $here 'Lantern.exe')).Path -ne $target) {
        Get-ChildItem $InstallDir -Filter 'Lantern.old*.exe' | ForEach-Object { try { Remove-Item $_.FullName -Force } catch { } }
        if (Test-Path $target) { Rename-Item $target ('Lantern.old{0}.exe' -f [DateTime]::Now.Ticks) }
        Copy-Item (Join-Path $here 'Lantern.exe') $target
    }
}
else { throw 'Neither src\Lantern.cs nor a prebuilt Lantern.exe was found next to install.ps1.' }

$exe = Join-Path (Resolve-Path $InstallDir).Path 'Lantern.exe'

# ---- 2. Claude Code hooks
$claudeHome = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { Join-Path $env:USERPROFILE '.claude' }
New-Item -ItemType Directory -Force $claudeHome | Out-Null
$settingsPath = Join-Path $claudeHome 'settings.json'

function Remove-LanternHooks($groups) {
    $out = @()
    foreach ($g in @($groups)) {
        if ($null -eq $g) { continue }
        $kept = @($g.hooks | Where-Object { $_.command -notmatch 'Lantern\.exe' })
        if ($kept.Count -gt 0) { $g.hooks = $kept; $out += $g }
    }
    return ,$out
}

if (Test-Path $settingsPath) {
    Copy-Item $settingsPath "$settingsPath.lantern-backup" -Force
    $settings = Get-Content $settingsPath -Raw | ConvertFrom-Json
}
if ($null -eq $settings) { $settings = [pscustomobject]@{} }
if (-not $settings.PSObject.Properties['hooks']) { $settings | Add-Member -NotePropertyName hooks -NotePropertyValue ([pscustomobject]@{}) }

# Forward slashes work in both Git Bash and cmd, which Claude Code may use to run hooks.
$command = '"{0}" hook' -f ($exe -replace '\\', '/')
$events = 'SessionStart', 'UserPromptSubmit', 'PreToolUse', 'PostToolUse', 'Notification', 'Stop', 'SessionEnd'
foreach ($ev in $events) {
    $groups = @()
    if ($settings.hooks.PSObject.Properties[$ev]) { $groups = Remove-LanternHooks $settings.hooks.$ev }
    $groups += [pscustomobject]@{ hooks = @([pscustomobject]@{ type = 'command'; command = $command; timeout = 5 }) }
    $settings.hooks | Add-Member -NotePropertyName $ev -NotePropertyValue $groups -Force
}
[IO.File]::WriteAllText($settingsPath, ($settings | ConvertTo-Json -Depth 32), (New-Object Text.UTF8Encoding $false))
"Registered hooks in $settingsPath (backup: settings.json.lantern-backup)"

# ---- 3. Startup shortcut
$lnk = Join-Path ([Environment]::GetFolderPath('Startup')) 'Lantern.lnk'
if (-not $NoStartup) {
    $shell = New-Object -ComObject WScript.Shell
    $sc = $shell.CreateShortcut($lnk)
    $sc.TargetPath = $exe
    $sc.WorkingDirectory = Split-Path $exe
    $sc.Description = 'Lantern: status light for Claude Code chats'
    $sc.Save()
    "Startup shortcut: $lnk"
}

# ---- 4. Launch
if (-not $NoLaunch) { Start-Process $exe; 'Lantern is running (look for the lantern in the system tray).' }
