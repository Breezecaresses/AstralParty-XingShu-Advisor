"""
End-to-end automated test suite for XingShu Advisor Phase 2 ML pipeline:
  1) Feature encoding & schema integrity
  2) Analytical gradient verification vs finite differences on EntityPointerNet
  3) Pure-Python ONNX IR v9 / Opset 17 binary export + onnxruntime numerical parity (<1e-4)
  4) .rep protobuf stream parser (SelectRelicS2C 5212 + SelectRelicC2S 5211) & Phase 1 JSONL loader
  5) UXGuard deterministic safety overrides (lethal defend, impossible die=6 dodge, unaffordable shop card)
  6) Live localhost TCP sidecar handshake (`hello`) + `infer` roundtrip matching AdvisorTcpClient.cs
"""

from __future__ import annotations

import json
import socket
import struct
import tempfile
import threading
import unittest
from pathlib import Path

import numpy as np
import onnxruntime as ort

from advisor_ml.advisor_server import AdvisorTcpServer, read_framed_json, write_framed_json
from advisor_ml.extract_rep_dataset import (
    extract_chip_episodes_from_rep_packets,
    load_phase1_recorded_frames,
    parse_rep_packet_stream,
)
from advisor_ml.extract_server_dataset import build_episodes_from_public_priors
from advisor_ml.infer_onnx import OnnxAdvisorInference
from advisor_ml.model import EntityPointerNet
from advisor_ml.schema import ACT_DIM, MAX_ACTIONS, STATE_DIM, PriorCatalog, encode_decision_frame
from advisor_ml.train import train_pointer_network
from advisor_ml.ux_guard import apply_ux_guard


def _enc_varint(v: int) -> bytes:
    out = bytearray()
    while True:
        b = v & 0x7F
        v >>= 7
        if v:
            out.append(b | 0x80)
        else:
            out.append(b)
            break
    return bytes(out)


