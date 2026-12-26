param(
    [int]$Port = 47829,
    [string]$ModelPath = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$csc = "D:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe"

if ([string]::IsNullOrWhiteSpace($ModelPath)) {
    $v2 = Join-Path $repoRoot "ml\data\models\advisor_pointer_v2.onnx"
    $v1 = Join-Path $repoRoot "ml\data\models\advisor_pointer_v1.onnx"
    $ModelPath = if (Test-Path $v2) { $v2 } else { $v1 }
}

if (-not (Test-Path $ModelPath)) {
    throw "Trained ONNX model not found at $ModelPath. Run python -m advisor_ml.train_rl or advisor_ml.train first."
}

$tmpDir = Join-Path $repoRoot "plugin\bin\E2E"
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
$probeCs = Join-Path $tmpDir "TcpBridgeProbe.cs"
$probeExe = Join-Path $tmpDir "TcpBridgeProbe.exe"

@"
using System;
using System.Collections.Generic;
using XingShu.Advisor.Engine;
using XingShu.Advisor.Protocol;

internal static class TcpBridgeProbe
{
    public static int Main(string[] args)
    {
        int port = int.Parse(args[0]);

        // 1) ChipSelect: Megath choosing between 50004 (Blue Move), 50066 (Gold Core Satellite), 50018 (Blue Armor)
        var chipFrame = new DecisionFrame
        {
            Kind = DecisionKind.ChipSelect,
            Round = 3,
            Difficulty = 3,
            ArenaId = 82016,
            Signature = "E2E_CHIP",
            Self = new HeroSnapshot { HeroId = 122, Hp = 10, MaxHp = 10, Atk = 2, Def = 2, Gold = 14, OwnedChipIds = new[] { 50028 } },
            Actions = new List<LegalAction>
            {
                new LegalAction { Index = 0, ActionType = "chip", ItemId = 50004, Label = "速度轮滑-初级", Quality = 1, Enabled = true },
                new LegalAction { Index = 1, ActionType = "chip", ItemId = 50066, Label = "探天卫星", Quality = 3, Enabled = true },
                new LegalAction { Index = 2, ActionType = "chip", ItemId = 50018, Label = "摩托头盔-一般", Quality = 1, Enabled = true },
            },
        };
        if (!AdvisorTcpClient.TryRequestSync("127.0.0.1", port, chipFrame, 3000, out var chipRes, out var err1))
        {
            Console.Error.WriteLine("[FAIL] ChipSelect TCP request failed: " + err1);
            return 2;
        }
        var fusedChip = TacticalEngine.Evaluate(chipFrame, chipRes);
        Console.WriteLine($"[E2E-CHIP] engine={fusedChip.EngineSource} latency={fusedChip.LatencyMs:0.2}ms winProb={chipRes.WinProbability:0.000} top1={fusedChip.Top1.Label}({fusedChip.Top1.ItemId}) prob={fusedChip.Top1.Probability:0.000}");
        if (fusedChip.Top1.ItemId != 50066)
        {
            Console.Error.WriteLine("[FAIL] Expected 50066 Top1 from ONNX sidecar!");
            return 3;
        }

        // 2) FightDefendDodge: Defend is 100% lethal, Dodge succeeds 66.7% -> UXGuard MUST choose Dodge
        var fightFrame = new DecisionFrame
        {
            Kind = DecisionKind.FightDefendDodge,
            Round = 5,
            Signature = "E2E_FIGHT",
            Self = new HeroSnapshot { HeroId = 122, Hp = 3, MaxHp = 10 },
            Fight = new FightSnapshot
            {
                IsPlayerAttacker = false,
                DodgeAvailable = true,
                OpponentAtkMin = 15,
                OpponentAtkMax = 15,
                RevealedAttackerDie = 2,
                SelfDefMin = 0,
                SelfDefMax = 0,
            },
            Actions = new List<LegalAction>
            {
                new LegalAction { Index = 0, ActionType = "defend", Label = "防御", Enabled = true },
                new LegalAction { Index = 1, ActionType = "dodge", Label = "闪避", Enabled = true },
            },
        };
        if (!AdvisorTcpClient.TryRequestSync("127.0.0.1", port, fightFrame, 3000, out var fightRes, out var err2))
        {
            Console.Error.WriteLine("[FAIL] FightDefendDodge TCP request failed: " + err2);
            return 4;
        }
        var fusedFight = TacticalEngine.Evaluate(fightFrame, fightRes);
        Console.WriteLine($"[E2E-FIGHT] engine={fusedFight.EngineSource} latency={fusedFight.LatencyMs:0.2}ms top1={fusedFight.Top1.ActionType} guard={fusedFight.Top1.GuardLocked}");
        if (fusedFight.Top1.ActionType != "dodge" || !fusedFight.Top1.GuardLocked)
        {
            Console.Error.WriteLine("[FAIL] Expected UXGuard-locked dodge!");
            return 5;
        }

        Console.WriteLine("[E2E-PASS] C# AdvisorTcpClient <-> Python ONNX Sidecar roundtrip verified!");
        return 0;
    }
}
"@ | Set-Content -Encoding UTF8 $probeCs

$pureSources = @(
    (Join-Path $repoRoot "plugin\src\Protocol\DecisionFrame.cs"),
    (Join-Path $repoRoot "plugin\src\Protocol\AdvisorTcpClient.cs"),
    (Join-Path $repoRoot "plugin\src\Engine\HeroTacticalCatalog.cs"),
    (Join-Path $repoRoot "plugin\src\Engine\ChipPriorCatalog.cs"),
    (Join-Path $repoRoot "plugin\src\Engine\ChipPriorCatalog.Generated.cs"),
    (Join-Path $repoRoot "plugin\src\Engine\ShopScorer.cs"),
    (Join-Path $repoRoot "plugin\src\Engine\CombatAdvisorMath.cs"),
    (Join-Path $repoRoot "plugin\src\Engine\MoveRouteScorer.cs"),
    (Join-Path $repoRoot "plugin\src\Engine\TargetSelectScorer.cs"),
    (Join-Path $repoRoot "plugin\src\Engine\MatchWinRateEstimator.cs"),
    (Join-Path $repoRoot "plugin\src\Engine\BoardTurnAdvisor.cs"),
    (Join-Path $repoRoot "plugin\src\Engine\TacticalEngine.cs"),
    $probeCs
)
& $csc /nologo /langversion:11.0 /target:exe /out:$probeExe /r:System.dll /r:System.Core.dll @pureSources
if ($LASTEXITCODE -ne 0) { throw "Failed to compile TcpBridgeProbe.exe" }

$env:PYTHONPATH = Join-Path $repoRoot "ml"
$srvProc = Start-Process -FilePath "python" -ArgumentList @("-m", "advisor_ml.advisor_server", "--host", "127.0.0.1", "--port", "$Port", "--model", $ModelPath) -PassThru -WindowStyle Hidden
try {
    Start-Sleep -Milliseconds 1200
    & $probeExe "$Port"
    if ($LASTEXITCODE -ne 0) { throw "E2E bridge probe failed with code $LASTEXITCODE" }
} finally {
    if ($srvProc -and -not $srvProc.HasExited) {
        Stop-Process -Id $srvProc.Id -Force -ErrorAction SilentlyContinue
    }
}
