"""
Fast CPU ONNX Runtime inference engine + Astral Party UXGuard post-processor.
Designed for <2 ms single-frame inference inside `advisor_server.py`.
"""

from __future__ import annotations

import time
from pathlib import Path
from typing import Any

import onnxruntime as ort

from .schema import DEFAULT_PRIORS_PATH, MAX_ACTIONS, PriorCatalog, encode_decision_frame
from .ux_guard import apply_ux_guard


class OnnxAdvisorInference:
    def __init__(self, onnx_path: Path | str, priors_path: Path | str | None = None):
        self.onnx_path = Path(onnx_path)
        if not self.onnx_path.exists():
            raise FileNotFoundError(f"ONNX model not found: {self.onnx_path}")
        self.catalog = PriorCatalog.load(priors_path or DEFAULT_PRIORS_PATH)
        opts = ort.SessionOptions()
        opts.intra_op_num_threads = 1
        opts.inter_op_num_threads = 1
        self.session = ort.InferenceSession(
            str(self.onnx_path),
            sess_options=opts,
            providers=["CPUExecutionProvider"],
        )
        self.total_inferences = 0

    def infer(self, frame: dict[str, Any]) -> dict[str, Any]:
        t0 = time.perf_counter()
        actions = frame.get("actions") or []
        if not actions:
            return {"ok": False, "error": "empty_actions"}

        state, act_feats, act_mask = encode_decision_frame(frame, self.catalog, max_actions=MAX_ACTIONS)
        logits_arr = self.session.run(
            ["logits"],
            {
                "state_feat": state,
                "action_feats": act_feats,
                "action_mask": act_mask,
            },
        )[0][0]

        n = min(len(actions), MAX_ACTIONS)
        raw_logits = [float(logits_arr[i]) for i in range(n)]
        ranked, guard_hit, headline, summary = apply_ux_guard(frame, raw_logits)
        latency_ms = (time.perf_counter() - t0) * 1000.0
        self.total_inferences += 1

        return {
            "ok": True,
            "engine": "phase2-onnx+uxguard" if guard_hit else "phase2-onnx",
            "latencyMs": round(latency_ms, 3),
            "headline": headline,
            "summary": summary,
            "ranked": ranked,
        }
