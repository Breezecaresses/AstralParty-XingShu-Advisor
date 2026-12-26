# 星枢战术顾问 & 离线单机强化学习套件 (AstralParty-XingShu-Advisor)

面向《吉星派对》(Astral Party) 与 **XingShu Core Engine v2** 的开源 AI 战术顾问、**零联网本地离线 82016 (异变图书馆) PVE 外部插件** 与 **本地离线多决策 Actor-Critic 强化学习训练框架**。  
架构灵感源自 `YuuLuo/spire-advisor` 的「Entity Transformer + Pointer Attention + 确定性 UXGuard + 本地推理侧车」，针对《吉星派对》的服务端权威特性、多人协作公平性与本地 82016 单机训练闭环重新设计。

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
│   └── src/                        # Phase 1 规则引擎 + 副驾驶 UI + Phase 2 TCP 侧车桥接 (含 v2 winProb)
├── offline_pve/                    # XingShu.OfflinePve.dll：零联网 82016 单机 PVE + 离线 AI 自博弈插件 (PC r232)
│   ├── XingShu.OfflinePve.csproj   # 外部独立插件，免改游戏 __data / 免改 APK / 免改原版 IL
│   ├── build.ps1                   # 针对 Steam CN r232 编译、932 项成员兼容性校验、可选 -DeployLocal
│   └── src/
│       ├── Core/                   # 19 份 82016 四席单机核心（已修筹码三选一权重/疾行再动/公平1d6骰/退出全量RPC还原）
│       └── Plugin/
│           ├── OfflinePvePlugin.cs         # [XingShuPlugin] 注册 F1 设置页与悬浮球「离线82016」快捷入口
│           ├── OfflinePveConfig.cs         # 难度(D0~D3)、4预设阵容、AI托管模式、倍速与采集路径持久化
│           ├── OfflinePveSettingsBuilder.cs# 星枢双皮肤 F1 控制面板（一键快速开局 / 手动4席 / 离线自博弈训练器）
│           ├── OfflineAiDriver.cs          # 严格限定本地82016离线房的全10窗口 AI 托管（支持本地 ONNX v2 侧车）
│           └── OfflineEpisodeRecorder.cs   # 零 PII 规范 offline_episodes.jsonl 轨迹录制器（直通 train_rl.py）
├── ml/                             # Phase 2 & 离线 RL：82016 无头模拟器 + Actor-Critic PPO/AWR + ONNX v2 侧车
│   ├── requirements.txt            # numpy / scipy / onnxruntime / protobuf（纯 CPU 训练，无需 PyTorch）
│   ├── data/
│   │   ├── catalog_priors.json     # 脱敏全服公开统计先验与词表（无 PII）
│   │   └── map82016_rules.json     # ZigZag SInt32 精确解码后的 82016 权威规则表（42地块/9怪/31牌/65筹码/38角色）
│   ├── advisor_ml/
│   │   ├── schema.py               # v1 (32/28/12) + v2 统一全 9 类决策编码器 (72/52/16，16 种动作精确区分)
│   │   ├── model.py                # EntityPointerActorCriticV2（23,201 参数，策略指针 + 胜率价值双头，纯 Python ONNX Opset 17）
│   │   ├── sim_82016.py            # 高速无头 82016 四席协作 PVE 模拟器（4波固定刷怪/4任务/5线索/Boss现身/摩西0骰/60筹码）
│   │   ├── episodes.py             # 零 PII offline_episodes.jsonl 读写、上限封顶里程碑塑形 + GAE + 类别均衡采样
│   │   ├── train_rl.py             # 三阶段离线 RL 训练器（Stage 0 全9类BC预热 → Stage 1 自博弈PPO → Stage 2 实机AWR微调）
│   │   ├── ux_guard.py             # 确定性算术护栏 v2（平移不变标度、摩西破绽0骰、防闪生存优先、保障点升星锁、跳过已标记）
│   │   ├── infer_onnx.py           # 自动识别 v1/v2 ONNX，单帧 <0.15ms CPU 推理，支持文件更新热重载
│   │   └── advisor_server.py       # 127.0.0.1:47820 本地 TCP 推理侧车（返回 ranked / probs / winProb，支持 reload 指令）
│   └── tests/test_ml_pipeline.py   # 9 项自动化测试（含三模式有限差分梯度校验、动态 K ONNX 一致性与无头模拟器回环）
└── tools/
    ├── extract_82016_rules.py      # 权威 82016 静态表提取与 SInt32 ZigZag 解码校验脚本
    ├── sync_priors_from_api.py     # 拉取星枢公开脱敏对局统计并刷新 C# / JSON 先验表
    └── verify_e2e_bridge.ps1       # 跨语言联调：C# AdvisorTcpClient <-> Python ONNX v2 侧车端到端验证
```

---

## 本地离线 RL 实测基准（60 局固定未见种子 · Map 82016）

模型规格：`EntityPointerActorCriticV2`（**23,201 参数**，导出 `advisor_pointer_v2.onnx` 仅 **95.6 KB**，CPU 单帧推理 **0.072 ms**，Value Head 数值一致性误差 **`7.00e-08`**）。

| 策略 | D0 普通胜率 | D0 平均轮数 | D0 死亡 | D3 疯狂胜率 | D3 平均轮数 | D3 死亡 | D3 胜率预测 Brier |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| `RandomLegal`（随机合法策略） | 10.0% | 16.6 | 2.13 | 0.0% | 13.1 | 4.47 | 0.2500 |
| `Phase1Heuristic`（Phase 1 专家规则） | 100.0% | 13.4 | 0.00 | 61.7% | 15.8 | 0.20 | 0.2500 |
| `RL_ONNX_v2`（纯神经 PPO 策略） | 98.3% | 13.2 | 0.00 | **63.3%** | **15.7** | 0.22 | 0.2106 |
| **`RL_ONNX_v2 + UXGuard`** | **100.0%** | **12.9** | **0.00** | **73.3% (+11.6%)** | **15.7** | 0.22 | **0.1647** |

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
- **扩展插件 → 离线单机PVE**：在大厅点击「快速开局 (4预设角色)」即可秒进本地零联网 82016；支持 4 档难度、全手动 / AI 代打 P2-P4 / 4席 AI 自博弈挂机采集 `ml/data/offline_episodes.jsonl`。
- **扩展插件 → 战术顾问**：开启「连接本地 Phase 2 ONNX 推理侧车」即可切换至 `advisor_pointer_v2.onnx + UXGuard`。

### 2. 运行离线 RL 训练、实机 AWR 微调与本地推理侧车

```powershell
$env:PYTHONPATH = "$PWD\ml"

# 1) 全流程离线训练（Stage 0 全9类BC预热 + Stage 1 82016 自博弈PPO + 60局竞技场评测）
python -m advisor_ml.train_rl --bc-episodes 140 --ppo-iters 6 --ppo-episodes 80 --arena-games 60

# 2) （可选）导入实机离线插件录制的 offline_episodes.jsonl 执行 Stage 2 AWR 离线微调
python -m advisor_ml.train_rl --ingame-episodes .\ml\data\offline_episodes.jsonl

# 3) 启动本地 ONNX v2 推理侧车（自动优先加载 advisor_pointer_v2.onnx，支持文件变更热重载）
python -m advisor_ml.advisor_server --port 47820

# 4) 运行全部 9 项 Python 单测与 C# <-> Python 跨语言 E2E 联调
python -m unittest discover -s .\ml\tests -v
powershell -ExecutionPolicy Bypass -File .\tools\verify_e2e_bridge.ps1
```

---

## 许可证

本项目采用 [MIT License](LICENSE) 开源。
