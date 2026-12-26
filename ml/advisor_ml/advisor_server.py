"""
Local Phase 2 TCP Inference Sidecar for XingShu Advisor & XingShu Offline PVE (default 127.0.0.1:47820).

Wire protocol (matches plugin/src/Protocol/AdvisorTcpClient.cs & offline_pve/OfflineAiDriver.cs):
  - 4-byte big-endian unsigned uint32 payload length + UTF-8 JSON body
  - Supported `cmd`:
      "hello"  -> {"ok": true, "serverVersion": "0.2.0", "model": "...", "schemaVersion": 2}
      "infer"  -> {"ok": true, "reqId": ..., "engine": "...", "winProb": ..., "probs": [...], "ranked": [...]}
      "reload" -> {"ok": true, "model": "...", "schemaVersion": 2}
      "ping"   -> {"ok": true, "inferences": N}
"""

from __future__ import annotations

import argparse
import json
import socketserver
import struct
from pathlib import Path
from typing import Any

from .infer_onnx import OnnxAdvisorInference
from .schema import DEFAULT_PRIORS_PATH

MAX_PAYLOAD_BYTES = 256 * 1024
MODELS_DIR = Path(__file__).resolve().parent.parent / "data" / "models"
DEFAULT_MODEL_V2 = MODELS_DIR / "advisor_pointer_v2.onnx"
DEFAULT_MODEL_V1 = MODELS_DIR / "advisor_pointer_v1.onnx"
DEFAULT_MODEL_PATH = DEFAULT_MODEL_V2 if DEFAULT_MODEL_V2.exists() else DEFAULT_MODEL_V1


def _resolve_default_model() -> Path:
    return DEFAULT_MODEL_V2 if DEFAULT_MODEL_V2.exists() else DEFAULT_MODEL_V1


def _recv_exact(sock, count: int) -> bytes:
    buf = bytearray()
    while len(buf) < count:
        chunk = sock.recv(count - len(buf))
        if not chunk:
            raise EOFError("client disconnected")
        buf.extend(chunk)
    return bytes(buf)


def read_framed_json(sock) -> dict[str, Any]:
    hdr = _recv_exact(sock, 4)
    (length,) = struct.unpack(">I", hdr)
    if length <= 0 or length > MAX_PAYLOAD_BYTES:
        raise ValueError(f"Invalid frame length: {length}")
    body = _recv_exact(sock, length)
    return json.loads(body.decode("utf-8"))


def write_framed_json(sock, obj: dict[str, Any]) -> None:
    raw = json.dumps(obj, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    sock.sendall(struct.pack(">I", len(raw)) + raw)


class AdvisorTcpServer(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True

    def __init__(self, server_address: tuple[str, int], engine: OnnxAdvisorInference):
        self.engine = engine
        super().__init__(server_address, AdvisorRequestHandler)


class AdvisorRequestHandler(socketserver.BaseRequestHandler):
    def handle(self) -> None:
        self.request.settimeout(30.0)
        engine: OnnxAdvisorInference = self.server.engine  # type: ignore[attr-defined]
        while True:
            try:
                msg = read_framed_json(self.request)
            except (EOFError, TimeoutError, ConnectionResetError, OSError):
                break
            except Exception as exc:
                try:
                    write_framed_json(self.request, {"ok": False, "error": str(exc)})
                except Exception:
                    pass
                break

            cmd = str(msg.get("cmd") or "")
            if cmd == "hello":
                reply = {
                    "ok": True,
                    "serverVersion": "0.2.0",
                    "model": engine.onnx_path.name,
                    "schemaVersion": engine.schema_version,
                    "hasValueHead": engine.has_value_head,
                }
            elif cmd == "ping":
                reply = {"ok": True, "inferences": engine.total_inferences}
            elif cmd == "reload":
                new_path = msg.get("modelPath")
                try:
                    reply = engine.reload(new_path if isinstance(new_path, str) and new_path else None)
                except Exception as exc:
                    reply = {"ok": False, "error": str(exc)}
            elif cmd == "infer":
                frame = msg.get("frame")
                if isinstance(frame, dict):
                    reply = engine.infer(frame)
                    reply["reqId"] = msg.get("reqId", 0)
                else:
                    reply = {"ok": False, "error": "missing_frame"}
            else:
                reply = {"ok": False, "error": f"unknown_cmd:{cmd}"}

            try:
                write_framed_json(self.request, reply)
            except OSError:
                break


def main() -> int:
    parser = argparse.ArgumentParser(description="Run XingShu Advisor Phase 2 local ONNX TCP sidecar.")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=47820)
    parser.add_argument("--model", type=Path, default=None)
    parser.add_argument("--priors", type=Path, default=DEFAULT_PRIORS_PATH)
    args = parser.parse_args()

    model_path = args.model or _resolve_default_model()
    engine = OnnxAdvisorInference(model_path, args.priors)
    print(f"[sidecar] Loaded ONNX v{engine.schema_version} model: {model_path} (valueHead={engine.has_value_head})")
    print(f"[sidecar] Listening on {args.host}:{args.port} (127.0.0.1 local only)")
    with AdvisorTcpServer((args.host, args.port), engine) as srv:
        try:
            srv.serve_forever()
        except KeyboardInterrupt:
            print("\n[sidecar] Shutting down cleanly.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
