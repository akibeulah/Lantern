<#
.SYNOPSIS
    Compiles Lantern.exe with the C# compiler that ships with the .NET Framework (no SDK needed).
.PARAMETER OutDir
    Folder for Lantern.exe. Defaults to .\bin.
#>
param([string]$OutDir = (Join-Path $PSScriptRoot 'bin'))

$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc (.NET Framework 4.x is required)" }

New-Item -ItemType Directory -Force $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path
$out = Join-Path $OutDir 'Lantern.exe'
$new = Join-Path $OutDir 'Lantern.new.exe'

& $csc /nologo /target:winexe /optimize+ /warnaserror+ /out:$new `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll `
    (Join-Path $PSScriptRoot 'src\Lantern.cs')
if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }

# Claude Code hooks run Lantern.exe constantly, so the file is usually in use.
# A running exe can be renamed but not overwritten: move the old one aside, then swap.
Get-ChildItem $OutDir -Filter 'Lantern.old*.exe' | ForEach-Object { try { Remove-Item $_.FullName -Force } catch { } }
if (Test-Path $out) { Rename-Item $out ('Lantern.old{0}.exe' -f [DateTime]::Now.Ticks) }
Rename-Item $new 'Lantern.exe'
"Built $out"
