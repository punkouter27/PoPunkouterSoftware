"""UNITE Foxglove MCAP v0 Robotics Flight-Recorder & Sim-to-Real Diff Tool (R43 Gate).

Pure-Python, zero-dependency MCAP v0 binary writer and reader compatible with Foxglove Studio and
`wwwroot/js/unite/unite-mcap.js`. Records MuJoCo evaluation episodes or physical Unitree R1 logs
and computes `sim_real_diff_deg` to verify the UNITE R43 `< 5.0 deg` hardware parity gate.
"""

from __future__ import annotations

import argparse
import json
import math
import struct
from pathlib import Path
from typing import Any

MCAP_MAGIC = b"\x89MCAP0\r\n"
OP_HEADER = 0x01
OP_FOOTER = 0x02
OP_SCHEMA = 0x03
OP_CHANNEL = 0x04
OP_MESSAGE = 0x05


def _enc_str(value: str) -> bytes:
    raw = value.encode("utf-8")
    return struct.pack("<I", len(raw)) + raw


def _make_record(opcode: int, payload: bytes) -> bytes:
    return struct.pack("<BQ", opcode, len(payload)) + payload


def encode_mcap(creature: str, brain: str, frames: list[dict[str, Any]]) -> bytes:
    """Encode UNITE telemetry frames into a valid MCAP v0 binary payload."""
    parts: list[bytes] = [MCAP_MAGIC]
    parts.append(_make_record(OP_HEADER, _enc_str("unite-v3") + _enc_str("PoPunkouterSoftware/unite_mcap")))

    schema_body = json.dumps(
        {
            "title": "UniteTelemetryFrame",
            "type": "object",
            "properties": {"time": {"type": "number"}, "qpos": {"type": "array"}},
        },
        separators=(",", ":"),
    ).encode("utf-8")
    schema_payload = (
        struct.pack("<H", 1)
        + _enc_str("unite.TelemetryFrame")
        + _enc_str("jsonschema")
        + struct.pack("<I", len(schema_body))
        + schema_body
    )
    parts.append(_make_record(OP_SCHEMA, schema_payload))

    channel_payload = (
        struct.pack("<HH", 1, 1) + _enc_str("/unite/state") + _enc_str("json") + struct.pack("<I", 0)
    )
    parts.append(_make_record(OP_CHANNEL, channel_payload))

    for seq, frame in enumerate(frames):
        t_ns = max(0, int(round(float(frame.get("time", 0.0)) * 1e9)))
        body = json.dumps(
            {
                "creature": creature,
                "brain": brain,
                "time": float(frame.get("time", 0.0)),
                "qpos": list(frame.get("qpos", [])),
                "peakTorqueRatio": float(frame.get("peakTorqueRatio", 0.0)),
                "fell": bool(frame.get("fell", False)),
            },
            separators=(",", ":"),
        ).encode("utf-8")
        msg_payload = struct.pack("<HIQQ", 1, seq, t_ns, t_ns) + body
        parts.append(_make_record(OP_MESSAGE, msg_payload))

    parts.append(_make_record(OP_FOOTER, b"\x00" * 20))
    parts.append(MCAP_MAGIC)
    return b"".join(parts)


def decode_mcap(data: bytes) -> list[dict[str, Any]]:
    """Decode JSON telemetry messages out of an MCAP v0 binary container."""
    if len(data) < 16 or not data.startswith(MCAP_MAGIC):
        raise ValueError("Invalid MCAP v0 magic header.")
    off = len(MCAP_MAGIC)
    limit = len(data) - len(MCAP_MAGIC)
    frames: list[dict[str, Any]] = []
    while off + 9 <= limit:
        opcode, length = struct.unpack_from("<BQ", data, off)
        start = off + 9
        end = start + length
        if end > len(data):
            break
        if opcode == OP_MESSAGE and length > 22:
            raw_json = data[start + 22 : end].decode("utf-8")
            frames.append(json.loads(raw_json))
        off = end
        if opcode == OP_FOOTER:
            break
    return frames


def sim_real_diff_deg(sim_frames: list[dict[str, Any]], real_frames: list[dict[str, Any]]) -> dict[str, Any]:
    """Compare actuated joint angles (skipping 7-DoF root freejoint) against the R43 < 5 deg threshold."""
    n = min(len(sim_frames), len(real_frames))
    if n == 0:
        return {"steps": 0, "max_deg": 0.0, "mean_deg": 0.0, "pass_r43": True}
    max_deg = 0.0
    sum_deg = 0.0
    count = 0
    for t in range(n):
        a = sim_frames[t].get("qpos", [])
        b = real_frames[t].get("qpos", [])
        start = 7 if len(a) > 7 and len(b) > 7 else 0
        for j in range(start, min(len(a), len(b))):
            d = abs(float(a[j]) - float(b[j])) * (180.0 / math.pi)
            if d > max_deg:
                max_deg = d
            sum_deg += d
            count += 1
    mean_deg = sum_deg / max(1, count)
    return {
        "steps": n,
        "max_deg": round(max_deg, 4),
        "mean_deg": round(mean_deg, 4),
        "pass_r43": max_deg < 5.0,
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Inspect or diff UNITE MCAP v0 robotics flight recordings.")
    ap.add_argument("sim_mcap", type=Path)
    ap.add_argument("--real", type=Path, default=None, help="Optional physical Unitree R1 MCAP log to diff against")
    args = ap.parse_args(argv)
    sim_frames = decode_mcap(args.sim_mcap.read_bytes())
    if args.real is None:
        print(json.dumps({"frames": len(sim_frames), "first": sim_frames[0] if sim_frames else None}, indent=2))
        return 0
    real_frames = decode_mcap(args.real.read_bytes())
    diff = sim_real_diff_deg(sim_frames, real_frames)
    print(json.dumps(diff, indent=2))
    return 0 if diff["pass_r43"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
