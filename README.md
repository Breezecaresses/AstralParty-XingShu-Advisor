# 星枢战术顾问 & 离线单机强化学习套件 (AstralParty-XingShu-Advisor)

面向《吉星派对》(Astral Party) 与 **XingShu Core Engine v2** 的开源 AI 战术顾问、**零联网本地离线 82016 (异变图书馆) PVE 外部插件** 与 **本地离线 2 辅 2 输出（1–2 位辅助 / 3–4 位输出）稳健版 Actor-Critic 强化学习训练框架**。  
架构灵感源自 `YuuLuo/spire-advisor` 的「Entity Transformer + Pointer Attention + 确定性 UXGuard + 本地推理侧车」，针对《吉星派对》的服务端权威特性、多人协作公平性与本地 82016 疯狂难度（D3）稳定通关闭环深度重构。

> **公平性红线声明**：
> - `XingShu.Advisor`（战术顾问）默认仅提供**只读推荐、概率计算与手动点选预选**，绝无联机后台自动挂机或发包篡改。
> - `XingShu.OfflinePve`（离线单机 PVE）的「AI 自博弈托管与轨迹录制」**硬门禁锁定于本地零联网离线房**（`PveCoop.Active && MapId == 82016 && RoomId ∈ {82016001, 82016002}`），退出离线房即刻还原所有 RPC 委托与 `Time.timeScale = 1.0`，对任何在线联机房间零影响。

---

## 仓库架构

```text
AstralParty-XingShu-Advisor/
├── plugin/                         # XingShu.Advisor.dll：局内 AI 战术副驾驶 (PC + Android HybridCLR)
│   ├── XingShu.Advisor.csproj      # 无 P/Invoke、零外部 JSON 依赖、仅引用公开 Engine SDK
│   ├── build.ps1                   # 编译、26 项纯 C# 单测、Mono.Cecil 兼容性校验、可选 -DeployLocal
│   └── src/                        # Phase 1 规则引擎 + 副驾驶 UI + Phase 2 TCP 侧车桥接 (含 seatIndex/teamRole 与 v2 winProb)
├── offline_pve/                    # XingShu.OfflinePve.dll：零联网 82016 单机 PVE + 离线 AI 自博弈插件 (PC r232)
│   ├── XingShu.OfflinePve.csproj   # 外部独立插件，免改游戏 __data / 免改 APK / 免改原版 IL
│   ├── build.ps1                   # 针对 Steam CN r232 编译、934 项成员兼容性校验、可选 -DeployLocal
│   └── src/
│       ├── Core/                   # 20 份 82016 四席单机核心（已修 S2C 递归防爆栈/筹码窗竞态/权重/疾行再动/公平1d6骰/退出清理）
│       └── Plugin/
│           ├── OfflinePvePlugin.cs         # [XingShuPlugin] 注册 F1 设置页与悬浮球「离线82016」快捷入口
│           ├── OfflinePveConfig.cs         # 难度(D0~D3)、4 套实测 97%~100% 疯狂 2辅2输出预设阵容与持久化配置
│           ├── OfflinePveSettingsBuilder.cs# 星枢双皮肤 F1 控制面板（一键快速开局 / 手动4席 / 离线自博弈训练器）
│           ├── OfflineAiDriver.cs          # 严格限定本地82016离线房的全10窗口 AI 托管（直连本地 ONNX v2 侧车）
│           └── OfflineEpisodeRecorder.cs   # 零 PII 规范 offline_episodes.jsonl 轨迹录制器（直通 train_rl.py）
├── ml/                             # Phase 2 & 离线 RL：已内置预训练 ONNX v2 模型 + 脱敏训练数据集 + 82016 训练框架
│   ├── requirements.txt            # numpy / scipy / onnxruntime / protobuf（纯 CPU 训练，无需 PyTorch）
│   ├── data/
│   │   ├── catalog_priors.json     # 脱敏全服公开统计先验与词表（无 PII）
│   │   ├── map82016_rules.json     # ZigZag SInt32 精确解码后的 82016 权威规则表（42地块/9怪/31牌/65筹码/38角色）
│   │   ├── models/                 # 开箱即用预训练权重（无需自己重练！）
│   │   │   ├── advisor_pointer_v2.onnx # 已训练完成的 40,033 参数 ONNX v2 模型（159 KB，96.5% D3 疯狂胜率）
│   │   │   ├── advisor_pointer_v2.npz  # 对应 NumPy 训练检查点（支持直接 --eval-only 或二次微调）
│   │   │   └── metrics_v2.json         # 完整 200 局固定 + 100 局随机未见种子评测报告
│   │   └── datasets/               # 公开零 PII 压缩训练数据集（可直接用于 BC / AWR 微调）
│   │       ├── sim_82016_d3_2sup2dps_60eps.jsonl.gz # 60 局 / 14,352 步疯狂 D3 2辅2输出全 9 类决策轨迹 (~1.0 MB)
│   │       ├── anonymized_live_snapshots.jsonl.gz   # 10,796 条官服脱敏筹码构筑快照 (~159 KB)
│   │       └── README.md                            # 数据字段规范与微调命令说明
│   ├── advisor_ml/
│   │   ├── schema.py               # v1 (32/28/12) + v2 角色分工全 9 类决策编码器 (80/58/16，1-2辅/3-4攻分工+突击门+反击风险)
│   │   ├── model.py                # EntityPointerActorCriticV2（40,033 参数，策略指针 + 胜率价值双头，纯 Python ONNX Opset 17）
│   │   ├── sim_82016.py            # 高还原无头 82016 四席协作 PVE 模拟器（零怪物削弱、实装突击门/多牌防御/真实60筹码/ATM转账/角色被动）
│   │   ├── episodes.py             # 零 PII offline_episodes.jsonl 读写、稳健 0 阵亡奖励塑形 + GAE + 类别均衡采样
│   │   ├── train_rl.py             # 三阶段离线 RL 训练器（Stage 0 稳健教师BC → Stage 1 精英回放自博弈PPO → Stage 2 实机AWR微调）
│   │   ├── ux_guard.py             # 稳健优先确定性护栏 v3（精确防御/闪避卷积、摩西叠攻保护、0反击突击门、DEF感知防送进度、终局让升星）
│   │   ├── infer_onnx.py           # 自动识别 v1/v2 ONNX，单帧 ~0.13ms CPU 推理，支持文件更新热重载
│   │   └── advisor_server.py       # 127.0.0.1:47820 本地 TCP 推理侧车（返回 ranked / probs / winProb，支持 reload 指令）
│   └── tests/test_ml_pipeline.py   # 10 项自动化测试（含梯度有限差分、动态 K ONNX 一致性、2辅2输出角色与稳健护栏验证）
└── tools/
    ├── extract_82016_rules.py      # 权威 82016 静态表提取与 SInt32 ZigZag 解码校验脚本
    ├── sync_priors_from_api.py     # 拉取星枢公开脱敏对局统计并刷新 C# / JSON 先验表
    └── verify_e2e_bridge.ps1       # 跨语言联调：C# AdvisorTcpClient <-> Python ONNX v2 侧车端到端验证
```

