<#
.SYNOPSIS
  One-time pairing of this PC with the Mac that WinBlip talks to.

.DESCRIPTION
  1. Creates a dedicated key for WinBlip (%USERPROFILE%\.ssh\blip_ed25519) if there is none.
  2. If that key already works, stops there.
  3. Otherwise copies Blip's Mac bridge tools to the Mac and logs in once to:
       - install them into ~/.blip/bin, unless a bridge is already there (use -UpgradeBridge to replace it);
       - add the key to ~/.ssh/authorized_keys, restricted to Blip's dispatcher, so it can run
         the Blip tools and nothing else. The file is backed up first (authorized_keys.before-winblip).
     This is the only part that needs your Mac password. ssh asks for it twice (copy, then install);
     the script never sees it.
  4. Checks the key, checks that the Mac lets ssh read Messages, and writes WinBlip's settings.

  Safe to run again. Needs the OpenSSH client that ships with Windows, and git unless -BlipSource is given.
  On the Mac: Remote Login must be on (System Settings > General > Sharing).

.EXAMPLE
  .\scripts\setup-mac.ps1 -MacHost my-mac -User me

.PARAMETER MacHost
  The Mac's host name or address as this PC reaches it (a Tailscale name works well).
.PARAMETER User
  Your account's short name on the Mac (run `whoami` in Terminal there).
.PARAMETER BlipSource
  A checkout of https://github.com/nixfred/blip. Cloned to a temp folder when omitted.
.PARAMETER UpgradeBridge
  Replace the bridge tools on the Mac even if some are already installed.
.PARAMETER Check
  Also run Blip's full permission check. Be at the Mac's screen: it can pop a
  "sshd-keygen-wrapper wants to control Messages" prompt that must be answered within two minutes.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$MacHost,
    [Parameter(Mandatory = $true)][string]$User,
    [int]$Port = 22,
    [string]$KeyPath = (Join-Path $env:USERPROFILE ".ssh\blip_ed25519"),
    [string]$BlipSource = "",
    [switch]$UpgradeBridge,
    [switch]$Check,
    [switch]$NoSettings
)
$ErrorActionPreference = "Stop"

foreach ($tool in "ssh", "scp", "ssh-keygen") {
    if (-not (Get-Command "$tool.exe" -ErrorAction SilentlyContinue)) {
        throw "$tool.exe not found. Install the OpenSSH Client: Settings > System > Optional features."
    }
}
$target = "$User@$MacHost"
$keyOpts = @("-i", $KeyPath, "-p", "$Port", "-o", "IdentitiesOnly=yes", "-o", "IdentityAgent=none",
             "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-o", "StrictHostKeyChecking=accept-new")

# Runs a Blip tool with the key. Returns the exit code; output lands in $script:out.
function Invoke-Blip([string]$command) {
    $old = $ErrorActionPreference; $ErrorActionPreference = "Continue"
    try { $script:out = ((& ssh.exe @keyOpts $target $command 2>&1 | ForEach-Object { "$_" }) -join "`n").Trim() }
    finally { $ErrorActionPreference = $old }
    return $LASTEXITCODE
}

# --- 1. the key -------------------------------------------------------------------------------
if (-not (Test-Path $KeyPath)) {
    $dir = Split-Path -Parent $KeyPath
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
    # No passphrase: the app connects unattended. The Mac confines this key to the Blip tools.
    & cmd.exe /c "ssh-keygen.exe -q -t ed25519 -N `"`" -C winblip@$env:COMPUTERNAME -f `"$KeyPath`""
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $KeyPath)) { throw "could not create $KeyPath" }
    Write-Host "Created $KeyPath"
}
if (-not (Test-Path "$KeyPath.pub")) { throw "$KeyPath.pub is missing; delete $KeyPath to start over, or restore its .pub" }

