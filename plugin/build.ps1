param(
    [string]$Configuration = "Release",
    [string]$XingShuDevRoot = "E:\工作流\星枢源码\XingShu-Dev",
    [switch]$DeployLocal,
    [string]$LocalPluginsDir = "E:\Steam\steamapps\common\Astral Party\8vJXn6CN\xingshu\plugins"
)

$ErrorActionPreference = "Stop"
$pluginRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$csproj = Join-Path $pluginRoot "XingShu.Advisor.csproj"

$msbuild = "D:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe"
$csc = "D:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe"
if (-not (Test-Path $msbuild)) { throw "MSBuild not found at $msbuild" }

Write-Host "[1/3] Compiling pure-C# unit test suite..."
$testOutDir = Join-Path $pluginRoot "bin\Tests"
New-Item -ItemType Directory -Force -Path $testOutDir | Out-Null
$testExe = Join-Path $testOutDir "AdvisorEngineTests.exe"
$pureSources = @(
    (Join-Path $pluginRoot "src\Protocol\DecisionFrame.cs"),
    (Join-Path $pluginRoot "src\Protocol\DecisionRecorder.cs"),
    (Join-Path $pluginRoot "src\Protocol\AdvisorTcpClient.cs"),
    (Join-Path $pluginRoot "src\Engine\ChipPriorCatalog.cs"),
    (Join-Path $pluginRoot "src\Engine\ChipPriorCatalog.Generated.cs"),
    (Join-Path $pluginRoot "src\Engine\ShopScorer.cs"),
    (Join-Path $pluginRoot "src\Engine\CombatAdvisorMath.cs"),
    (Join-Path $pluginRoot "src\Engine\MoveRouteScorer.cs"),
    (Join-Path $pluginRoot "src\Engine\BoardTurnAdvisor.cs"),
    (Join-Path $pluginRoot "src\Engine\TacticalEngine.cs"),
    (Join-Path $pluginRoot "tests\AdvisorEngineTests.cs")
)
& $csc /nologo /langversion:11.0 /target:exe /out:$testExe /r:System.dll /r:System.Core.dll @pureSources
if ($LASTEXITCODE -ne 0) { throw "Test compilation failed" }
& $testExe
if ($LASTEXITCODE -ne 0) { throw "Unit tests failed" }

Write-Host "[2/3] Building XingShu.Advisor.dll ($Configuration)..."
& $msbuild $csproj /nologo /t:Build /p:Configuration=$Configuration /p:XingShuDevRoot=$XingShuDevRoot /v:minimal
if ($LASTEXITCODE -ne 0) { throw "MSBuild failed" }

$dllPath = Join-Path $pluginRoot "bin\$Configuration\XingShu.Advisor.dll"
if (-not (Test-Path $dllPath)) { throw "Built DLL missing: $dllPath" }
$sha = (Get-FileHash $dllPath -Algorithm SHA256).Hash.ToLowerInvariant()
$size = (Get-Item $dllPath).Length
Write-Host "[OK] Built $dllPath ($size bytes, sha256=$sha)"

$compatScript = Join-Path (Split-Path -Parent $XingShuDevRoot) "tools\check_runtime_compatibility.ps1"
$gameDll = Join-Path $XingShuDevRoot "references\updated_20261019_verified\AstralParty.Runtime.dll"
if ((Test-Path $compatScript) -and (Test-Path $gameDll)) {
    Write-Host "[3/3] Running AstralParty.Runtime compatibility check..."
    & powershell -NoProfile -ExecutionPolicy Bypass -File $compatScript -RuntimeDll $gameDll -HooksDll $dllPath
    if ($LASTEXITCODE -ne 0) { throw "Compatibility check failed!" }
}

if ($DeployLocal) {
    if (-not (Test-Path $LocalPluginsDir)) {
        New-Item -ItemType Directory -Force -Path $LocalPluginsDir | Out-Null
    }
    $dst = Join-Path $LocalPluginsDir "XingShu.Advisor.dll"
    Copy-Item -Force $dllPath $dst
    Write-Host "[DEPLOY] Copied XingShu.Advisor.dll -> $dst"
}
