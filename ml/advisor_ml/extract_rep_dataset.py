"""
Extractor for local Astral Party `.rep` protobuf replay archives and Phase 1
C# `decision_frames.jsonl` recordings -> canonical Phase 2 training episodes.

Strictly strips all player UIDs, nicknames, and room IDs before emission.
"""

from __future__ import annotations

import argparse
import json
import struct
import zlib
from pathlib import Path
from typing import Any

from .schema import DEFAULT_PRIORS_PATH, PriorCatalog


def load_phase1_recorded_frames(jsonl_path: Path) -> list[dict[str, Any]]:
    """
    Load local `decision_frames.jsonl` written by Phase 1 C# DecisionRecorder.
    Converts each frame (paired with `chosenIndex` if user logged outcome, or `topActionIndex`
    as distillation target) into canonical training records.
    """
    episodes: list[dict[str, Any]] = []
    if not jsonl_path.exists():
        return episodes

    for raw_line in jsonl_path.read_text(encoding="utf-8").splitlines():
        line = raw_line.strip()
        if not line:
            continue
        try:
            obj = json.loads(line)
        except json.JSONDecodeError:
            continue
        frame = obj.get("frame")
        if not isinstance(frame, dict):
            continue
        actions = frame.get("actions") or []
        if len(actions) < 2:
            continue
        target = obj.get("chosenIndex")
        if target is None:
            target = obj.get("topActionIndex")
        if not isinstance(target, int) or target < 0 or target >= len(actions):
            continue
        # Ensure zero PII keys exist even if externally produced
        clean_frame = {
            k: v
            for k, v in frame.items()
            if k not in ("roomId", "playerId", "uid", "nick", "playerName")
        }
        episodes.append({"frame": clean_frame, "target": target, "weight": 1.0})
    return episodes


def _decode_varint(buf: bytes, pos: int) -> tuple[int, int]:
    shift = 0
    val = 0
    while pos < len(buf):
        b = buf[pos]
        pos += 1
        val |= (b & 0x7F) << shift
        if not (b & 0x80):
            return val, pos
        shift += 7
    raise ValueError("Truncated varint")


def _iter_protobuf_fields(buf: bytes):
    """Minimal schema-free wire-format protobuf field iterator (works without .pb files)."""
    pos = 0
    n = len(buf)
    while pos < n:
        tag, pos = _decode_varint(buf, pos)
        field_num = tag >> 3
        wire_type = tag & 0x7
        if wire_type == 0:
            v, pos = _decode_varint(buf, pos)
            yield field_num, wire_type, v
        elif wire_type == 1:
            yield field_num, wire_type, buf[pos : pos + 8]
            pos += 8
        elif wire_type == 2:
            ln, pos = _decode_varint(buf, pos)
            yield field_num, wire_type, buf[pos : pos + ln]
            pos += ln
        elif wire_type == 5:
            yield field_num, wire_type, buf[pos : pos + 4]
            pos += 4
        else:
            break


def parse_rep_packet_stream(rep_bytes: bytes) -> list[tuple[int, bytes]]:
    """
    Parse Astral Party `.rep` binary stream (zlib/gzip or raw length-prefixed `[cmd:u16/u32, len:u32, payload]`).
    Returns list of (cmd_id, raw_payload_bytes).
    """
    data = rep_bytes
    if len(data) >= 2 and data[0] == 0x78 and data[1] in (0x01, 0x9C, 0xDA):
        data = zlib.decompress(data)
    elif len(data) >= 2 and data[0] == 0x1F and data[1] == 0x8B:
        data = zlib.decompress(data, 16 + zlib.MAX_WBITS)

    packets: list[tuple[int, bytes]] = []
    pos = 0
    n = len(data)
    # Try standard XingShu replay envelope: [uint32_le cmd][uint32_le length][payload]
    while pos + 8 <= n:
        cmd, length = struct.unpack_from("<II", data, pos)
        if 4000 <= cmd <= 9999 and 0 <= length <= n - (pos + 8):
            packets.append((cmd, data[pos + 8 : pos + 8 + length]))
            pos += 8 + length
        else:
            break
    return packets


