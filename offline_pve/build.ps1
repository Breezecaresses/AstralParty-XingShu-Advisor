param(
    [string]$Configuration = "Release",
    [string]$XingShuDevRoot = "E:\工作流\星枢源码\XingShu-Dev",
    [switch]$DeployLocal,
    [string]$LocalPluginsDir = "E:\Steam\steamapps\common\Astral Party\8vJXn6CN\xingshu\plugins"
)

$ErrorActionPreference = "Stop"
$pluginRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$csproj = Join-Path $pluginRoot "XingShu.OfflinePve.csproj"

$msbuild = "D:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"
if (-not (Test-Path $msbuild)) { throw "MSBuild not found at $msbuild" }

$gameDll = Join-Path $XingShuDevRoot "build\pc-audit-232\official\STEAM_CN\AstralParty.Runtime.dll"
if (-not (Test-Path $gameDll)) { throw "Steam CN r232 AstralParty.Runtime.dll not found at $gameDll" }

Write-Host "[1/2] Building XingShu.OfflinePve.dll ($Configuration) against live Steam CN r232..."
& $msbuild $csproj /nologo /t:Build /p:Configuration=$Configuration /p:XingShuDevRoot=$XingShuDevRoot /p:AstralPartyRuntimePath=$gameDll /v:minimal
if ($LASTEXITCODE -ne 0) { throw "MSBuild failed" }

$dllPath = Join-Path $pluginRoot "bin\$Configuration\XingShu.OfflinePve.dll"
if (-not (Test-Path $dllPath)) { throw "Built DLL missing: $dllPath" }
$sha = (Get-FileHash $dllPath -Algorithm SHA256).Hash.ToLowerInvariant()
$size = (Get-Item $dllPath).Length
Write-Host "[OK] Built $dllPath ($size bytes, sha256=$sha)"

$compatScript = Join-Path (Split-Path -Parent $XingShuDevRoot) "tools\check_runtime_compatibility.ps1"
if (Test-Path $compatScript) {
    Write-Host "[2/2] Running AstralParty.Runtime r232 compatibility check..."
    & powershell -NoProfile -ExecutionPolicy Bypass -File $compatScript -RuntimeDll $gameDll -HooksDll $dllPath
    if ($LASTEXITCODE -ne 0) { throw "Compatibility check failed!" }
}

if ($DeployLocal) {
    $pluginFolder = Join-Path $LocalPluginsDir "XingShu.OfflinePve"
    New-Item -ItemType Directory -Force -Path $pluginFolder | Out-Null

    $dst = Join-Path $pluginFolder "XingShu.OfflinePve.dll"
    Copy-Item -Force $dllPath $dst

    $pluginName = -join ([char[]]@(0x661F, 0x67A2, 0x79BB, 0x7EBF, 0x5355, 0x673A, 0x50, 0x56, 0x45))
    $manifest = [ordered]@{
        id = "xingshu.offline_pve"
        name = $pluginName
        version = "0.1.0"
        file = "XingShu.OfflinePve.dll"
        assembly = "XingShu.OfflinePve"
        sha256 = $sha
        installedFiles = @("XingShu.OfflinePve.dll", "plugin.json")
    } | ConvertTo-Json -Depth 4
    $manifestPath = Join-Path $pluginFolder "plugin.json"
    [System.IO.File]::WriteAllText($manifestPath, $manifest, [System.Text.UTF8Encoding]::new($false))
    Write-Host "[DEPLOY] Installed XingShu.OfflinePve v0.1.0 -> $pluginFolder"
}