class TestAdvisorMlPipeline(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.catalog = PriorCatalog.load()
        assert len(cls.catalog.heroes) >= 30, "catalog_priors.json must contain generated heroes"
        assert len(cls.catalog.chips) >= 90, "catalog_priors.json must contain generated chips"

    def test_01_schema_encoding_shapes_and_mask(self) -> None:
        frame = {
            "kind": "ChipSelect",
            "round": 3,
            "difficulty": 3,
            "self": {"heroId": 122, "hp": 9, "maxHp": 10, "atk": 3, "def": 2, "gold": 12, "ownedChips": [50028]},
            "actions": [
                {"index": 0, "type": "chip", "itemId": 50066, "label": "探天卫星", "quality": 3, "enabled": True},
                {"index": 1, "type": "chip", "itemId": 50004, "label": "速度轮滑-初级", "quality": 1, "enabled": True},
                {"index": 2, "type": "chip", "itemId": 50018, "label": "摩托头盔-一般", "quality": 1, "enabled": False},
            ],
        }
        s, a, m = encode_decision_frame(frame, self.catalog)
        self.assertEqual(s.shape, (1, STATE_DIM))
        self.assertEqual(a.shape, (1, MAX_ACTIONS, ACT_DIM))
        self.assertEqual(m.shape, (1, MAX_ACTIONS))
        self.assertEqual(m[0, 0], 1.0)
        self.assertEqual(m[0, 1], 1.0)
        self.assertEqual(m[0, 2], 0.0)
        self.assertEqual(m[0, 3], 0.0)

    def test_02_analytical_gradients_match_finite_difference(self) -> None:
        rng = np.random.default_rng(7)
        net = EntityPointerNet(state_dim=STATE_DIM, act_dim=ACT_DIM, d_model=12, seed=7)
        s = rng.standard_normal((4, STATE_DIM)).astype(np.float32) * 0.5
        a = rng.standard_normal((4, 5, ACT_DIM)).astype(np.float32) * 0.5
        m = np.array([[1, 1, 1, 0, 0]] * 4, dtype=np.float32)
        y = np.array([0, 2, 1, 0], dtype=np.int64)

        _, grads, _ = net.loss_and_grads(s, a, m, y)
        eps = 1e-3
        for pname in ("W_s", "W_a", "W_q", "W_k", "W_v", "W_o", "W_pq", "W_pk", "W_val"):
            param = net.params[pname]
            flat_idx = 0
            orig = param.flat[flat_idx]
            param.flat[flat_idx] = orig + eps
            l_plus, _, _ = net.loss_and_grads(s, a, m, y)
            param.flat[flat_idx] = orig - eps
            l_minus, _, _ = net.loss_and_grads(s, a, m, y)
            param.flat[flat_idx] = orig
            fd = (l_plus - l_minus) / (2.0 * eps)
            ana = float(grads[pname].flat[flat_idx])
            self.assertLess(abs(fd - ana), 3e-3, f"Grad mismatch on {pname}: fd={fd} vs ana={ana}")

    def test_03_rep_stream_and_phase1_jsonl_extractors(self) -> None:
        # Synthetic .rep binary stream: SelectRelicS2C (5212) offering [50004, 50066, 50018], then SelectRelicC2S (5211) choosing 50066
        offer_pb = b"".join(_enc_varint((1 << 3) | 0) + _enc_varint(cid) for cid in (50004, 50066, 50018))
        choose_pb = _enc_varint((1 << 3) | 0) + _enc_varint(50066)
        raw = struct.pack("<II", 5212, len(offer_pb)) + offer_pb + struct.pack("<II", 5211, len(choose_pb)) + choose_pb

        pkts = parse_rep_packet_stream(raw)
        self.assertEqual(len(pkts), 2)
        eps = extract_chip_episodes_from_rep_packets(pkts, self.catalog, hero_id_hint=122)
        self.assertEqual(len(eps), 1)
        self.assertEqual(eps[0]["target"], 1)  # 50066 is index 1

        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "decision_frames.jsonl"
            p.write_text(
                json.dumps({"frame": eps[0]["frame"], "topActionIndex": 1, "engine": "phase1-rules"}) + "\n",
                encoding="utf-8",
            )
            loaded = load_phase1_recorded_frames(p)
            self.assertEqual(len(loaded), 1)
            self.assertEqual(loaded[0]["target"], 1)

    def test_04_ux_guard_combat_and_shop_overrides(self) -> None:
        # Lethal defend: neural wrongly gives Defend=+5.0, Dodge=-2.0 -> UXGuard MUST flip to Dodge!
        lethal_frame = {
            "kind": "FightDefendDodge",
            "self": {"hp": 3, "maxHp": 10},
            "fight": {
                "dodgeAvail": True,
                "oppAtkMin": 14,
                "oppAtkMax": 14,
                "revealedDie": 2,
                "selfDefMin": 0,
                "selfDefMax": 0,
                "bonusDmg": 0,
            },
            "actions": [
                {"index": 0, "type": "defend", "label": "防御", "enabled": True},
                {"index": 1, "type": "dodge", "label": "闪避", "enabled": True},
            ],
        }
        ranked, guard_hit, _, _ = apply_ux_guard(lethal_frame, [5.0, -2.0])
        self.assertTrue(guard_hit)
        self.assertEqual(ranked[0]["type"], "dodge")

        # Unaffordable shop card gets masked to -1e4
        shop_frame = {
            "kind": "ShopBuy",
            "self": {"gold": 3, "handCount": 4, "handLimit": 8},
            "actions": [
                {"index": 0, "type": "buy_card", "itemId": 10001, "label": "昂贵卡", "cost": 10, "enabled": True},
                {"index": 1, "type": "skip_shop", "itemId": 0, "label": "留钱离开", "cost": 0, "enabled": True},
            ],
        }
        ranked_s, guard_s, _, _ = apply_ux_guard(shop_frame, [9.0, -1.0])
        self.assertTrue(guard_s)
        self.assertEqual(ranked_s[0]["type"], "skip_shop")

    def test_05_train_export_onnx_and_live_tcp_sidecar(self) -> None:
        episodes = build_episodes_from_public_priors(self.catalog, num_episodes=800, seed=123)
        with tempfile.TemporaryDirectory() as td:
            onnx_path = Path(td) / "test_pointer.onnx"
            net, metrics = train_pointer_network(
                episodes=episodes,
                catalog=self.catalog,
                d_model=24,
                epochs=8,
                batch_size=128,
                lr=5e-3,
                seed=123,
                out_onnx=onnx_path,
            )
            self.assertTrue(onnx_path.exists())
            self.assertGreater(metrics["valTop1"], 0.65)
            self.assertLess(metrics["onnxParityMaxDiff"], 1e-4)

            # Boot live TCP sidecar on ephemeral port 0 and verify wire protocol handshake + infer!
            engine = OnnxAdvisorInference(onnx_path)
            srv = AdvisorTcpServer(("127.0.0.1", 0), engine)
            port = srv.server_address[1]
            t = threading.Thread(target=srv.serve_forever, daemon=True)
            t.start()
            try:
                with socket.create_connection(("127.0.0.1", port), timeout=3.0) as cli:
                    write_framed_json(cli, {"cmd": "hello", "pluginVersion": "0.1.0", "schemaVersion": 1})
                    hello_ack = read_framed_json(cli)
                    self.assertTrue(hello_ack["ok"])

                    test_frame = {
                        "schemaVersion": 1,
                        "kind": "ChipSelect",
                        "round": 3,
                        "difficulty": 3,
                        "self": {"heroId": 122, "hp": 10, "maxHp": 10, "atk": 2, "def": 2, "gold": 12, "ownedChips": [50028]},
                        "actions": [
                            {"index": 0, "type": "chip", "itemId": 50004, "label": "速度轮滑-初级", "quality": 1, "enabled": True},
                            {"index": 1, "type": "chip", "itemId": 50066, "label": "探天卫星", "quality": 3, "enabled": True},
                            {"index": 2, "type": "chip", "itemId": 50018, "label": "摩托头盔-一般", "quality": 1, "enabled": True},
                        ],
                    }
                    write_framed_json(cli, {"cmd": "infer", "reqId": 9, "frame": test_frame})
                    resp = read_framed_json(cli)
                    self.assertTrue(resp["ok"])
                    self.assertEqual(resp["reqId"], 9)
                    self.assertEqual(resp["ranked"][0]["itemId"], 50066)
                    self.assertGreater(resp["ranked"][0]["prob"], 0.45)
            finally:
                srv.shutdown()
                srv.server_close()

    def test_06_map82016_rules_zigzag_and_schema_v2(self) -> None:
        from advisor_ml.schema import ACT_DIM_V2, MAX_ACTIONS_V2, STATE_DIM_V2, encode_decision_frame_v2
        from advisor_ml.sim_82016 import Map82016Rules

        rules = Map82016Rules.load()
        self.assertEqual(len(rules.nodes), 42)
        self.assertEqual(rules.cards[10001]["params"], [1, 3])
        self.assertIn(50092, rules.relic_pool)
        self.assertNotIn(50097, rules.relic_pool)

        # Verify v2 distinguishes defend vs dodge cleanly (fixing v1 identical-bit bug!)
        frame = {
            "schemaVersion": 2,
            "kind": "FightDefendDodge",
            "round": 4,
            "difficulty": 3,
            "self": {"heroId": 125, "hp": 8, "maxHp": 11, "atk": 4, "def": 1, "gold": 16, "level": 1, "nextStarGold": 20, "mosesPassiveStacks": 2},
            "fight": {"isAttacker": False, "isMonster": True, "dodgeAvail": True, "mosesZeroMark": True, "oppHp": 20, "oppAtkMax": 6, "selfDefMin": 1, "revealedDie": 0},
            "actions": [
                {"index": 0, "type": "defend", "label": "防御", "enabled": True},
                {"index": 1, "type": "dodge", "label": "闪避", "enabled": True},
            ],
        }
        s, a, m = encode_decision_frame_v2(frame, self.catalog, max_actions=MAX_ACTIONS_V2)
        self.assertEqual(s.shape, (1, STATE_DIM_V2))
        self.assertEqual(a.shape, (1, MAX_ACTIONS_V2, ACT_DIM_V2))
        self.assertEqual(m.shape, (1, MAX_ACTIONS_V2))
        self.assertGreater(float(np.sum(np.abs(a[0, 0] - a[0, 1]))), 1.5, "defend and dodge must have distinct v2 features")

    def test_07_actor_critic_v2_finite_diff_gradients_all_modes(self) -> None:
        from advisor_ml.model import EntityPointerActorCriticV2
        from advisor_ml.schema import ACT_DIM_V2, STATE_DIM_V2

        rng = np.random.default_rng(19)
        net = EntityPointerActorCriticV2(state_dim=STATE_DIM_V2, act_dim=ACT_DIM_V2, d_model=12, v_hid=8, seed=19)
        s = rng.standard_normal((4, STATE_DIM_V2)).astype(np.float32) * 0.4
        a = rng.standard_normal((4, 5, ACT_DIM_V2)).astype(np.float32) * 0.4
        m = np.array([[1, 1, 1, 0, 0], [1, 1, 1, 1, 0], [1, 1, 0, 0, 0], [1, 1, 1, 1, 1]], dtype=np.float32)
        chosen = np.array([1, 2, 0, 3], dtype=np.int64)
        bc_t = np.array([0, 2, 1, 3], dtype=np.int64)
        adv = np.array([0.8, -0.6, 0.4, -0.3], dtype=np.float32)
        old_lp = np.array([-1.1, -1.4, -0.7, -1.6], dtype=np.float32)
        y_win = np.array([1.0, 0.0, 1.0, 0.0], dtype=np.float32)
        y_ret = np.array([0.85, 0.15, 0.70, 0.25], dtype=np.float32)

        for mode in ("bc", "ppo", "awr"):
            _, grads = net.rl_loss_and_grads(
                s, a, m, chosen, advantages=adv, old_log_probs=old_lp,
                bc_targets=bc_t, target_win=y_win, target_return=y_ret,
                mode=mode, bc_coef=0.2, v_coef=0.5, ent_coef=0.02,
            )
            eps = 1e-3
            for pname in ("W_s", "W_a", "W_q", "W_o", "W_pq", "W_pk", "W_val", "W_v1", "W_v2"):
                param = net.params[pname]
                orig = param.flat[0]
                param.flat[0] = orig + eps
                lp, _ = net.rl_loss_and_grads(
                    s, a, m, chosen, advantages=adv, old_log_probs=old_lp,
                    bc_targets=bc_t, target_win=y_win, target_return=y_ret,
                    mode=mode, bc_coef=0.2, v_coef=0.5, ent_coef=0.02,
                )
                param.flat[0] = orig - eps
                lm, _ = net.rl_loss_and_grads(
                    s, a, m, chosen, advantages=adv, old_log_probs=old_lp,
                    bc_targets=bc_t, target_win=y_win, target_return=y_ret,
                    mode=mode, bc_coef=0.2, v_coef=0.5, ent_coef=0.02,
                )
                param.flat[0] = orig
                fd = (lp["total_loss"] - lm["total_loss"]) / (2.0 * eps)
                ana = float(grads[pname].flat[0])
                self.assertLess(abs(fd - ana), 4e-3, f"[{mode}] grad mismatch on {pname}: fd={fd} vs ana={ana}")

    def test_08_onnx_v2_dynamic_k_export_and_sidecar_winprob_reload(self) -> None:
        from advisor_ml.model import EntityPointerActorCriticV2
        from advisor_ml.schema import ACT_DIM_V2, STATE_DIM_V2

        net = EntityPointerActorCriticV2(d_model=24, v_hid=16, seed=99)
        with tempfile.TemporaryDirectory() as td:
            onnx_path = Path(td) / "test_v2.onnx"
            net.export_onnx(onnx_path)
            self.assertLess(onnx_path.stat().st_size, 200_000)

            sess = ort.InferenceSession(str(onnx_path), providers=["CPUExecutionProvider"])
            rng = np.random.default_rng(5)
            for k in (2, 5, 16):
                s = rng.standard_normal((2, STATE_DIM_V2)).astype(np.float32)
                a = rng.standard_normal((2, k, ACT_DIM_V2)).astype(np.float32)
                m = np.ones((2, k), dtype=np.float32)
                np_l, np_w = net.forward(s, a, m)
                ort_l, ort_w = sess.run(["logits", "win_prob"], {"state_feat": s, "action_feats": a, "action_mask": m})
                self.assertLess(float(np.max(np.abs(np_l - ort_l))), 1e-4)
                self.assertLess(float(np.max(np.abs(np_w - ort_w))), 1e-5)

            # Verify live v2 TCP sidecar returns winProb, probs, and supports reload
            engine = OnnxAdvisorInference(onnx_path)
            self.assertEqual(engine.schema_version, 2)
            self.assertTrue(engine.has_value_head)
            srv = AdvisorTcpServer(("127.0.0.1", 0), engine)
            port = srv.server_address[1]
            t = threading.Thread(target=srv.serve_forever, daemon=True)
            t.start()
            try:
                with socket.create_connection(("127.0.0.1", port), timeout=3.0) as cli:
                    write_framed_json(cli, {"cmd": "hello"})
                    h = read_framed_json(cli)
                    self.assertEqual(h["schemaVersion"], 2)

                    frame = {
                        "schemaVersion": 2,
                        "kind": "FillingStation",
                        "round": 4,
                        "self": {"heroId": 125, "hp": 10, "maxHp": 11, "gold": 18, "level": 0, "nextStarGold": 15},
                        "actions": [
                            {"index": 0, "type": "stop_upgrade", "label": "停留升星", "enabled": True},
                            {"index": 1, "type": "continue_move", "label": "继续前进", "enabled": True},
                        ],
                    }
                    write_framed_json(cli, {"cmd": "infer", "reqId": 77, "frame": frame})
                    r = read_framed_json(cli)
                    self.assertTrue(r["ok"])
                    self.assertIn("winProb", r)
                    self.assertGreaterEqual(r["winProb"], 0.0)
                    self.assertLessEqual(r["winProb"], 1.0)
                    self.assertEqual(len(r["probs"]), 2)
                    # UXGuard locks stop_upgrade when gold>=nextStarGold!
                    self.assertEqual(r["ranked"][0]["type"], "stop_upgrade")

                    write_framed_json(cli, {"cmd": "reload"})
                    rl = read_framed_json(cli)
                    self.assertTrue(rl["ok"])
            finally:
                srv.shutdown()
                srv.server_close()

    def test_09_sim82016_headless_rollout_and_episode_jsonl_roundtrip(self) -> None:
        from advisor_ml.episodes import build_training_tensors, load_episodes_jsonl, save_episodes_jsonl
        from advisor_ml.sim_82016 import Map82016Rules, Phase1HeuristicPolicy, RandomLegalPolicy, Sim82016

        rules = Map82016Rules.load()
        sim = Sim82016(rules, self.catalog)
        expert = Phase1HeuristicPolicy(self.catalog)
        rand_p = RandomLegalPolicy()

        ep_d0 = sim.run_episode(expert, difficulty=0, seed=101, explore=False, record_steps=True, expert_labeler=expert)
        ep_d3 = sim.run_episode(rand_p, difficulty=3, seed=202, explore=False, record_steps=True, expert_labeler=expert)
        self.assertGreater(len(ep_d0["steps"]), 20)
        self.assertGreater(len(ep_d3["steps"]), 20)
        kinds_seen = {st["kind"] for st in ep_d0["steps"] + ep_d3["steps"]}
        self.assertTrue({"ChipSelect", "FightChallenge", "FightDefendDodge", "ForkRoute"}.issubset(kinds_seen))

        with tempfile.TemporaryDirectory() as td:
            for fname in ("ep.jsonl", "ep.jsonl.gz"):
                p = Path(td) / fname
                save_episodes_jsonl([ep_d0, ep_d3], p)
                loaded = load_episodes_jsonl(p)
                self.assertEqual(len(loaded), 2)
            batch = build_training_tensors(loaded, self.catalog)
            self.assertGreater(batch["state"].shape[0], 30)
            self.assertTrue(np.all(np.isfinite(batch["advantages"])))

    def test_10_role_aware_2sup_2dps_schema_and_stability_uxguard(self) -> None:
        from advisor_ml.schema import (
            ACT_DIM_V2,
            FLAG_TARGET_CAN_COUNTER,
            STATE_DIM_V2,
            encode_decision_frame_v2,
            resolve_team_role,
        )

        # 1) Role resolution & 80/58 MonsterPursuit / Heal encoding
        self.assertEqual(resolve_team_role({"seatIndex": 0, "heroId": 125}), "support")
        self.assertEqual(resolve_team_role({"seatIndex": 1, "heroId": 120}), "support")
        self.assertEqual(resolve_team_role({"seatIndex": 2, "heroId": 114}), "dps")
        self.assertEqual(resolve_team_role({"seatIndex": 3, "heroId": 107}), "dps")

        fork_frame = {
            "schemaVersion": 2,
            "kind": "ForkRoute",
            "round": 10,
            "difficulty": 3,
            "self": {"seatIndex": 2, "teamRole": "dps", "heroId": 125, "hp": 11, "maxHp": 13, "atk": 7, "def": 3, "gold": 10, "level": 3},
            "pve": {"progress": 10, "progressLimit": 17, "bossRevealed": True, "bossHpRatio": 0.45, "selfBossDist": 9},
            "actions": [
                {"index": 0, "type": "fork_landing", "itemId": 3, "a2": 21, "a3": 0, "f3": 5.0, "label": "突击门", "enabled": True},
                {"index": 1, "type": "fork_landing", "itemId": 2, "a2": 20, "a3": 0, "f3": 1.0, "label": "医疗格", "enabled": True},
            ],
        }
        s, a, m = encode_decision_frame_v2(fork_frame, self.catalog, max_actions=2)
        self.assertEqual(s.shape, (1, STATE_DIM_V2))
        self.assertEqual(a.shape, (1, 2, ACT_DIM_V2))
        self.assertEqual(s[0, 72], 0.0)  # is_support
        self.assertEqual(s[0, 73], 1.0)  # is_dps
        self.assertGreater(a[0, 0, 53], 0.8)  # MonsterPursuit portal -> boss_intercept

        # 2) Support anti-suicide FightChallenge lock
        sup_ch = {
            "kind": "FightChallenge",
            "round": 9,
            "self": {"seatIndex": 0, "teamRole": "support", "heroId": 114, "hp": 5, "maxHp": 12, "atk": 3, "def": 1},
            "pve": {"progress": 9, "progressLimit": 17, "bossRevealed": True, "bossHpRatio": 0.8},
            "fight": {"isAttacker": True, "canCounter": True, "canSkip": True, "isBossTarget": True, "oppHp": 180, "oppAtkMin": 8, "oppAtkMax": 8, "oppDefMin": 4, "oppDefMax": 4, "selfAtkMin": 3, "selfAtkMax": 3, "selfDefMin": 1, "selfDefMax": 1},
            "actions": [
                {"index": 0, "type": "challenge", "itemId": 1067, "label": "攻击!", "enabled": True},
                {"index": 1, "type": "skip_challenge", "itemId": 0, "label": "放过", "enabled": True},
            ],
        }
        r_sup, g_sup, _, _ = apply_ux_guard(sup_ch, [5.0, -2.0])
        self.assertTrue(g_sup)
        self.assertEqual(r_sup[0]["type"], "skip_challenge")

        # 3) MonsterPursuit: injured Support NEVER skips a risk-free 0-counter teapot (1023)
        pursuit_f = {
            "kind": "TargetSelect",
            "round": 10,
            "self": {"seatIndex": 0, "teamRole": "support", "heroId": 126, "hp": 5, "maxHp": 13, "atk": 3, "def": 1},
            "pve": {"progress": 10, "progressLimit": 17, "bossRevealed": True, "bossHpRatio": 0.6},
            "actions": [
                {"index": 0, "type": "target_monster", "itemId": 1067, "a3": FLAG_TARGET_CAN_COUNTER | 8, "label": "突击·典狱长", "enabled": True},
                {"index": 1, "type": "target_monster", "itemId": 1023, "a3": 4, "label": "突击·魔法茶壶", "enabled": True},
                {"index": 2, "type": "skip_challenge", "itemId": 0, "label": "退出突击门", "enabled": True},
            ],
        }
        r_p, _, _, _ = apply_ux_guard(pursuit_f, [0.5, 0.5, 0.5])
        self.assertEqual(r_p[0]["itemId"], 1023)

        # 4) FillingStation final-turn Boss kill override skips star-up stop
        late_fill = {
            "kind": "FillingStation",
            "round": 16,
            "self": {"seatIndex": 2, "teamRole": "dps", "heroId": 125, "hp": 11, "maxHp": 13, "gold": 25, "level": 2, "nextStarGold": 25},
            "pve": {"progress": 16, "progressLimit": 17, "bossRevealed": True, "bossHpRatio": 0.15, "selfBossDist": 3},
            "actions": [
                {"index": 0, "type": "stop_upgrade", "label": "停留升星", "enabled": True},
                {"index": 1, "type": "continue_move", "label": "继续前进", "enabled": True},
            ],
        }
        r_f, g_f, _, _ = apply_ux_guard(late_fill, [5.0, -1.0])
        self.assertTrue(g_f)
        self.assertEqual(r_f[0]["type"], "continue_move")

        # 5) Moses dual-100%-survival dodge preference for passive ATK stacking
        moses_dd = {
            "kind": "FightDefendDodge",
            "round": 3,
            "self": {"seatIndex": 2, "teamRole": "dps", "heroId": 125, "hp": 11, "maxHp": 11, "def": 2, "mosesPassiveStacks": 0},
            "fight": {"dodgeAvail": True, "mosesZeroMark": False, "oppAtkMin": 3, "oppAtkMax": 3, "revealedDie": 1, "selfDefMin": 2, "selfDefMax": 2},
            "actions": [
                {"index": 0, "type": "defend", "label": "防御", "enabled": True},
                {"index": 1, "type": "dodge", "label": "闪避", "enabled": True},
            ],
        }
        r_m, _, _, _ = apply_ux_guard(moses_dd, [2.0, 0.0])
        self.assertEqual(r_m[0]["type"], "dodge")


if __name__ == "__main__":
    unittest.main(verbosity=2)