# --- 2. already paired? -----------------------------------------------------------------------
$paired = ((Invoke-Blip "ping") -eq 0) -and ($script:out -match "(?m)^pong$")
if ($paired -and -not $UpgradeBridge) {
    Write-Host "The key already works on $MacHost."
}
else {
    # --- 3. one password login -----------------------------------------------------------------
    if (-not $BlipSource) {
        if (-not (Get-Command git.exe -ErrorAction SilentlyContinue)) { throw "git not found; install it or pass -BlipSource <checkout of nixfred/blip>" }
        $BlipSource = Join-Path $env:TEMP "winblip-blip-src"
        if (-not (Test-Path (Join-Path $BlipSource "bridge\mac\install.sh"))) {
            & git.exe -c core.autocrlf=false clone --quiet --depth 1 https://github.com/nixfred/blip $BlipSource
            if ($LASTEXITCODE -ne 0) { throw "could not clone Blip" }
        }
    }
    $bridge = Join-Path $BlipSource "bridge\mac"
    if (-not (Test-Path (Join-Path $bridge "install.sh"))) { throw "no bridge tools in $bridge" }

    $stage = Join-Path $env:TEMP ("winblip-stage-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
    New-Item -ItemType Directory -Force (Join-Path $stage "bridge") | Out-Null
    try {
        Get-ChildItem $bridge -File |
            Where-Object { $_.Name -notlike "test_*" -and $_.Name -notlike "*_test.py" } |
            Copy-Item -Destination (Join-Path $stage "bridge")
        Copy-Item "$KeyPath.pub" (Join-Path $stage "winblip.pub")

        # What runs on the Mac. Kept in a file so nothing has to survive two layers of quoting.
        $remote = @'
#!/bin/bash
set -euo pipefail
stage="$(cd "$(dirname "$0")" && pwd)"
trap 'rm -rf "$stage"' EXIT
if [ ! -f "$HOME/.blip/bin/blip-dispatch" ] || [ "${1:-}" = "--upgrade" ]; then
  perl -pi -e 's/\r$//' "$stage"/bridge/*        # in case the checkout came from Windows
  bash "$stage/bridge/install.sh" --no-check
else
  echo "A Blip bridge is already installed in ~/.blip/bin; left as it is."
fi
mkdir -p "$HOME/.ssh" && chmod 700 "$HOME/.ssh"
keys="$HOME/.ssh/authorized_keys"
[ -f "$keys" ] || (umask 077 && : > "$keys")
pub="$(tr -d '\r\n' < "$stage/winblip.pub")"
body="$(printf '%s' "$pub" | awk '{print $2}')"
if [ -z "$body" ]; then echo "winblip.pub is not a public key" >&2; exit 1; fi
if grep -qF "$body" "$keys"; then
  echo "This PC's key is already in authorized_keys."
else
  [ -e "$keys.before-winblip" ] || cp -p "$keys" "$keys.before-winblip"
  [ ! -s "$keys" ] || [ -z "$(tail -c1 "$keys")" ] || printf '\n' >> "$keys"
  printf 'restrict,command="$HOME/.blip/bin/blip-dispatch" %s\n' "$pub" >> "$keys"
  echo "Added this PC's key to authorized_keys, restricted to the Blip tools."
fi
'@
        [IO.File]::WriteAllText((Join-Path $stage "enrol.sh"), ($remote -replace "`r", ""), (New-Object Text.UTF8Encoding $false))

        $remoteDir = "." + (Split-Path -Leaf $stage)      # a fresh name each run: scp would nest into a leftover
        $pwOpts = @("-o", "PubkeyAuthentication=no", "-o", "ConnectTimeout=10", "-o", "StrictHostKeyChecking=accept-new")
        Write-Host ""
        Write-Host "Logging in to $target with your Mac password (asked twice: once to copy, once to install)."
        & scp.exe -q -r -P $Port @pwOpts $stage "${target}:$remoteDir"
        if ($LASTEXITCODE -ne 0) { throw "could not copy to the Mac. Is Remote Login on, and are the name and password right?" }
        $arg = ""; if ($UpgradeBridge) { $arg = " --upgrade" }
        & ssh.exe -p $Port @pwOpts $target "bash $remoteDir/enrol.sh$arg"
        if ($LASTEXITCODE -ne 0) { throw "the install step on the Mac failed (see above)" }
    }
    finally { Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue }

    if ((Invoke-Blip "ping") -ne 0 -or $script:out -notmatch "(?m)^pong$") {
        throw "the key was enrolled but does not work yet: $script:out"
    }
}
Write-Host "Key login: OK (this key can run the Blip tools on the Mac and nothing else)."

# --- 4. can ssh read Messages? ------------------------------------------------------------------
if ((Invoke-Blip "imsg --json chats 1") -eq 0) {
    Write-Host "Messages database: readable."
}
else {
    Write-Warning "The Mac will not let ssh read Messages yet: $script:out"
    Write-Host @"

On the Mac: System Settings > Privacy & Security > Full Disk Access > '+'
  press Cmd+Shift+G, enter  /usr/libexec/sshd-keygen-wrapper  and switch it on.
Then run this script again.
"@
}
if ($Check) {
    Write-Host ""
    Write-Host "Running Blip's permission check. Watch the Mac's screen and click Allow if Messages asks."
    [void](Invoke-Blip "blip-check")
    Write-Host $script:out
}
else {
    Write-Host @"
Sending needs one more grant: the first send makes the Mac ask whether
'sshd-keygen-wrapper' may control Messages. Click Allow there (or run this script with -Check while at the Mac).
"@
}

# --- 5. WinBlip's settings ---------------------------------------------------------------------
if (-not $NoSettings) {
    $dir = Join-Path $env:APPDATA "WinBlip"
    $file = Join-Path $dir "settings.json"
    $settings = New-Object psobject
    if (Test-Path $file) { try { $settings = Get-Content $file -Raw | ConvertFrom-Json } catch { } }
    $before = "$($settings.Host)|$($settings.Port)|$($settings.User)"
    foreach ($pair in @(@("Host", $MacHost), @("Port", $Port), @("User", $User), @("KeyPath", $KeyPath))) {
        $settings | Add-Member -NotePropertyName $pair[0] -NotePropertyValue $pair[1] -Force
    }
    if ($before -ne "$MacHost|$Port|$User") {
        # A different Mac: forget the host key WinBlip pinned for the old one.
        $settings | Add-Member -NotePropertyName "HostKeyFingerprint" -NotePropertyValue "" -Force
    }
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
    [IO.File]::WriteAllText($file, ($settings | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))
    Write-Host "Settings written to $file. Start WinBlip (restart it if it is running)."
}
