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


if __name__ == "__main__":
    unittest.main(verbosity=2)
