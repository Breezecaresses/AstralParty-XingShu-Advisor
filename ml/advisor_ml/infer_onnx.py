"""
Fast CPU ONNX Runtime inference engine + Astral Party UXGuard v2 post-processor.
Auto-detects both v1 (32-dim policy-only) and v2 (72-dim Actor-Critic with win_prob) ONNX models,
and supports zero-restart hot-reload when the ONNX file mtime updates.
"""

from __future__ import annotations

import threading
import time
from pathlib import Path
from typing import Any

import onnxruntime as ort

from .schema import (
    DEFAULT_PRIORS_PATH,
    MAX_ACTIONS,
    MAX_ACTIONS_V2,
    PriorCatalog,
    STATE_DIM_V2,
    encode_decision_frame,
    encode_decision_frame_v2,
)
from .ux_guard import apply_ux_guard


class OnnxAdvisorInference:
    def __init__(self, onnx_path: Path | str, priors_path: Path | str | None = None):
        self.onnx_path = Path(onnx_path)
        self.priors_path = Path(priors_path) if priors_path else DEFAULT_PRIORS_PATH
        self._lock = threading.RLock()
        self.catalog = PriorCatalog.load(self.priors_path)
        self.total_inferences = 0
        self.schema_version = 1
        self.has_value_head = False
        self._last_mtime = 0.0
        self._load_session()

    def _load_session(self) -> None:
        if not self.onnx_path.exists():
            raise FileNotFoundError(f"ONNX model not found: {self.onnx_path}")
        opts = ort.SessionOptions()
        opts.intra_op_num_threads = 1
        opts.inter_op_num_threads = 1
        sess = ort.InferenceSession(
            str(self.onnx_path),
            sess_options=opts,
            providers=["CPUExecutionProvider"],
        )
        state_shape = sess.get_inputs()[0].shape
        state_dim = int(state_shape[1]) if len(state_shape) >= 2 and isinstance(state_shape[1], int) else 32
        output_names = [o.name for o in sess.get_outputs()]
        self.session = sess
        self.schema_version = 2 if state_dim >= STATE_DIM_V2 else 1
        self.has_value_head = "win_prob" in output_names
        self._last_mtime = self.onnx_path.stat().st_mtime

    def reload(self, new_onnx_path: Path | str | None = None) -> dict[str, Any]:
        with self._lock:
            if new_onnx_path:
                self.onnx_path = Path(new_onnx_path)
            self._load_session()
            return {
                "ok": True,
                "model": self.onnx_path.name,
                "schemaVersion": self.schema_version,
                "hasValueHead": self.has_value_head,
            }

    def _maybe_hot_reload(self) -> None:
        try:
            if self.onnx_path.exists():
                mt = self.onnx_path.stat().st_mtime
                if mt > self._last_mtime + 0.05:
                    self._load_session()
        except OSError:
            pass

    def infer(self, frame: dict[str, Any]) -> dict[str, Any]:
        t0 = time.perf_counter()
        actions = frame.get("actions") or []
        if not actions:
            return {"ok": False, "error": "empty_actions"}

        with self._lock:
            self._maybe_hot_reload()
            if self.schema_version >= 2:
                max_k = min(len(actions), MAX_ACTIONS_V2)
                state, act_feats, act_mask = encode_decision_frame_v2(frame, self.catalog, max_actions=max_k)
                out_names = ["logits", "win_prob"] if self.has_value_head else ["logits"]
                outs = self.session.run(
                    out_names,
                    {"state_feat": state, "action_feats": act_feats, "action_mask": act_mask},
                )
                logits_arr = outs[0][0]
                win_prob = float(outs[1][0][0]) if self.has_value_head else None
                n = max_k
            else:
                state, act_feats, act_mask = encode_decision_frame(frame, self.catalog, max_actions=MAX_ACTIONS)
                logits_arr = self.session.run(
                    ["logits"],
                    {"state_feat": state, "action_feats": act_feats, "action_mask": act_mask},
                )[0][0]
                win_prob = None
                n = min(len(actions), MAX_ACTIONS)

        raw_logits = [float(logits_arr[i]) for i in range(n)]
        ranked, guard_hit, headline, summary = apply_ux_guard(frame, raw_logits)

        # Build slot-ordered probs array for XingShu.OfflinePve OfflineAiDriver
        probs_by_slot = [0.0] * len(actions)
        for item in ranked:
            idx = int(item["index"])
            if 0 <= idx < len(probs_by_slot):
                probs_by_slot[idx] = float(item["prob"])

        latency_ms = (time.perf_counter() - t0) * 1000.0
        self.total_inferences += 1

        engine_tag = f"phase2-onnx-v{self.schema_version}"
        if guard_hit:
            engine_tag += "+uxguard"

        reply: dict[str, Any] = {
            "ok": True,
            "engine": engine_tag,
            "schemaVersion": self.schema_version,
            "latencyMs": round(latency_ms, 3),
            "headline": headline,
            "summary": summary,
            "ranked": ranked,
            "probs": [round(p, 4) for p in probs_by_slot],
        }
        if win_prob is not None:
            reply["winProb"] = round(win_prob, 4)
        return reply
