<#
    Builds the release installers into artifacts\:
      BugManager-<version>-x64.msi        the Windows Installer package
      BugManager-<version>-x64-setup.exe  a setup program around the same .msi

    Needs the .NET 10 SDK and WiX Toolset 3.11 (candle, light and heat; the script finds them
    through the WIX environment variable the WiX installer sets). The version comes from
    <Version> in BugManager.csproj.

    Run from anywhere:  powershell -ExecutionPolicy Bypass -File installer\build.ps1
#>
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$here = $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$publish = Join-Path $artifacts 'publish'
$obj = Join-Path $artifacts 'wixobj'

$version = ([xml](Get-Content (Join-Path $root 'BugManager.csproj'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw 'No <Version> in BugManager.csproj.' }

$wix = if ($env:WIX) { Join-Path $env:WIX 'bin' } else { 'C:\Program Files (x86)\WiX Toolset v3.11\bin' }
foreach ($tool in 'candle.exe', 'light.exe', 'heat.exe') {
    if (-not (Test-Path (Join-Path $wix $tool))) { throw "WiX Toolset 3.11 not found ($wix\$tool)." }
}

function Invoke-Tool([string] $exe, [string[]] $arguments) {
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($exe)) failed with exit code $LASTEXITCODE." }
}

Write-Host "BugManager $version"
Remove-Item -Recurse -Force $publish, $obj -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $obj | Out-Null

# Self-contained: .NET and the Windows App SDK travel with the app, so nothing else needs installing.
Invoke-Tool 'dotnet' @('publish', (Join-Path $root 'BugManager.csproj'), '-c', 'Release', '-r', 'win-x64',
    '--self-contained', '-p:Platform=x64', '-p:DebugType=none', '-o', $publish)

# ICE03: some Windows App SDK DLLs carry language tags MSI doesn't accept; harmless.
# ICE38/43/57: the all-users Start menu shortcut is flagged as per-user; it isn't, the package is per-machine.

# Every published file as a component; -ag gives each a GUID that stays the same for the same path.
Invoke-Tool (Join-Path $wix 'heat.exe') @('dir', $publish, '-nologo', '-ag', '-srd', '-sfrag', '-scom', '-sreg',
    '-cg', 'AppFiles', '-dr', 'INSTALLFOLDER', '-var', 'var.PublishDir', '-out', (Join-Path $obj 'AppFiles.wxs'))

$defines = @("-dVersion=$version", "-dPublishDir=$publish", "-dAssetsDir=$(Join-Path $root 'Assets')", "-dInstallerDir=$here")

$msi = Join-Path $artifacts "BugManager-$version-x64.msi"
Invoke-Tool (Join-Path $wix 'candle.exe') (@('-nologo', '-arch', 'x64', '-out', "$obj\") + $defines +
    @((Join-Path $here 'Product.wxs'), (Join-Path $obj 'AppFiles.wxs')))
Invoke-Tool (Join-Path $wix 'light.exe') @('-nologo', '-ext', 'WixUIExtension', '-sice:ICE03', '-sice:ICE38', '-sice:ICE43', '-sice:ICE57', '-sice:ICE61', '-out', $msi,
    (Join-Path $obj 'Product.wixobj'), (Join-Path $obj 'AppFiles.wixobj'))

$exe = Join-Path $artifacts "BugManager-$version-x64-setup.exe"
Invoke-Tool (Join-Path $wix 'candle.exe') (@('-nologo', '-ext', 'WixBalExtension', "-dMsiPath=$msi", '-out', "$obj\") + $defines +
    @((Join-Path $here 'Bundle.wxs')))
Invoke-Tool (Join-Path $wix 'light.exe') @('-nologo', '-ext', 'WixBalExtension', '-out', $exe, (Join-Path $obj 'Bundle.wixobj'))

Get-Item $msi, $exe | ForEach-Object { '{0}  {1:N1} MB' -f $_.Name, ($_.Length / 1MB) }
