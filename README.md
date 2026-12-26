# 星枢战术顾问 (AstralParty-XingShu-Advisor)

面向《吉星派对》(Astral Party) 与 **XingShu Core Engine v2** 的开源、**严格只读**双阶段 AI 战术顾问框架。  
架构灵感源自 `YuuLuo/spire-advisor` 的「Entity Transformer + Pointer Attention + 确定性 UXGuard + 本地推理侧车」，针对《吉星派对》的服务端权威特性与多人协作公平性重新设计。

> **公平性红线声明**：本项目默认以**策略推荐、概率计算与手动点选预选（仍需玩家手动点击确认）**为核心，**绝不包含**任何无人值守挂机、后台自动打牌循环或发包篡改逻辑；可选的「手动点击执行」模式仅在玩家主动点击副驾驶微按钮且处于 PVE 房间时生效，PVP 房自动降级为纯预选。

---

## 仓库架构

```text
AstralParty-XingShu-Advisor/
├── plugin/                         # Phase 1: XingShu Core Engine v2 外部 C# 插件 (PC + Android HybridCLR)
│   ├── XingShu.Advisor.csproj      # 无 P/Invoke、零外部 JSON 依赖、仅引用公开 Engine SDK
│   ├── build.ps1                   # 编译、运行纯 C# 单测、Mono.Cecil 兼容性检验、可选本地部署
│   ├── src/
│   │   ├── AdvisorPlugin.cs        # [XingShuPlugin] + IXingShuPlugin + IXingShuHotReloadablePlugin（支持局内热重载）
│   │   ├── AdvisorConfig.cs        # 持久化插件配置（含副驾驶坐标/缩放/锁定/折叠/页签状态）
│   │   ├── Protocol/
│   │   │   ├── DecisionFrame.cs    # Phase 1 / Phase 2 统一零 PII 决策帧与无依赖 JSON 编解码
│   │   │   ├── AdvisorTcpClient.cs # 非阻塞后台 Socket 客户端（127.0.0.1:47820，断线无缝回退 Phase 1）
│   │   │   └── DecisionRecorder.cs # 可选脱敏本地帧记录器（默认关闭，零 UID/昵称/房间号）
│   │   ├── Engine/
│   │   │   ├── HeroTacticalCatalog.cs # 全 38 名角色专属战术系数矩阵、9.6万场疯狂摩西精修数据与 50+ 效果牌语义
│   │   │   ├── TargetSelectScorer.cs  # 技能/卡牌目标推荐（自动跳过已标记怪 + 团队残血威胁优先 + 选怪/选队友框选）
│   │   │   ├── ChipPriorCatalog.cs # 筹码三选一实测先验 + 疯狂摩西充能/满胜率组合精修 + 刷新期望评估
│   │   │   ├── ChipPriorCatalog.Generated.cs # 由 tools/sync_priors_from_api.py 自动生成
│   │   │   ├── ShopScorer.cs       # 商店购牌评估（钱够优先保升星金 + 免费/残血缺防/帕露南特例 + 团队星币转账提示）
│   │   │   ├── CombatAdvisorMath.cs# 精确 1..6 骰子卷积（含摩西1250201破绽怪骰归0与1251201闪避下限+1、防闪/挑战/战斗牌）
│   │   │   ├── MoveRouteScorer.cs  # 29 类地块 + 钱够升星保障点最高优 + 保障点停留窗(FillingStation) + 岔路3D与2步前瞻
│   │   │   ├── MatchWinRateEstimator.cs # 动态对局通关率 (PVE 含团队升星曲线) / 胜率 (PVP) 逻辑回归评估
│   │   │   ├── BoardTurnAdvisor.cs # 主回合副驾驶（服务端权威可用性校验、跳过全标技能、手牌框选、星级雷达）
│   │   │   └── TacticalEngine.cs   # Phase 1 策略预设调度 + Phase 2 ONNX/UXGuard 融合
│   │   ├── Scanners/
│   │   │   ├── GameStateReader.cs  # 扫描器（FightWindow 挑战阶段直读、Buff印记检测、精确升星金币、手牌Guid匹配）
│   │   │   ├── CopilotActionBridge.cs # 副驾驶安全操作接入（仅手动点击触发：预选目标/商店/筹码/骰点/点亮3D岔路箭头）
│   │   │   └── AdvisorRuntimeLoop.cs # ~6.5 Hz 主线程零阻塞循环
│   │   └── UI/
│   │       ├── AdvisorComicChrome.cs     # 星枢 PR #13 漫画贴纸与战术锁敌框选渲染原语
│   │       ├── AdvisorCopilotPanel.cs    # 局内「星枢副驾驶」（宽弹窗贴顶防遮挡、玩法设置页、操作接入微按钮、胜率胶囊）
│   │       ├── NativeHighlightOverlay.cs # 直挂卡牌 com_Card 零漂移框选 + 已标记徽章 + 3D 落点信标（touchable=false）
│   │       └── AdvisorSettingsBuilder.cs # 基于 XingShuCenterPluginHost 的双皮肤设置页（含玩法流派与操作接入配置）
│   └── tests/AdvisorEngineTests.cs # 纯 C# 单元测试套件
├── ml/                             # Phase 2: 离线模仿学习 + Entity-Attention Pointer ONNX + 本地侧车
│   ├── requirements.txt            # numpy / scipy / onnxruntime / protobuf（无需 PyTorch 即可训练与导出）
│   ├── data/catalog_priors.json    # 脱敏公开统计先验与静态词表（无 PII）
│   ├── advisor_ml/
│   │   ├── schema.py               # 统一状态向量 [1, 32] 与候选实体矩阵 [1, 12, 28] 编码器
│   │   ├── model.py                # Entity Self-Attention + Pointer Attention + 纯 Python ONNX IR v9/Opset 17 导出器
│   │   ├── extract_server_dataset.py # 脱敏实时房/公开先验 -> 3-choose-1 模仿学习数据集构造
│   │   ├── extract_rep_dataset.py  # .rep 录像流（5212/5211 筹码事件）与 Phase 1 JSONL 提取器
│   │   ├── train.py                # 向量化 NumPy AdamW 训练器 + onnxruntime 数值一致性校验
│   │   ├── ux_guard.py             # 确定性战斗算术/经济护栏（覆盖模型违背必杀/必死/不可选的异常打分）
│   │   ├── infer_onnx.py           # CPU ONNX Runtime <2ms 单帧推理
│   │   └── advisor_server.py       # 127.0.0.1:47820 本地 TCP 推理侧车
│   └── tests/test_ml_pipeline.py   # 梯度数值校验、ONNX 导出一致性、UXGuard、.rep 解析与 TCP 端到端测试
└── tools/
    ├── sync_priors_from_api.py     # 拉取星枢公开脱敏对局统计并刷新 C# / JSON 先验表
    └── verify_e2e_bridge.ps1       # 跨语言联调：C# AdvisorTcpClient <-> Python ONNX 侧车端到端验证
```

