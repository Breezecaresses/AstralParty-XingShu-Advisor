using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Core;
using Core.Scene;
using Core.Tutorial;
using Core.Unit;
using Cysharp.Threading.Tasks;
using FairyGUI;
using GameLogic;
using JxpdPve;
using Tools;
using UI;
using UnityEngine;

namespace XingShu.OfflinePve.Plugin
{
    /// <summary>
    /// Strictly local-offline 82016 AI Self-Play Driver & Trajectory Collector.
    /// HARD SAFETY GATE: NEVER executes a single action unless inside a verified
    /// local offline room (PveCoop.Active && PveManager.Current != null && MapId == 82016
    /// && RoomId in {82016001, 82016002}). Online multiplayer is 100% untouched.
    /// </summary>
    public sealed class OfflineAiDriver : MonoBehaviour
    {
        private static readonly FieldInfo PropUpWindowsField =
            typeof(UIManager).GetField("propUpWindows", BindingFlags.Instance | BindingFlags.Public);

        private static readonly FieldInfo FightAttackerDataField =
            typeof(FightWindow).GetField("_AttackerData", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo FightDefenderDataField =
            typeof(FightWindow).GetField("_DefenderData", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo FightDodgeNoAvailField =
            typeof(FightWindow).GetField("dodgeNoAvailable", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo ShopAlreadyCardsField =
            typeof(LandShopWindow).GetField("alreadyCards", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly PropertyInfo ShopCardGoodsProp =
            typeof(LandShopWindow).GetProperty("CardGoods", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly FieldInfo ShopCardGoodsField =
            typeof(LandShopWindow).GetField("CardGoods", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private OfflinePveConfig _config;
        private OfflineEpisodeRecorder _recorder;
        private readonly System.Random _rng = new System.Random();

        private float _nextTickUnscaled;
        private float _autoRestartAtUnscaled = -1f;
        private bool _episodeStartedForCurrentManager;
        private PveManager _trackedManager;
        private int _lastMoveActionRound = -1;
        private long _lastMoveActionPid = -1;
        private bool _skillAttemptedThisTurn;
        private float _idleEnteredUnscaled = -1f;
        private long _idleTrackedPid = -1;
        private int _idleTrackedRound = -1;
        private long _lastRelicClickSn = -1L;
        private float _lastRelicClickUnscaled = -10f;
        private float _lastFsmProgressUnscaled;
        private string _lastStateDigest = "";

        public string LiveStatus { get; private set; } = "待机（未进入离线对局）";
        public OfflineEpisodeRecorder Recorder => _recorder;

        public void Setup(OfflinePveConfig config)
        {
            _config = config;
            _recorder = new OfflineEpisodeRecorder();
            PveManager.AiDirectionPicker = HandleAiDirectionPick;
            PveManager.OnMatchFinished = HandleMatchFinished;
        }

        public void Teardown()
        {
            PveManager.AiDirectionPicker = null;
            PveManager.OnMatchFinished = null;
            _autoRestartAtUnscaled = -1f;
            Time.timeScale = 1f;
            _recorder?.AbortEpisode();
            try
            {
                if (IsSafeLocalOfflineRoom())
                {
                    PveManager.UninstallAllOfflineHooks();
                    PveCoop.RestoreAccount();
                }
            }
            catch { }
        }

        public void StartQuickSession()
        {
            if (_config == null) return;
            _autoRestartAtUnscaled = -1f;
            var boot = new Bootstrap();
            boot.KickQuickStart(_config.GetActivePresetHeroIds(), _config.DifficultyIndex, _config.TutorialBoost);
            LiveStatus = "正在快速启动本地 82016...";
        }

        public void StartManualSession()
        {
            if (_config == null) return;
            _autoRestartAtUnscaled = -1f;
            var boot = new Bootstrap();
            boot.KickManual(_config.DifficultyIndex, _config.TutorialBoost);
            LiveStatus = "正在打开 4 席官方选角流程...";
        }

        public void AbortSession()
        {
            _autoRestartAtUnscaled = -1f;
            _recorder?.AbortEpisode();
            Bootstrap.AbortAndReturnHome().Forget();
            LiveStatus = "已请求退出离线对局";
        }

        public static bool IsSafeLocalOfflineRoom()
        {
            try
            {
                if (!PveCoop.Active || PveManager.Current == null) return false;
                if (!SimpleSingletonProvider<SceneManager>.hasInstance
                    || SimpleSingletonProvider<SceneManager>.inst.currentType == null
                    || SimpleSingletonProvider<SceneManager>.inst.currentType.Value != SceneType.Battle)
                    return false;
                if (!SimpleSingletonProvider<GameLogicManager>.hasInstance) return false;
                var room = SimpleSingletonProvider<GameLogicManager>.inst.room?.curRoomInfo;
                if (room == null) return false;
                return room.MapId == 82016 && (room.Id == 82016001L || room.Id == 82016002L);
            }
            catch
            {
                return false;
            }
        }

        private bool ShouldAiDriveCurrentSeat()
        {
            if (_config == null || _config.AiDriverMode <= 0) return false;
            if (!IsSafeLocalOfflineRoom()) return false;
            if (_config.AiDriverMode == 2) return true;
            // Mode 1: P2-P4 AI teammates, P1 stays 100% manual
            return PveCoop.ActiveSeat >= 1;
        }

        private void Update()
        {
            if (_config == null) return;

            bool inOffline = IsSafeLocalOfflineRoom();

            // Auto-restart loop when finished and back on Home
            if (!inOffline)
            {
                if (Math.Abs(Time.timeScale - 1f) > 0.01f && _trackedManager != null)
                {
                    Time.timeScale = 1f;
                }
                // Safety net: if user exited mid-relic via game's built-in Esc/Exit menu,
                // cancel any pending local relic offer and hide any ghost RelicWindow over Home.
                try
                {
                    var smCheck = SimpleSingletonProvider<SceneManager>.hasInstance ? SimpleSingletonProvider<SceneManager>.inst : null;
                    if (smCheck != null && smCheck.currentType != null && smCheck.currentType.Value == SceneType.Home)
                    {
                        if (PveRelicReward.PendingSn != 0L || (SimpleSingletonProvider<UIManager>.hasInstance && SimpleSingletonProvider<UIManager>.inst.relic.isShowing))
                        {
                            PveRelicReward.CancelAndHide();
                            PveManager.HideOfflineBattlePopups();
                        }
                    }
                }
                catch { }
                _trackedManager = null;
                _episodeStartedForCurrentManager = false;
                _lastRelicClickSn = -1L;

                if (_autoRestartAtUnscaled > 0f && Time.unscaledTime >= _autoRestartAtUnscaled)
                {
                    if (_config.AiDriverMode == 2 && _config.AutoRestartEpisodes && !Bootstrap.IsStarting)
                    {
                        var sm = SimpleSingletonProvider<SceneManager>.hasInstance ? SimpleSingletonProvider<SceneManager>.inst : null;
                        if (sm != null && sm.currentType != null && sm.currentType.Value == SceneType.Home)
                        {
                            _autoRestartAtUnscaled = -1f;
                            StartQuickSession();
                        }
                    }
                    else
                    {
                        _autoRestartAtUnscaled = -1f;
                    }
                }
                else if (Bootstrap.IsStarting)
                {
                    LiveStatus = "正在加载 82016 离线对局...";
                }
                else
                {
                    LiveStatus = _recorder != null && _recorder.CompletedEpisodes > 0
                        ? $"待机 · 已完赛 {_recorder.CompletedEpisodes} 局 (胜 {_recorder.WonEpisodes} 局 · {_recorder.TotalRecordedSteps} 步)"
                        : "待机（大厅点击快速开局即可本地单机 82016）";
                }
                return;
            }

            // Inside verified local offline 82016 room
            if (_trackedManager != PveManager.Current)
            {
                _trackedManager = PveManager.Current;
                _episodeStartedForCurrentManager = false;
            }
            if (!_episodeStartedForCurrentManager)
            {
                _episodeStartedForCurrentManager = true;
                int[] heroIds = new int[4];
                for (int i = 0; i < PveCoop.Seats.Count && i < 4; i++) heroIds[i] = PveCoop.Seats[i].HeroId;
                int diff = PveManager.Current.PveConfig != null ? PveManager.Current.PveConfig.DifficultyIndex : _config.DifficultyIndex;
                _recorder.BeginEpisode(diff, heroIds);
                _lastFsmProgressUnscaled = Time.unscaledTime;
            }

            // Apply time acceleration ONLY while AI is actively driving inside local offline room
            bool driveNow = ShouldAiDriveCurrentSeat();
            float desiredScale = driveNow ? Mathf.Clamp(_config.AiTimeScale, 1f, 10f) : 1f;
            if (Math.Abs(Time.timeScale - desiredScale) > 0.05f)
            {
                Time.timeScale = desiredScale;
            }

            int curRound = 0;
            try { curRound = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo.Round; } catch { }
            LiveStatus = $"离线 82016 运行中 · R{curRound} · P{PveCoop.ActiveSeat + 1} · "
                + (driveNow ? $"AI自博弈({desiredScale:0.#}x)" : "手动控制")
                + $" · 本局已录 {_recorder.CurrentEpisodeSteps} 步";

            if (!driveNow) return;
            if (Time.unscaledTime < _nextTickUnscaled) return;
            _nextTickUnscaled = Time.unscaledTime + 0.16f;

            try
            {
                StepAiDecision(curRound);
            }
            catch (Exception e)
            {
                PveLog.W("[ai-driver] step EX " + e.GetType().Name + " " + e.Message);
            }
        }

        private void LateUpdate()
        {
            // Reinforce offline AI acceleration after GameSpeedControllerGUI.Update()
            // ONLY while actively AI-driving inside a verified local offline 82016 room.
            if (_config == null) return;
            if (!IsSafeLocalOfflineRoom() || !ShouldAiDriveCurrentSeat()) return;
            float desiredScale = Mathf.Clamp(_config.AiTimeScale, 1f, 10f);
            if (Math.Abs(Time.timeScale - desiredScale) > 0.05f)
            {
                Time.timeScale = desiredScale;
            }
        }

        private void HandleMatchFinished(bool win, int finalRound, int clues, int deaths, int bossHp)
        {
            Time.timeScale = 1f;
            float avgLv = 0f;
            try
            {
                var heroes = PveBoard.AllHeroes();
                if (heroes.Count > 0)
                {
                    int sum = 0;
                    for (int i = 0; i < heroes.Count; i++)
                        sum += heroes[i].Property?.level != null ? heroes[i].Property.level.Value : 0;
                    avgLv = (float)sum / heroes.Count;
                }
            }
            catch { }

            if (_config != null && _config.RecordEpisodes)
            {
                _recorder.FinishAndFlush(_config.EpisodesOutputPath, win, finalRound, clues, deaths, bossHp, avgLv);
            }
            else
            {
                _recorder.AbortEpisode();
            }

            if (_config != null && _config.AiDriverMode == 2 && _config.AutoRestartEpisodes)
            {
                _autoRestartAtUnscaled = Time.unscaledTime + 3.0f;
            }
        }

        private void StepAiDecision(int round)
        {
            var uiMgr = SimpleSingletonProvider<UIManager>.inst;
            var logic = SimpleSingletonProvider<GameLogicManager>.inst;
            if (uiMgr == null || logic == null || logic.battle == null) return;
            var self = logic.battle.GetSelfPlayerData();
            if (self == null || self.player == null) return;

            // Priority 1: Fight Window (steps 1 / 3 / 5)
            var fightWin = FindShownWindow<FightWindow>(uiMgr);
            if (fightWin != null && TryDriveFightWindow(logic, self, fightWin, round))
            {
                MarkProgress("fight");
                return;
            }

            // Priority 2: FillingStation Window (Star-Up)
            var stationWin = FindShownWindow<LandFillingStationWindow>(uiMgr);
            if (stationWin != null && TryDriveFillingStation(logic, self, stationWin, round))
            {
                MarkProgress("station");
                return;
            }

            // Priority 3: Relic 3-Choice Window (ONLY once MapType==4 is ready!)
            var relicWin = FindShownWindow<RelicWindow>(uiMgr);
            if (relicWin != null && PveRelicReward.IsReadyForClick && TryDriveRelicWindow(logic, self, relicWin, round))
            {
                MarkProgress("relic");
                return;
            }

            // Priority 4: Relic Shop 5249 Price Confirm Window
            var landRelicWin = FindShownWindow<LandRelicWindow>(uiMgr);
            if (landRelicWin != null && TryDriveLandRelicWindow(logic, self, landRelicWin, round))
            {
                MarkProgress("land_relic");
                return;
            }

            // Priority 5: PVE Card Shop Window
            var shopWin = FindShownWindow<LandShopWindow>(uiMgr);
            if (shopWin != null && TryDriveShopWindow(logic, self, shopWin, round))
            {
                MarkProgress("shop");
                return;
            }

            // Priority 6: Monster Target Select Window
            var monWin = FindShownWindow<BattleSelectMonsterWindow>(uiMgr);
            if (monWin != null && TryDriveSelectMonsterWindow(logic, self, monWin, round))
            {
                MarkProgress("select_mon");
                return;
            }

            // Priority 7: LoseCard / CardWindow safety handler (never deadlock)
            var loseWin = FindShownWindow<LoseCardWindow>(uiMgr);
            if (loseWin != null && TryDriveLoseCardWindow(loseWin))
            {
                MarkProgress("lose_card");
                return;
            }
            var cardWin = FindShownWindow<CardWindow>(uiMgr);
            if (cardWin != null && TryDriveCardWindow(cardWin))
            {
                MarkProgress("card_win");
                return;
            }

            // Priority 8: Main board Idle turn (skill -> move dice)
            TryDriveMainTurn(logic, self, round);
        }

        private void MarkProgress(string tag)
        {
            _lastFsmProgressUnscaled = Time.unscaledTime;
            _lastStateDigest = tag;
        }

        private bool TryDriveFightWindow(GameLogicManager logic, BattlePlayerData self, FightWindow win, int round)
        {
            var ui = win.contentPane as UIFightWindow;
            if (ui == null || ui.isDisposed || ui.step == null) return false;
            int step = ui.step.selectedIndex;
            long selfId = self.player.Id;

            if (step == 1)
            {
                if (ui.com_LaunchPK == null || !ui.com_LaunchPK.visible) return false;
                BattlePlayerData attacker = FightAttackerDataField?.GetValue(win) as BattlePlayerData;
                BattlePlayerData defender = FightDefenderDataField?.GetValue(win) as BattlePlayerData;
                if (attacker == null || defender == null || attacker.player.Id != selfId) return false;

                bool canSkip = ui.com_LaunchPK.btn_Leave != null && ui.com_LaunchPK.btn_Leave.visible && ui.com_LaunchPK.btn_Leave.touchable && !ui.com_LaunchPK.btn_Leave.grayed;
                int selfHp = self.Property.HP.Value;
                int selfAtk = self.Property.ATK.Value;
                int selfDef = self.Property.DEF.Value;
                int oppHp = defender.Property.HP.Value;
                int oppAtk = defender.Property.ATK.Value;
                int oppDef = defender.Property.DEF.Value;
                bool canCounter = defender.Property.Counter == null || defender.Property.Counter.Value;
                bool mosesZero = self.player.Hero.HeroId == 125 && defender.buffContainer != null && defender.buffContainer.Contain(1250201);

                double attackScore = 0.65;
                if (selfAtk + 3.5 - oppDef >= oppHp) attackScore += 0.35; // likely kill
                if (!canCounter || mosesZero) attackScore += 0.25;
                double counterDmg = (canCounter && !mosesZero) ? Math.Max(1.0, oppAtk + 3.5 - selfDef - 3.5) : 0.0;
                if (counterDmg >= selfHp && oppHp > selfAtk + 4 - oppDef) attackScore -= 0.70; // lethal counter risk!
                double skipScore = canSkip ? 0.50 : -99.0;

                double[] scores = new double[] { attackScore, skipScore };
                bool[] legal = new bool[] { true, canSkip };
                string frameJson = BuildMiniFrameJson("FightChallenge", round, self,
                    new string[] { "challenge", "skip_challenge" },
                    new int[] { defender.player.characterConfig != null ? defender.player.characterConfig.Id : 0, 0 },
                    new int[] { 0, 0 }, new int[] { 0, 0 },
                    legal, oppHp, oppAtk, oppDef, canCounter, canSkip, mosesZero, 0);

                int chosen = ChooseAction(frameJson, scores, legal, out double[] probs, out string src);
                RecordIfEnabled(round, "FightChallenge", src, chosen, probs, frameJson);

                if (chosen == 1 && canSkip)
                {
                    PveLog.W("[ai-driver] fight R" + round + " P" + (PveCoop.ActiveSeat + 1) + " challenge -> skip (" + src + ")");
                    ui.com_LaunchPK.btn_Leave.onClick.Call();
                }
                else if (ui.com_LaunchPK.btn_PK != null)
                {
                    PveLog.W("[ai-driver] fight R" + round + " P" + (PveCoop.ActiveSeat + 1) + " challenge -> attack (" + src + ")");
                    ui.com_LaunchPK.btn_PK.onClick.Call();
                }
                _nextTickUnscaled = Time.unscaledTime + 0.25f;
                return true;
            }

            if (step == 3)
            {
                if (ui.com_Card != null && ui.com_Card.btn_FinishPkCard != null
                    && ui.com_Card.btn_FinishPkCard.visible && ui.com_Card.btn_FinishPkCard.touchable)
                {
                    ui.com_Card.btn_FinishPkCard.onClick.Call();
                    _nextTickUnscaled = Time.unscaledTime + 0.22f;
                    return true;
                }
                return false;
            }

            if (step == 5)
            {
                var fight = logic.fight?.battleFightData;
                if (fight == null || fight.defenderInfo == null || fight.defenderInfo.PlayerId != selfId) return false;
                bool defVis = ui.btn_Defend != null && ui.btn_Defend.visible && ui.btn_Defend.touchable;
                bool dodgeBlocked = FightDodgeNoAvailField?.GetValue(win) is bool b && b;
                bool ddgVis = ui.btn_Dodge != null && ui.btn_Dodge.visible && ui.btn_Dodge.touchable && ui.btn_Dodge.enabled && !dodgeBlocked;
                if (!defVis && !ddgVis) return false;

                int selfHp = self.Property.HP.Value;
                int selfDef = fight.defenderInfo.MinDef;
                int oppAtk = fight.attackerInfo.MaxAtk;
                int atkDie = (fight.attackerInfo.Point >= 1 && fight.attackerInfo.Point <= 6) ? fight.attackerInfo.Point : 0;
                BattlePlayerData opp = logic.battle.GetPlayerDataById(fight.attackerInfo.PlayerId);
                bool mosesZero = self.player.Hero.HeroId == 125 && opp != null && opp.buffContainer != null && opp.buffContainer.Contain(1250201);
                if (mosesZero) atkDie = 0;

                // Exact 1d6 survival comparison
                ComputeExactDefendDodge(selfHp, selfDef, oppAtk, atkDie, mosesZero, out double defSurv, out double defExpDmg, out double ddgSurv, out double ddgExpDmg);
                double defScore = defSurv * 10.0 - defExpDmg * 0.6;
                double ddgScore = ddgVis ? (ddgSurv * 10.0 - ddgExpDmg * 0.6) : -99.0;

                double[] scores = new double[] { defScore, ddgScore };
                bool[] legal = new bool[] { defVis, ddgVis };
                string frameJson = BuildMiniFrameJson("FightDefendDodge", round, self,
                    new string[] { "defend", "dodge" },
                    new int[] { 0, 0 }, new int[] { 0, 0 }, new int[] { 0, 0 },
                    legal, opp != null ? opp.Property.HP.Value : 10, oppAtk, 0, true, false, mosesZero, atkDie);

                int chosen = ChooseAction(frameJson, scores, legal, out double[] probs, out string src);
                RecordIfEnabled(round, "FightDefendDodge", src, chosen, probs, frameJson);

                if (chosen == 1 && ddgVis)
                {
                    PveLog.W("[ai-driver] fight R" + round + " P" + (PveCoop.ActiveSeat + 1) + " defend/dodge -> dodge (" + src + ")");
                    ui.btn_Dodge.onClick.Call();
                }
                else if (defVis)
                {
                    PveLog.W("[ai-driver] fight R" + round + " P" + (PveCoop.ActiveSeat + 1) + " defend/dodge -> defend (" + src + ")");
                    ui.btn_Defend.onClick.Call();
                }
                _nextTickUnscaled = Time.unscaledTime + 0.25f;
                return true;
            }
            return false;
        }

        private bool TryDriveFillingStation(GameLogicManager logic, BattlePlayerData self, LandFillingStationWindow win, int round)
        {
            var ui = win.contentPane as UILandFillingStationWindow;
            if (ui == null || ui.isDisposed || ui.btn_Stop == null || !ui.btn_Stop.visible) return false;
            bool canStop = ui.btn_Stop.touchable && !ui.btn_Stop.grayed;
            bool canCont = ui.btn_Continue != null && ui.btn_Continue.visible && ui.btn_Continue.touchable && !ui.btn_Continue.grayed;

            int star = self.Property.level.Value;
            int gold = self.Property.gold.Value;
            int need = NextStarGold(star);
            bool canUpgrade = star < 3 && gold >= need;

            double[] scores = new double[] { canUpgrade ? 2.5 : 0.2, canUpgrade ? -1.5 : 1.0 };
            bool[] legal = new bool[] { canStop, canCont };
            int standId = self.CharacterInst?.standLand != null ? self.CharacterInst.standLand.Id : 0;
            string frameJson = BuildMiniFrameJson("FillingStation", round, self,
                new string[] { "stop_upgrade", "continue_move" },
                new int[] { standId, standId }, new int[] { 0, 0 }, new int[] { 0, 0 },
                legal, 0, 0, 0, false, false, false, 0);

            int chosen = ChooseAction(frameJson, scores, legal, out double[] probs, out string src);
            RecordIfEnabled(round, "FillingStation", src, chosen, probs, frameJson);

            if (chosen == 0 && canStop)
            {
                PveLog.W("[ai-driver] station R" + round + " P" + (PveCoop.ActiveSeat + 1) + " -> stop_upgrade (" + src + ")");
                ui.btn_Stop.onClick.Call();
            }
            else if (canCont)
            {
                PveLog.W("[ai-driver] station R" + round + " P" + (PveCoop.ActiveSeat + 1) + " -> continue (" + src + ")");
                ui.btn_Continue.onClick.Call();
            }
            else if (canStop) ui.btn_Stop.onClick.Call();
            _nextTickUnscaled = Time.unscaledTime + 0.25f;
            return true;
        }

        private bool TryDriveRelicWindow(GameLogicManager logic, BattlePlayerData self, RelicWindow win, int round)
        {
            if (!PveRelicReward.IsReadyForClick) return false;
            var room = logic.room?.curRoomInfo;
            if (room == null || room.info == null || room.info.MapType == 10) return false;

            var ui = win.contentPane as UIRelicWindow;
            if (ui == null || ui.isDisposed || ui.list_Relic == null || ui.list_Relic.numChildren <= 0) return false;

            long sn = PveRelicReward.PendingSn;
            if (sn != 0L && sn == _lastRelicClickSn && Time.unscaledTime - _lastRelicClickUnscaled < 1.5f)
            {
                return true; // wait for HandleSelectAsync to finish granting & closing
            }

            var items = new List<UIRelic_Button_Item>(4);
            var slotIndices = new List<int>(4);
            var ids = new List<int>(4);
            var quals = new List<int>(4);
            for (int i = 0; i < ui.list_Relic.numChildren; i++)
            {
                if (ui.list_Relic.GetChildAt(i) is UIRelic_Button_Item btn && !btn.isDisposed && btn.visible)
                {
                    // UI.RelicWindow.RendererRelicItem stores the slot index (0, 1, 2) in btn.data,
                    // NOT the relic ID! Resolve the real relic ID from PveRelicReward.PendingCandidateAt.
                    int slotIdx = (btn.data is int iv) ? iv : i;
                    int rid = PveRelicReward.PendingCandidateAt(slotIdx);
                    int q = 1;
                    try
                    {
                        if (rid > 0 && StaticConfigure.Relic != null && StaticConfigure.Relic.InfoDict.TryGetValue(rid, out var rcfg) && rcfg != null)
                            q = (int)rcfg.RelicQualityType;
                    }
                    catch { }
                    items.Add(btn);
                    slotIndices.Add(slotIdx);
                    ids.Add(rid);
                    quals.Add(q);
                }
            }
            if (items.Count == 0) return false;

            int k = items.Count;
            var types = new string[k];
            var costs = new int[k];
            var scores = new double[k];
            var legal = new bool[k];
            for (int i = 0; i < k; i++)
            {
                types[i] = "pick_chip";
                costs[i] = 0;
                legal[i] = true;
                // Quality baseline + high-value PVE staples
                double s = quals[i] * 0.8 + 0.2;
                int rid = ids[i];
                if (rid == 50098 || rid == 50099 || rid == 50100 || rid == 50101) s += 0.5;
                if (rid == 50017 || rid == 50026 || rid == 50083 || rid == 50092 || rid == 50093) s += 0.4;
                scores[i] = s;
            }

            string frameJson = BuildMiniFrameJson("ChipSelect", round, self, types, ids.ToArray(), costs, quals.ToArray(), legal, 0, 0, 0, false, false, false, 0);
            int chosen = ChooseAction(frameJson, scores, legal, out double[] probs, out string src);
            RecordIfEnabled(round, "ChipSelect", src, chosen, probs, frameJson);

            PveLog.W("[ai-driver] relic R" + round + " P" + (PveCoop.ActiveSeat + 1)
                + " sn=" + sn + " -> idx=" + slotIndices[chosen] + " chip=" + ids[chosen]
                + " q=" + quals[chosen] + " mapType=" + room.info.MapType + " (" + src + ")");
            _lastRelicClickSn = sn;
            _lastRelicClickUnscaled = Time.unscaledTime;

            items[chosen].onClick.Call();
            if (ui.btn_Select != null && ui.btn_Select.visible && ui.btn_Select.touchable && !ui.btn_Select.grayed)
            {
                ui.btn_Select.onClick.Call();
            }
            _nextTickUnscaled = Time.unscaledTime + 0.35f;
            return true;
        }

        private bool TryDriveLandRelicWindow(GameLogicManager logic, BattlePlayerData self, LandRelicWindow win, int round)
        {
            var ui = win.contentPane as UILandRelicWindow;
            if (ui == null || ui.isDisposed) return false;
            int price = PveRelicShop.PriceFor(PveRelicShop.BoughtCount(self.player.Id));
            int gold = self.Property.gold.Value;
            int star = self.Property.level.Value;
            int need = NextStarGold(star);
            bool afford = gold >= price;
            // Buy chip when affordable AND either already star 3, or surplus over star-up, or cheap first chip (10g)
            bool wantBuy = afford && (star >= 3 || gold - price >= need || (price <= 10 && gold >= 12));
            if (wantBuy && ui.btn_Sure != null && ui.btn_Sure.visible && ui.btn_Sure.touchable && !ui.btn_Sure.grayed)
            {
                ui.btn_Sure.onClick.Call();
            }
            else if (ui.btn_Cancel != null && ui.btn_Cancel.visible && ui.btn_Cancel.touchable)
            {
                ui.btn_Cancel.onClick.Call();
            }
            _nextTickUnscaled = Time.unscaledTime + 0.25f;
            return true;
        }

        private bool TryDriveShopWindow(GameLogicManager logic, BattlePlayerData self, LandShopWindow win, int round)
        {
            var ui = win.contentPane as UILandShopWindow;
            if (ui == null || ui.isDisposed || ui.list_Card == null) return false;

            object goodsObj = ShopCardGoodsProp?.GetValue(win, null) ?? ShopCardGoodsField?.GetValue(win);
            var goods = goodsObj as IList;
            int n = goods != null ? goods.Count : 0;
            var sold = new List<bool>(n);
            if (ShopAlreadyCardsField?.GetValue(win) is IEnumerable se)
                foreach (object o in se) sold.Add(o is bool b && b);

            int star = self.Property.level.Value;
            int gold = self.Property.gold.Value;
            int need = NextStarGold(star);
            int handCount = self.cardContainer?._HandCards != null ? self.cardContainer._HandCards.Count : 0;

            var btnByIdx = new Dictionary<int, UILandShop_Button_Card>();
            for (int c = 0; c < ui.list_Card.numChildren; c++)
            {
                if (ui.list_Card.GetChildAt(c) is UILandShop_Button_Card sb && !sb.isDisposed && sb.data is int idx)
                    btnByIdx[idx] = sb;
            }

            var types = new List<string>(n + 1);
            var ids = new List<int>(n + 1);
            var costs = new List<int>(n + 1);
            var quals = new List<int>(n + 1);
            var scores = new List<double>(n + 1);
            var legal = new List<bool>(n + 1);

            for (int i = 0; i < n; i++)
            {
                int cid = ReadTupleInt(goods[i], "Item1");
                int price = ReadTupleInt(goods[i], "Item2");
                btnByIdx.TryGetValue(i, out var sb);
                bool isSold = (i < sold.Count && sold[i]) || (sb != null && sb.isSold != null && sb.isSold.selectedIndex == 1);
                bool canBuy = !isSold && sb != null && gold >= price && handCount < 8;
                double s = 0.25;
                if (price == 0) s += 1.5; // free card exception
                if (star < 3 && gold - price < need && price > 0) s -= 1.2; // protect star-up gold!
                else if (gold - price >= 3) s += 0.45;
                types.Add("buy_card");
                ids.Add(cid);
                costs.Add(price);
                quals.Add(0);
                scores.Add(s);
                legal.Add(canBuy);
            }
            // Skip shop action
            int skipIdx = types.Count;
            types.Add("skip_shop");
            ids.Add(0);
            costs.Add(0);
            quals.Add(0);
            scores.Add(0.50);
            legal.Add(true);

            string frameJson = BuildMiniFrameJson("ShopBuy", round, self, types.ToArray(), ids.ToArray(), costs.ToArray(), quals.ToArray(), legal.ToArray(), 0, 0, 0, false, false, false, 0);
            int chosen = ChooseAction(frameJson, scores.ToArray(), legal.ToArray(), out double[] probs, out string src);
            RecordIfEnabled(round, "ShopBuy", src, chosen, probs, frameJson);

            if (chosen < n && legal[chosen] && btnByIdx.TryGetValue(chosen, out var buyBtn))
            {
                PveLog.W("[ai-driver] shop R" + round + " P" + (PveCoop.ActiveSeat + 1) + " -> buy card=" + ids[chosen] + " (" + src + ")");
                buyBtn.onTouchBegin.Call();
                if (ui.btn_Pay != null && ui.btn_Pay.visible && ui.btn_Pay.touchable)
                {
                    ui.btn_Pay.onClick.Call();
                    _nextTickUnscaled = Time.unscaledTime + 0.28f;
                    return true;
                }
            }
            if (ui.btn_Leave != null && ui.btn_Leave.visible && ui.btn_Leave.touchable)
            {
                PveLog.W("[ai-driver] shop R" + round + " P" + (PveCoop.ActiveSeat + 1) + " -> leave (" + src + ")");
                ui.btn_Leave.onClick.Call();
            }
            _nextTickUnscaled = Time.unscaledTime + 0.28f;
            return true;
        }

        private bool TryDriveSelectMonsterWindow(GameLogicManager logic, BattlePlayerData self, BattleSelectMonsterWindow win, int round)
        {
            var ui = win.contentPane as UIBattleSelectMonsterWindow;
            if (ui == null || ui.isDisposed || ui.list_Monster == null) return false;

            var items = new List<UIButton_MonsterItem>();
            var ids = new List<int>();
            var scores = new List<double>();
            var legal = new List<bool>();
            var types = new List<string>();
            var costs = new List<int>();
            var quals = new List<int>();
            int selfHeroId = self.player.Hero.HeroId;

            for (int i = 0; i < ui.list_Monster.numChildren; i++)
            {
                if (ui.list_Monster.GetChildAt(i) is UIButton_MonsterItem item && !item.isDisposed && item.visible && item.touchable)
                {
                    long pid = item.data is long lp ? lp : (item.data is int ip ? ip : 0L);
                    var tgt = pid != 0L ? logic.battle.GetPlayerDataById(pid) : null;
                    int mid = tgt?.player?.characterConfig != null ? tgt.player.characterConfig.Id : 0;
                    int hp = tgt?.Property?.HP != null ? tgt.Property.HP.Value : 10;
                    bool alreadyMarked = selfHeroId == 125 && tgt?.buffContainer != null && tgt.buffContainer.Contain(1250201);
                    double s = 1.0;
                    if (mid == 1067) s += 0.9; // Boss priority
                    else if (mid == 1068) s += 0.6;
                    if (hp <= 6) s += 0.4;
                    if (alreadyMarked) s -= 2.5; // never waste Moses mark on already-marked monster!
                    items.Add(item);
                    ids.Add(mid);
                    scores.Add(s);
                    legal.Add(true);
                    types.Add("target_monster");
                    costs.Add(0);
                    quals.Add(mid == 1067 ? 1 : 0);
                }
            }
            if (items.Count == 0)
            {
                if (ui.btn_Cancel != null && ui.btn_Cancel.visible && ui.btn_Cancel.touchable) ui.btn_Cancel.onClick.Call();
                return true;
            }

            // If Moses already marked every selectable monster, cancel to save cooldown
            if (selfHeroId == 125)
            {
                bool anyUnmarked = false;
                for (int i = 0; i < scores.Count; i++)
                {
                    if (scores[i] > 0.0) { anyUnmarked = true; break; }
                }
                if (!anyUnmarked && ui.btn_Cancel != null && ui.btn_Cancel.visible && ui.btn_Cancel.touchable)
                {
                    PveLog.W("[ai-driver] select_mon R" + round + " P" + (PveCoop.ActiveSeat + 1) + " -> cancel (all monsters already marked)");
                    ui.btn_Cancel.onClick.Call();
                    _nextTickUnscaled = Time.unscaledTime + 0.25f;
                    return true;
                }
            }

            string frameJson = BuildMiniFrameJson("TargetSelect", round, self, types.ToArray(), ids.ToArray(), costs.ToArray(), quals.ToArray(), legal.ToArray(), 0, 0, 0, false, false, false, 0);
            int chosen = ChooseAction(frameJson, scores.ToArray(), legal.ToArray(), out double[] probs, out string src);
            RecordIfEnabled(round, "TargetSelect", src, chosen, probs, frameJson);

            PveLog.W("[ai-driver] select_mon R" + round + " P" + (PveCoop.ActiveSeat + 1) + " -> target=" + ids[chosen] + " (" + src + ")");
            items[chosen].onClick.Call();
            if (ui.btn_Sure != null && ui.btn_Sure.visible && ui.btn_Sure.touchable)
                ui.btn_Sure.onClick.Call();
            _nextTickUnscaled = Time.unscaledTime + 0.25f;
            return true;
        }

        private bool TryDriveLoseCardWindow(LoseCardWindow win)
        {
            var ui = win.contentPane as UILoseCardWindow;
            if (ui == null || ui.isDisposed) return false;
            if (ui.list_Card != null && ui.list_Card.numChildren > 0)
            {
                var first = ui.list_Card.GetChildAt(0);
                if (first != null && !first.isDisposed) first.onClick.Call();
            }
            if (ui.btn_Sure != null && ui.btn_Sure.visible && ui.btn_Sure.touchable && !ui.btn_Sure.grayed) ui.btn_Sure.onClick.Call();
            else if (ui.btn_Lose != null && ui.btn_Lose.visible && ui.btn_Lose.touchable && !ui.btn_Lose.grayed) ui.btn_Lose.onClick.Call();
            else if (ui.btn_Select != null && ui.btn_Select.visible && ui.btn_Select.touchable && !ui.btn_Select.grayed) ui.btn_Select.onClick.Call();
            else if (ui.btn_Cancel != null && ui.btn_Cancel.visible && ui.btn_Cancel.touchable) ui.btn_Cancel.onClick.Call();
            _nextTickUnscaled = Time.unscaledTime + 0.25f;
            return true;
        }

        private bool TryDriveCardWindow(CardWindow win)
        {
            var ui = win.contentPane as UICardWindow;
            if (ui == null || ui.isDisposed) return false;
            try
            {
                win.CancelUseCard();
            }
            catch
            {
                try { win.Hide(); } catch { }
            }
            _nextTickUnscaled = Time.unscaledTime + 0.25f;
            return true;
        }

        private void TryDriveMainTurn(GameLogicManager logic, BattlePlayerData self, int round)
        {
            var fsm = TutorialGame.GetSystem<TutorialPlayerActionFSM>();
            if (fsm == null || fsm.CurrentState != PlayerActionType.Idle || fsm.PlayerId != self.player.Id)
            {
                _idleEnteredUnscaled = -1f;
                return;
            }

            if (logic.action == null) return;
            bool canCardAction = logic.action.playerAction == PlayerActionEnum.CARD && logic.action.CardSN != 0L;
            bool canMoveAction = logic.action.playerAction == PlayerActionEnum.MOVE && logic.action.throwDiceSn != 0L;
            if (!canCardAction && !canMoveAction) return;

            var handUi = logic.battle?.handCard?.UIObject;
            if (handUi == null || handUi.isDisposed) return;

            if (_idleEnteredUnscaled < 0f || _idleTrackedPid != self.player.Id || _idleTrackedRound != round)
            {
                _idleEnteredUnscaled = Time.unscaledTime;
                _idleTrackedPid = self.player.Id;
                _idleTrackedRound = round;
                return;
            }
            if (Time.unscaledTime - _idleEnteredUnscaled < 0.25f) return;

            if (_lastMoveActionRound != round || _lastMoveActionPid != self.player.Id)
            {
                _lastMoveActionRound = round;
                _lastMoveActionPid = self.player.Id;
                _skillAttemptedThisTurn = false;
            }

            // Try active skill once per turn ONLY for implemented Self / MonsterTarget skills
            // whose target UI OfflineAiDriver drives (never open HeroTarget / LandTarget UIs that could stall).
            if (!_skillAttemptedThisTurn && canCardAction
                && handUi.com_Skill != null && handUi.com_Skill.btn_Skill != null
                && handUi.com_Skill.btn_Skill.visible && handUi.com_Skill.btn_Skill.touchable && !handUi.com_Skill.btn_Skill.grayed)
            {
                _skillAttemptedThisTurn = true;
                if (CanAutoCastActiveSkill(self, out int autoSkillId))
                {
                    PveLog.W("[ai-driver] skill R" + round + " P" + (PveCoop.ActiveSeat + 1) + " hero=" + self.player.Hero.HeroId + " skillId=" + autoSkillId);
                    handUi.com_Skill.btn_Skill.onClick.Call();
                    _nextTickUnscaled = Time.unscaledTime + 0.35f;
                    MarkProgress("skill");
                    return;
                }
            }

            if (handUi.btn_Move != null && handUi.btn_Move.visible && handUi.btn_Move.touchable && !handUi.btn_Move.grayed)
            {
                PveLog.W("[ai-driver] move R" + round + " P" + (PveCoop.ActiveSeat + 1) + " hero=" + self.player.Hero.HeroId + " action=" + logic.action.playerAction);
                handUi.btn_Move.onClick.Call();
                _idleEnteredUnscaled = -1f;
                _nextTickUnscaled = Time.unscaledTime + 0.35f;
                MarkProgress("move");
            }
        }

        private static bool CanAutoCastActiveSkill(BattlePlayerData self, out int skillId)
        {
            skillId = 0;
            if (self == null || self.CharacterInst == null) return false;
            var ps = self.CharacterInst.skill as PveSkill;
            if (ps == null || ps.skillId == 0) return false;
            skillId = ps.skillId;
            PveSkillDef def = PveSkillTable.Get(skillId);
            if (def == null || !def.Implemented) return false;
            // Only cast Self skills or BattleSelectMonsterWindow MonsterTarget skills (skip summon UI 11102)
            if (def.Kind != PveSkillKind.Self && (def.Kind != PveSkillKind.MonsterTarget || skillId == 11102))
                return false;

            var monsters = PveBoard.Monsters();
            if (monsters == null || monsters.Count == 0)
            {
                if (def.Kind == PveSkillKind.MonsterTarget) return false;
            }
            if (skillId == 12502)
            {
                // Moses: only cast when at least one alive monster lacks buff 1250201
                for (int i = 0; i < monsters.Count; i++)
                {
                    var m = monsters[i];
                    if (m != null && (m.buffContainer == null || !m.buffContainer.Contain(1250201)))
                        return true;
                }
                return false;
            }
            if (skillId == 12202)
            {
                // Megas orbital strike: require >= 2 hand cards and at least one monster
                int hc = self.cardContainer?._HandCards != null ? self.cardContainer._HandCards.Count : 0;
                return hc >= 2 && monsters != null && monsters.Count > 0;
            }
            if (skillId == 10601)
            {
                // Avoid unnecessary self-damage when no monsters or already low HP
                int hp = self.Property?.HP != null ? self.Property.HP.Value : 0;
                int maxHp = self.Property != null ? Math.Max(1, self.Property.maxHP) : 1;
                return monsters != null && monsters.Count > 0 && hp * 2 > maxHp;
            }
            return true;
        }

        private int HandleAiDirectionPick(long playerId, int standLandId, List<int> opts)
        {
            if (!ShouldAiDriveCurrentSeat() || opts == null || opts.Count == 0) return -1;
            var self = PveData.PD(playerId);
            if (self == null) return opts[0];
            int round = 1;
            try { round = SimpleSingletonProvider<GameLogicManager>.inst.room.curRoomInfo.Round; } catch { }

            int star = self.Property.level.Value;
            int gold = self.Property.gold.Value;
            int need = NextStarGold(star);
            bool wantStar = star < 3 && gold >= need;

            int k = opts.Count;
            var types = new string[k];
            var costs = new int[k];
            var quals = new int[k];
            var scores = new double[k];
            var legal = new bool[k];

            for (int i = 0; i < k; i++)
            {
                int nxt = opts[i];
                types[i] = "fork_landing";
                costs[i] = 1;
                quals[i] = 0;
                legal[i] = true;
                scores[i] = ScoreBranchDirection(nxt, standLandId, wantStar, self);
            }

            string frameJson = BuildMiniFrameJson("ForkRoute", round, self, types, opts.ToArray(), costs, quals, legal, 0, 0, 0, false, false, false, 0);
            int chosen = ChooseAction(frameJson, scores, legal, out double[] probs, out string src);
            RecordIfEnabled(round, "ForkRoute", src, chosen, probs, frameJson);
            PveLog.W("[ai-driver] fork R" + round + " P" + (PveCoop.ActiveSeat + 1) + " land " + standLandId + " -> " + opts[chosen] + " (" + src + ")");
            return opts[chosen];
        }

        private static double ScoreBranchDirection(int firstStep, int fromLand, bool wantStar, BattlePlayerData self)
        {
            // Look up to 5 steps forward down this branch on the live 82016 LandManager graph.
            // Uses parallel List<int> instead of Queue<KeyValuePair<int,int>> to stay 100% IL2CPP AOT-safe.
            var lm = SimpleSingletonProvider<LandManager>.inst;
            if (lm == null) return 0.5;
            var visited = new List<int>(32) { fromLand, firstStep };
            var qNode = new List<int>(32) { firstStep };
            var qDepth = new List<int>(32) { 1 };
            int head = 0;
            double best = 0.1;
            while (head < qNode.Count)
            {
                int curNode = qNode[head];
                int curDepth = qDepth[head];
                head++;
                UnitLand ul = lm.GetLandById(curNode);
                if (ul == null) continue;
                double discount = 1.0 / (1.0 + 0.25 * (curDepth - 1));
                double val = 0.05;
                switch (ul.LandType)
                {
                    case LandType.FillingStation:
                    case LandType.Born:
                        val = wantStar ? 3.5 : 0.4;
                        break;
                    case LandType.Relic:
                        val = (self.Property.gold.Value >= 10 && !wantStar) ? 1.8 : 0.3;
                        break;
                    case LandType.Pveshop:
                        val = (!wantStar && self.Property.gold.Value >= 6) ? 1.2 : 0.3;
                        break;
                    case LandType.MoveAgain:
                    case LandType.DrawCard:
                    case LandType.RollGold:
                        val = 1.0;
                        break;
                    case LandType.Heal:
                        val = self.Property.HP.Value <= self.Property.maxHP * 0.55f ? 1.8 : 0.2;
                        break;
                    case LandType.BloodLoss:
                        val = self.Property.HP.Value <= 4 ? -2.0 : -0.6;
                        break;
                }
                if (val * discount > best) best = val * discount;
                if (curDepth < 5)
                {
                    var adjs = ul.AdjacencyLandIds;
                    for (int a = 0; a < adjs.Count; a++)
                    {
                        int adj = adjs[a];
                        if (!visited.Contains(adj))
                        {
                            visited.Add(adj);
                            qNode.Add(adj);
                            qDepth.Add(curDepth + 1);
                        }
                    }
                }
            }
            return best;
        }

        private int ChooseAction(string frameJson, double[] heuristicScores, bool[] legal, out double[] probs, out string source)
        {
            int k = heuristicScores.Length;
            source = "heuristic";
            double[] scores = (double[])heuristicScores.Clone();

            // Optional local ONNX sidecar inference (with clean fallback)
            if (_config != null && _config.UseOnnxSidecar && !string.IsNullOrEmpty(frameJson))
            {
                if (TryQueryOnnxSidecar(frameJson, k, out double[] onnxProbs))
                {
                    probs = onnxProbs;
                    source = "onnx_v2";
                    return PickWithEpsilon(probs, legal);
                }
            }

            // Softmax over legal heuristic scores
            probs = SoftmaxMasked(scores, legal, 1.0);
            return PickWithEpsilon(probs, legal);
        }

        private int PickWithEpsilon(double[] probs, bool[] legal)
        {
            int k = probs.Length;
            int best = -1;
            double bestP = -1.0;
            var legalIdx = new List<int>(k);
            for (int i = 0; i < k; i++)
            {
                if (!legal[i]) continue;
                legalIdx.Add(i);
                if (probs[i] > bestP)
                {
                    bestP = probs[i];
                    best = i;
                }
            }
            if (legalIdx.Count == 0) return 0;
            float eps = (_config != null && _config.AiDriverMode == 2) ? _config.AiEpsilon : 0f;
            if (eps > 0f && legalIdx.Count > 1 && _rng.NextDouble() < eps)
            {
                // Proportional exploration sample
                double r = _rng.NextDouble();
                double acc = 0.0;
                for (int i = 0; i < legalIdx.Count; i++)
                {
                    acc += probs[legalIdx[i]];
                    if (r <= acc) return legalIdx[i];
                }
                return legalIdx[_rng.Next(legalIdx.Count)];
            }
            return best >= 0 ? best : legalIdx[0];
        }

        private bool TryQueryOnnxSidecar(string frameJson, int k, out double[] probs)
        {
            probs = null;
            Socket sock = null;
            try
            {
                sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                var ar = sock.BeginConnect(_config.SidecarHost, _config.SidecarPort, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(80)) return false;
                sock.EndConnect(ar);
                sock.ReceiveTimeout = 140;
                sock.SendTimeout = 140;

                string envelope = "{\"cmd\":\"infer\",\"reqId\":1,\"frame\":" + frameJson + "}";
                byte[] body = Encoding.UTF8.GetBytes(envelope);
                byte[] header = new byte[4];
                header[0] = (byte)((body.Length >> 24) & 0xFF);
                header[1] = (byte)((body.Length >> 16) & 0xFF);
                header[2] = (byte)((body.Length >> 8) & 0xFF);
                header[3] = (byte)(body.Length & 0xFF);
                SendExact(sock, header, 4);
                SendExact(sock, body, body.Length);

                byte[] rHdr = new byte[4];
                if (!RecvExact(sock, rHdr, 4)) return false;
                int len = (rHdr[0] << 24) | (rHdr[1] << 16) | (rHdr[2] << 8) | rHdr[3];
                if (len <= 0 || len > 256 * 1024) return false;
                byte[] rBody = new byte[len];
                if (!RecvExact(sock, rBody, len)) return false;
                string line = Encoding.UTF8.GetString(rBody);
                return TryParseProbsArray(line, k, out probs);
            }
            catch
            {
                return false;
            }
            finally
            {
                if (sock != null) { try { sock.Close(); } catch { } }
            }
        }

        private static void SendExact(Socket s, byte[] buf, int count)
        {
            int sent = 0;
            while (sent < count)
            {
                int n = s.Send(buf, sent, count - sent, SocketFlags.None);
                if (n <= 0) throw new IOException("Socket closed during send");
                sent += n;
            }
        }

        private static bool RecvExact(Socket s, byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = s.Receive(buf, got, count - got, SocketFlags.None);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        private static bool TryParseProbsArray(string json, int k, out double[] probs)
        {
            probs = null;
            int idx = json.IndexOf("\"probs\":[", StringComparison.Ordinal);
            if (idx < 0) return false;
            int start = idx + 9;
            int end = json.IndexOf(']', start);
            if (end <= start) return false;
            string[] parts = json.Substring(start, end - start).Split(',');
            if (parts.Length < k) return false;
            var arr = new double[k];
            for (int i = 0; i < k; i++)
            {
                if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out arr[i]))
                    return false;
            }
            probs = arr;
            return true;
        }

        private void RecordIfEnabled(int round, string kind, string src, int chosen, double[] probs, string frameJson)
        {
            if (_config != null && _config.RecordEpisodes && _recorder != null)
            {
                _recorder.RecordStep(PveCoop.ActiveSeat, round, kind, src, chosen, probs, frameJson);
            }
        }

        private static string BuildMiniFrameJson(
            string kind, int round, BattlePlayerData self,
            string[] actionTypes, int[] itemIds, int[] costs, int[] qualities, bool[] legal,
            int oppHp, int oppAtk, int oppDef, bool oppCounter, bool canSkip, bool mosesZero, int atkDie)
        {
            int hid = self.player.Hero.HeroId;
            int hp = self.Property.HP.Value;
            int maxHp = Math.Max(1, self.Property.maxHP);
            int atk = self.Property.ATK.Value;
            int def = self.Property.DEF.Value;
            int gold = self.Property.gold.Value;
            int level = self.Property.level.Value;
            int nextStar = NextStarGold(level);
            int hand = self.cardContainer?._HandCards != null ? self.cardContainer._HandCards.Count : 0;
            int diff = PveManager.Current?.PveConfig != null ? PveManager.Current.PveConfig.DifficultyIndex : 0;

            int seat = PveCoop.ActiveSeat;
            string teamRole = seat < 2 ? "support" : "dps";
            var sb = new StringBuilder(1024);
            sb.Append("{\"schemaVersion\":2,\"kind\":\"").Append(kind)
              .Append("\",\"round\":").Append(round)
              .Append(",\"modeId\":10,\"arenaId\":82016,\"difficulty\":").Append(diff)
              .Append(",\"self\":{\"seatIndex\":").Append(seat)
              .Append(",\"teamRole\":\"").Append(teamRole)
              .Append("\",\"heroId\":").Append(hid)
              .Append(",\"hp\":").Append(hp).Append(",\"maxHp\":").Append(maxHp)
              .Append(",\"atk\":").Append(atk).Append(",\"def\":").Append(def)
              .Append(",\"gold\":").Append(gold).Append(",\"level\":").Append(level)
              .Append(",\"nextStarGold\":").Append(nextStar)
              .Append(",\"handCount\":").Append(hand)
              .Append(",\"isPveMode\":true,\"relics\":[");
            try
            {
                var chipIds = PveRelicLedger.Ids(self.player.Id);
                for (int ci = 0; ci < chipIds.Count; ci++)
                {
                    if (ci > 0) sb.Append(',');
                    sb.Append(chipIds[ci]);
                }
            }
            catch { }
            sb.Append("]}");
            if (kind.StartsWith("Fight", StringComparison.Ordinal))
            {
                sb.Append(",\"fight\":{\"isAttacker\":")
                  .Append(kind == "FightChallenge" ? "true" : "false")
                  .Append(",\"isMonster\":true,\"canCounter\":")
                  .Append(oppCounter ? "true" : "false")
                  .Append(",\"canSkip\":").Append(canSkip ? "true" : "false")
                  .Append(",\"mosesZeroMark\":").Append(mosesZero ? "true" : "false")
                  .Append(",\"oppHp\":").Append(oppHp)
                  .Append(",\"oppAtkMax\":").Append(oppAtk)
                  .Append(",\"oppDefMax\":").Append(oppDef)
                  .Append(",\"selfAtkMax\":").Append(atk)
                  .Append(",\"selfDefMin\":").Append(def)
                  .Append(",\"atkDie\":").Append(atkDie)
                  .Append(",\"dodgeAvail\":true}");
            }
            sb.Append(",\"actions\":[");
            for (int i = 0; i < actionTypes.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"i\":").Append(i)
                  .Append(",\"t\":\"").Append(actionTypes[i])
                  .Append("\",\"id\":").Append(itemIds[i])
                  .Append(",\"q\":").Append(qualities[i])
                  .Append(",\"c\":").Append(costs[i])
                  .Append(",\"en\":").Append(legal[i] ? "true" : "false")
                  .Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static void ComputeExactDefendDodge(int hp, int def, int oppAtk, int revealedAtkDie, bool mosesZero,
            out double defSurv, out double defExpDmg, out double ddgSurv, out double ddgExpDmg)
        {
            int aMin = mosesZero ? 0 : (revealedAtkDie >= 1 ? revealedAtkDie : 1);
            int aMax = mosesZero ? 0 : (revealedAtkDie >= 1 ? revealedAtkDie : 6);
            int total = 0, defAlive = 0, ddgAlive = 0;
            double defDmgSum = 0, ddgDmgSum = 0;
            for (int a = aMin; a <= aMax; a++)
            {
                int atkTot = oppAtk + a;
                for (int d = 1; d <= 6; d++)
                {
                    total++;
                    int dmgDef = Math.Max(1, atkTot - (def + d));
                    defDmgSum += dmgDef;
                    if (dmgDef < hp) defAlive++;

                    bool dodged = (d > a) || (d == 6);
                    int dmgDdg = dodged ? 0 : Math.Max(1, atkTot);
                    ddgDmgSum += dmgDdg;
                    if (dmgDdg < hp) ddgAlive++;
                }
            }
            defSurv = (double)defAlive / total;
            defExpDmg = defDmgSum / total;
            ddgSurv = (double)ddgAlive / total;
            ddgExpDmg = ddgDmgSum / total;
        }

        private static double[] SoftmaxMasked(double[] scores, bool[] legal, double temp)
        {
            int k = scores.Length;
            double maxV = double.NegativeInfinity;
            for (int i = 0; i < k; i++) if (legal[i] && scores[i] > maxV) maxV = scores[i];
            if (double.IsNegativeInfinity(maxV)) maxV = 0.0;
            var exps = new double[k];
            double sum = 0.0;
            for (int i = 0; i < k; i++)
            {
                if (!legal[i]) continue;
                exps[i] = Math.Exp((scores[i] - maxV) / Math.Max(0.1, temp));
                sum += exps[i];
            }
            if (sum <= 0.0) sum = 1.0;
            for (int i = 0; i < k; i++) exps[i] /= sum;
            return exps;
        }

        private static int NextStarGold(int star)
        {
            if (star <= 0) return 15;
            if (star == 1) return 20;
            if (star == 2) return 25;
            return 0;
        }

        private static T FindShownWindow<T>(UIManager manager) where T : BaseWindow
        {
            if (manager == null || PropUpWindowsField == null) return null;
            if (!(PropUpWindowsField.GetValue(manager) is IEnumerable enumerable)) return null;
            foreach (object obj in enumerable)
            {
                if (obj is T win && !win.isDisposed && win.isShowing && win.contentPane != null)
                    return win;
            }
            return null;
        }

        private static int ReadTupleInt(object tuple, string fieldName)
        {
            if (tuple == null) return 0;
            var t = tuple.GetType();
            var f = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public);
            if (f != null && f.GetValue(tuple) is int fv) return fv;
            var p = t.GetProperty(fieldName, BindingFlags.Instance | BindingFlags.Public);
            if (p != null && p.GetValue(tuple, null) is int pv) return pv;
            return 0;
        }
    }
}