---

## 本地离线 RL 稳健版实测基准（200 局固定 + 100 局随机未见种子 · Map 82016）

分工体系：**1–2 号位辅助（零死亡保排 / 坦度回血经济筹码 / 商店 ATM 给输出转账冲星 / 标记易伤） + 3–4 号位输出（速冲 3★ / 任务线索推进 / 突击门与路线直击 Boss 倾泻全额攻击牌）**。  
模拟器严格遵循官服 `AstralParty.Runtime.dll` 82016 疯狂难度（D3）真实数值与机制（进度上限 17、Boss 现身 `+256 HP`、阵亡 `+1` 进度惩罚、零怪物削弱；`RandomLegal` 随机合法策略在疯狂难度下恒为 **`0.0%`**）。

模型规格：`EntityPointerActorCriticV2`（`d_model=64, v_hid=48`，**40,033 参数**，导出 `advisor_pointer_v2.onnx` 仅 **159 KB**，CPU 单帧推理 **0.134 ms**，Value Head 数值一致性误差 **`6.0e-08`**）。

### 1. 总体基准对比（完全未见种子）

| 评测套件 | 策略 | 胜率 | 0 阵亡通关率 | 平均轮数 | 平均输出星级 | 平均死亡 | 胜率预测 Brier |
| :--- | :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| **D0 普通（60 局）** | `RandomLegal` | 20.0% | 6.7% | 15.0 | 2.58 | 3.37 | 0.2500 |
| **D0 普通（60 局）** | `RL_ONNX_v2_Raw` | **100.0%** | 96.7% | 10.7 | 2.86 | 0.03 | **0.0000** |
| **D0 普通（60 局）** | **`RL_ONNX_v2 + UXGuard`** | **100.0%** | 95.0% | 10.6 | 2.85 | 0.05 | **0.0000** |
| **D3 疯狂 · 6 套 2辅2输出（200 局）** | `RandomLegal` | 0.0% | 0.0% | 11.4 | 1.53 | 6.15 | 0.2500 |
| **D3 疯狂 · 6 套 2辅2输出（200 局）** | `Phase1RoleHeuristic` | 94.0% | 72.5% | 13.0 | 2.92 | 0.33 | 0.2500 |
| **D3 疯狂 · 6 套 2辅2输出（200 局）** | `RL_ONNX_v2_Raw`（纯神经） | **95.0%** | 73.0% | 13.4 | 2.92 | 0.31 | 0.0572 |
| **D3 疯狂 · 6 套 2辅2输出（200 局）** | **`RL_ONNX_v2 + UXGuard`** | **96.5% (193/200)** | **75.5%** | **13.4** | **2.93** | **0.28** | **0.0435** |
| **D3 疯狂 · 随机 2辅2输出（100 局）** | `RandomLegal` | 0.0% | 0.0% | 11.4 | 1.56 | 6.37 | 0.2500 |
| **D3 疯狂 · 随机 2辅2输出（100 局）** | **`RL_ONNX_v2 + UXGuard`** | **85.0%** | 63.0% | 14.3 | 2.90 | **0.36** | **0.1245** |