def extract_chip_episodes_from_rep_packets(
    packets: list[tuple[int, bytes]],
    catalog: PriorCatalog,
    hero_id_hint: int = 122,
) -> list[dict[str, Any]]:
    """
    Match SelectRelicS2C (5212) offer packets with subsequent SelectRelicC2S (5211) choice packets
    to produce exact ground-truth `(offered_3_chips, chosen_chip)` episodes!
    """
    episodes: list[dict[str, Any]] = []
    pending_offers: list[int] | None = None
    owned_chips: list[int] = []
    est_round = 1

    for cmd, payload in packets:
        if cmd == 5212:  # SelectRelicS2C: repeated int32 relicIds (packed or unpacked)
            offered: list[int] = []
            for fnum, wtype, val in _iter_protobuf_fields(payload):
                if wtype == 0 and isinstance(val, int) and 50000 <= val <= 59999:
                    offered.append(val)
                elif wtype == 2 and isinstance(val, (bytes, bytearray)):
                    # Packed varints
                    p2 = 0
                    while p2 < len(val):
                        try:
                            v2, p2 = _decode_varint(val, p2)
                            if 50000 <= v2 <= 59999:
                                offered.append(v2)
                        except ValueError:
                            break
            if len(offered) >= 2:
                pending_offers = offered[:4]

        elif cmd == 5211 and pending_offers:  # SelectRelicC2S: chosen relicId
            chosen = 0
            for _, wtype, val in _iter_protobuf_fields(payload):
                if wtype == 0 and isinstance(val, int) and val in pending_offers:
                    chosen = val
                    break
            if chosen in pending_offers:
                target_idx = pending_offers.index(chosen)
                actions = []
                for idx, cid in enumerate(pending_offers):
                    cm = catalog.chips.get(cid, {})
                    actions.append(
                        {
                            "index": idx,
                            "type": "chip",
                            "itemId": cid,
                            "label": cm.get("name", f"筹码#{cid}"),
                            "quality": int(cm.get("quality") or 1),
                            "cost": 0,
                            "enabled": True,
                        }
                    )
                episodes.append(
                    {
                        "frame": {
                            "schemaVersion": 1,
                            "kind": "ChipSelect",
                            "modeId": 4,
                            "arenaId": 82016,
                            "difficulty": 3,
                            "round": est_round,
                            "self": {
                                "heroId": hero_id_hint,
                                "hp": 10,
                                "maxHp": 10,
                                "atk": 2,
                                "def": 2,
                                "gold": 10,
                                "rerollLeft": 1,
                                "handCount": 5,
                                "handLimit": 8,
                                "ownedChips": list(owned_chips),
                            },
                            "actions": actions,
                        },
                        "target": target_idx,
                        "weight": 1.5,
                    }
                )
                owned_chips.append(chosen)
                est_round += 2
            pending_offers = None

    return episodes


def main() -> int:
    parser = argparse.ArgumentParser(description="Extract anonymized Phase 2 episodes from .rep or decision_frames.jsonl.")
    parser.add_argument("--priors", type=Path, default=DEFAULT_PRIORS_PATH)
    parser.add_argument("--frames-jsonl", type=Path, default=None)
    parser.add_argument("--rep-dir", type=Path, default=None)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()

    catalog = PriorCatalog.load(args.priors)
    episodes: list[dict[str, Any]] = []

    if args.frames_jsonl:
        episodes.extend(load_phase1_recorded_frames(args.frames_jsonl))

    if args.rep_dir and args.rep_dir.exists():
        for rep_file in sorted(args.rep_dir.glob("*.rep")):
            pkts = parse_rep_packet_stream(rep_file.read_bytes())
            episodes.extend(extract_chip_episodes_from_rep_packets(pkts, catalog))

    args.out.parent.mkdir(parents=True, exist_ok=True)
    with args.out.open("w", encoding="utf-8") as fh:
        for ep in episodes:
            fh.write(json.dumps(ep, ensure_ascii=False) + "\n")
    print(f"[rep-extract] Wrote {len(episodes)} anonymized episodes -> {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
