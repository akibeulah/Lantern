<#
.SYNOPSIS
    Removes Lantern: stops it, removes its hooks from Claude Code settings, deletes the Startup
    shortcut, the program folder and (unless -KeepData) its data folder.
#>
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Lantern'),
    [switch]$KeepData
)

$ErrorActionPreference = 'Stop'
Get-Process Lantern -ErrorAction SilentlyContinue | Stop-Process -Force

$claudeHome = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { Join-Path $env:USERPROFILE '.claude' }
$settingsPath = Join-Path $claudeHome 'settings.json'
if (Test-Path $settingsPath) {
    $settings = Get-Content $settingsPath -Raw | ConvertFrom-Json
    if ($settings -and $settings.PSObject.Properties['hooks']) {
        Copy-Item $settingsPath "$settingsPath.lantern-backup" -Force
        foreach ($p in @($settings.hooks.PSObject.Properties)) {
            $out = @()
            foreach ($g in @($p.Value)) {
                if ($null -eq $g) { continue }
                $kept = @($g.hooks | Where-Object { $_.command -notmatch 'Lantern\.exe' })
                if ($kept.Count -gt 0) { $g.hooks = $kept; $out += $g }
            }
            if ($out.Count -gt 0) { $settings.hooks | Add-Member -NotePropertyName $p.Name -NotePropertyValue $out -Force }
            else { $settings.hooks.PSObject.Properties.Remove($p.Name) }
        }
        [IO.File]::WriteAllText($settingsPath, ($settings | ConvertTo-Json -Depth 32), (New-Object Text.UTF8Encoding $false))
        "Removed Lantern hooks from $settingsPath"
    }
}

$lnk = Join-Path ([Environment]::GetFolderPath('Startup')) 'Lantern.lnk'
if (Test-Path $lnk) { Remove-Item $lnk -Force; 'Removed Startup shortcut' }

Start-Sleep -Milliseconds 500
if (Test-Path $InstallDir) {
    try { Remove-Item $InstallDir -Recurse -Force; "Removed $InstallDir" }
    catch { "Could not fully remove $InstallDir (a chat may still be running the hook). Close Claude Code chats and delete it manually." }
}

$data = if ($env:LANTERN_HOME) { $env:LANTERN_HOME } else { Join-Path $claudeHome 'lantern' }
if (-not $KeepData -and (Test-Path $data)) { Remove-Item $data -Recurse -Force; "Removed $data" }
'Lantern uninstalled.'
