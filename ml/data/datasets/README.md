# 星枢战术顾问公开脱敏训练数据集 (`ml/data/datasets/`)

本目录随仓库附带 **零 PII、开箱可用** 的脱敏训练数据，配合同仓库已预置的训练成品模型（[`../models/advisor_pointer_v2.onnx`](../models/advisor_pointer_v2.onnx) / `advisor_pointer_v2.npz` / `metrics_v2.json`），克隆仓库后**无需重新从头训练**即可直接启动本地推理侧车，也可直接在此基础上执行 AWR/BC 微调。

> **隐私与安全说明**：所有数据仅含纯整数 ID 与数值特征（角色 ID、地图 ID、回合、难度、血量、攻防、星币、筹码/卡牌 ID、合法动作与价值估计），**零 UID、零玩家昵称、零房间码、零个人隐私**。

---

## 数据集清单

| 文件 | 体积 | 规模 | 内容说明 | 直接用法 |
| :--- | :---: | :---: | :--- | :--- |
| `sim_82016_d3_2sup2dps_60eps.jsonl.gz` | ~1.00 MB | **60 局 / 14,352 步**（57/60 = 95.0% 疯狂通关，45 局 0 阵亡） | 82016（异变图书馆）疯狂难度（D3）2 辅 2 输出（48 局 6 套主力阵容 + 12 局随机 2辅2输出阵容）完整对局轨迹，覆盖全部 **9 类决策**（`ChipSelect` 1878 / `FightCard` 3263 / `FightChallenge` 1963 / `FightDefendDodge` 1616 / `FillingStation` 542 / `ForkRoute` 2121 / `MoveDice` 115 / `ShopBuy` 1880 / `TargetSelect` 974）并附专家 `bcTarget` 与每步 `snapshot` | `python -m advisor_ml.train_rl --ingame-episodes ml/data/datasets/sim_82016_d3_2sup2dps_60eps.jsonl.gz` |
| `anonymized_live_snapshots.jsonl.gz` | ~159 KB | **10,796 条**官服对局构筑快照 | 脱敏真实对局中的角色构筑快照（`heroId`, `arenaId`, `round`, `difficulty`, `hp`, `maxHp`, `atk`, `def`, `gold`, `chips[]`），用于筹码三选一反事实模仿学习与先验校准 | `python -m advisor_ml.train --live-snapshots ml/data/datasets/anonymized_live_snapshots.jsonl.gz` |
| `../catalog_priors.json` | ~94 KB | 47,977+ 场脱敏汇总先验 | 全服公开统计的 38 角色 × 90+ 筹码选取率 / 胜率 / 协同 Lift 先验表 | 由 `schema.py` 自动加载 |
| `../map82016_rules.json` | ~59 KB | 82016 全量静态规则表 | ZigZag SInt32 校验后的 42 地块、9 怪物、31 卡牌、60+5 筹码与 38 角色配置 | 由 `sim_82016.py` 自动加载 |

---

## 快速开箱运行（免训练直接使用已训练模型）

```powershell
$env:PYTHONPATH = "$PWD\ml"

# 直接加载仓库内置的 advisor_pointer_v2.onnx 启动本地推理侧车（无需自己训练！）
python -m advisor_ml.advisor_server --port 47820

# 仅复测已训练模型在 200 局未见疯狂 D3 种子上的胜率（约 15-30 秒）
python -m advisor_ml.train_rl --eval-only --arena-games 200 --random-stress-games 100
```