---

## 快速开始

### 1. Phase 1：编译并安装 `XingShu.Advisor.dll`

前置：已安装星枢核心引擎 v2（`r8.79+` PC / `preview8.82+` Android），将产物放入游戏目录 `xingshu/plugins/XingShu.Advisor/`（含 `XingShu.Advisor.dll` 与 `plugin.json`）即可自动加载，**无需重新编译游戏核心 `__data`**。

```powershell
# 刷新最新全服脱敏角色×筹码先验（可选）
python .\tools\sync_priors_from_api.py

# 编译插件、跑纯 C# 单测、运行 Mono.Cecil 游戏兼容性检查
powershell -ExecutionPolicy Bypass -File .\plugin\build.ps1

# 同时部署到本机 Steam 国服插件目录测试
powershell -ExecutionPolicy Bypass -File .\plugin\build.ps1 -DeployLocal
```

### 2. Phase 2：训练轻量 ONNX 指针网络并启动本地侧车

无需安装 PyTorch 或 CUDA，仅需 `numpy`、`onnxruntime`、`protobuf` 即可完成训练、标准 ONNX Opset 17 导出与毫秒级本地推理：

```powershell
$env:PYTHONPATH = "$PWD\ml"

# 1) 使用仓库自带公开脱敏先验（或指定 --live-snapshots / --dataset）训练并导出 ONNX
python -m advisor_ml.train --prior-episodes 8000 --epochs 25

# 2) 启动本地推理侧车（默认仅监听 127.0.0.1:47820）
python -m advisor_ml.advisor_server --port 47820

# 3) 运行全部 Python 单元测试与 ONNX/TCP 集成测试
python -m unittest discover -s .\ml\tests -v

# 4) 运行 C# <-> Python ONNX 跨语言 TCP 端到端联调校验
powershell -ExecutionPolicy Bypass -File .\tools\verify_e2e_bridge.ps1
```

在游戏内打开星枢功能中心 → **扩展插件 → 战术顾问**，开启「连接本地 Phase 2 ONNX 推理侧车」即可将推荐引擎平滑升级为 **Entity-Attention Pointer ONNX + UXGuard**；侧车未启动时自动回退至 **Phase 1 本地规则引擎**，全程零卡顿。

---

## 许可证

本项目采用 [MIT License](LICENSE) 开源。
