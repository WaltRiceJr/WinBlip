[CmdletBinding()]
param([ValidateSet("x64", "arm64")][string]$Architecture = "x64")

$ErrorActionPreference = "Stop"
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $version = ([xml](Get-Content src/WinBlip/WinBlip.csproj -Raw)).Project.PropertyGroup.Version
    $arch = $Architecture.ToLowerInvariant()
    $platform = if ($arch -eq "arm64") { "ARM64" } else { "x64" }
    $tools = "publish/wix-5.0.2"
    $wix = "$tools/wix.exe"
    if (-not (Test-Path $wix)) {
        dotnet tool install wix --version 5.0.2 --tool-path $tools
        if ($LASTEXITCODE) { throw "Could not install WiX." }
    }
    & $wix extension add WixToolset.UI.wixext/5.0.2
    if ($LASTEXITCODE) { throw "Could not install the WiX UI extension." }

    # Harvest only this publish, never files left from an older release.
    $work = Join-Path $PWD "publish/build-$arch-$([Guid]::NewGuid().ToString('N'))"
    $app = Join-Path $work "app"
    $output = Join-Path $PWD "publish/WinBlip-$version-$arch.msi"
    dotnet publish src/WinBlip -c Release -r "win-$arch" "-p:Platform=$platform" --self-contained -o $app
    if ($LASTEXITCODE) { throw "WinBlip publish failed." }
    & $wix build installer/WinBlip.wxs -arch $arch -ext WixToolset.UI.wixext/5.0.2 -d "Version=$version" -d "App=$app" -intermediateFolder "$work/obj" -o $output
    if ($LASTEXITCODE) { throw "MSI packaging failed." }
    Write-Host "Built $output"
    Get-FileHash -LiteralPath $output -Algorithm SHA256
}
finally { Pop-Location }