### 2. D3 疯狂 6 套 2 辅 2 输出分阵容胜率（200 局未见种子）

| 1–2 位辅助 / 3–4 位输出阵容 | `RandomLegal` | `Phase1RoleHeuristic` | `RL_ONNX_v2_Raw` | **`RL_ONNX_v2 + UXGuard`** |
| :--- | :---: | :---: | :---: | :---: |
| `[114, 107, 125, 120]` 蓝海晴 / 恋 · 摩西 / 南希露 | 0.0% | 91.2% | **100.0%** | **100.0% (34/34)** |
| `[127, 108, 120, 122]` 邦妮 / 米米 · 南希露 / 梅加斯 | 0.0% | 100.0% | **100.0%** | **100.0% (33/33)** |
| `[101, 112, 125, 122]` 帕露南 / 璐璐 · 摩西 / 梅加斯 | 0.0% | 91.2% | 94.1% | **97.1% (33/34)** |
| `[114, 101, 122, 307]` 蓝海晴 / 帕露南 · 梅加斯 / 希罗 | 0.0% | 100.0% | **100.0%** | **97.0% (32/33)** |
| `[102, 103, 125, 307]` 芬妮 / 阿兰娜 · 摩西 / 希罗 | 0.0% | 93.9% | 93.9% | **93.9% (31/33)** |
| `[126, 308, 115, 120]` 真梦梓 / 艾玛 · 美咲 / 南希露 | 0.0% | 87.9% | 81.8% | **90.9% (30/33)** |

---

## 快速开始

### 1. 编译并安装双插件到本机 Steam 国服

```powershell
# 编译并部署战术顾问插件 (XingShu.Advisor.dll)
powershell -ExecutionPolicy Bypass -File .\plugin\build.ps1 -DeployLocal

# 编译并部署本地离线单机 PVE 插件 (XingShu.OfflinePve.dll)
powershell -ExecutionPolicy Bypass -File .\offline_pve\build.ps1 -DeployLocal
```

重启游戏后按 `F1` 打开星枢功能中心：
- **扩展插件 → 离线单机PVE**：在大厅点击「快速开局 (4预设角色)」即可秒进本地零联网 82016；默认预置 4 套实测 97%–100% 疯狂通关的 2 辅 2 输出阵容，支持 4 档难度、全手动 / AI 代打 P2-P4 / 4席 AI 自博弈挂机采集 `ml/data/offline_episodes.jsonl`。
- **扩展插件 → 战术顾问**：开启「连接本地 Phase 2 ONNX 推理侧车」即可切换至 `advisor_pointer_v2.onnx + UXGuard`。

### 2. 开箱即用（免训练直接推理）或基于内置数据集微调

> **开箱即用**：仓库已自带训练完成的 [`ml/data/models/advisor_pointer_v2.onnx`](ml/data/models/advisor_pointer_v2.onnx)（159 KB）、检查点 `advisor_pointer_v2.npz` 以及两份公开零 PII 压缩训练数据集（[`ml/data/datasets/`](ml/data/datasets/README.md)：14,352 步疯狂 D3 全 9 类轨迹 + 10,796 条脱敏官服快照），**clone 下来可直接启动侧车，不需要从零自己练**。

```powershell
$env:PYTHONPATH = "$PWD\ml"

# 1) 【开箱即用】直接加载仓库内置的 advisor_pointer_v2.onnx 启动本地推理侧车
python -m advisor_ml.advisor_server --port 47820

# 2) 【免重练复现】直接用内置检查点复测未见疯狂 D3 种子
python -m advisor_ml.train_rl --eval-only --arena-games 200 --random-stress-games 100

# 3) （可选）基于仓库内置脱敏轨迹/快照或你自己的实机录制数据继续训练/微调
python -m advisor_ml.train_rl --ingame-episodes .\ml\data\datasets\sim_82016_d3_2sup2dps_60eps.jsonl.gz
python -m advisor_ml.train --live-snapshots .\ml\data\datasets\anonymized_live_snapshots.jsonl.gz

# 4) 运行全部 10 项 Python 单测与 C# <-> Python 跨语言 E2E 联调
python -m unittest discover -s .\ml\tests -v
powershell -ExecutionPolicy Bypass -File .\tools\verify_e2e_bridge.ps1
```

---

## 许可证

本项目采用 [MIT License](LICENSE) 开源。
