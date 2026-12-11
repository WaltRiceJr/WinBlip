<#
.SYNOPSIS
  Runs the test suite against Blip's real Mac tools, under WSL, with an invented chat.db.

.DESCRIPTION
  The bridge tools are plain Python over sqlite, so everything except the parts that
  drive Messages.app runs fine on Linux. This builds the fixture database in WSL,
  points the tests at a Blip checkout, and runs them. Needs WSL with python3.

.PARAMETER BlipSource
  A checkout of https://github.com/nixfred/blip. Cloned to a temp folder when omitted.
#>
param([string]$BlipSource = "", [string]$Distro = "Ubuntu")
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

if (-not $BlipSource) {
    $BlipSource = Join-Path $env:TEMP "winblip-blip-src"
    if (-not (Test-Path (Join-Path $BlipSource "bridge\mac\imsg"))) {
        git clone --depth 1 https://github.com/nixfred/blip $BlipSource
        if ($LASTEXITCODE -ne 0) { throw "could not clone Blip" }
    }
}
$bridge = Join-Path (Resolve-Path $BlipSource) "bridge\mac"
if (-not (Test-Path (Join-Path $bridge "blip-dispatch"))) { throw "no bridge tools in $bridge" }

function ToWsl([string]$path) { (wsl.exe -d $Distro -e wslpath -a $path).Trim() }
$env:WINBLIP_WSL_DISTRO = $Distro
$env:WINBLIP_BRIDGE_WSL = ToWsl $bridge
$env:WINBLIP_FIXTURE_HOME = "/tmp/winblip-it"

wsl.exe -d $Distro -e python3 -I (ToWsl (Join-Path $here "fixtures\make_chatdb.py")) $env:WINBLIP_FIXTURE_HOME
if ($LASTEXITCODE -ne 0) { throw "could not build the fixture database" }

dotnet test (Join-Path $here "WinBlip.Core.Tests") @args
exit $LASTEXITCODE
