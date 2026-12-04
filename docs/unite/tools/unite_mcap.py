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
OP_CHUNK = 0x06
OP_DATA_END = 0x0F

R43_MIN_TICKS = 500
R43_MAX_DIFF_DEG = 5.0


def _enc_str(value: str) -> bytes:
    raw = value.encode("utf-8")
    return struct.pack("<I", len(raw)) + raw


def _make_record(opcode: int, payload: bytes) -> bytes:
    return struct.pack("<BQ", opcode, len(payload)) + payload


def encode_mcap(creature: str, brain: str, frames: list[dict[str, Any]]) -> bytes:
    """Encode UNITE telemetry frames into a valid MCAP v0 binary payload."""
    parts: list[bytes] = [MCAP_MAGIC]
    parts.append(_make_record(OP_HEADER, _enc_str("unite-v3") + _enc_str("PoPunkouterSoftware/unite-mcap")))

    schema_body = json.dumps(
        {
            "title": "UniteTelemetryFrame",
            "type": "object",
            "properties": {
                "creature": {"type": "string"},
                "brain": {"type": "string"},
                "time": {"type": "number"},
                "qpos": {"type": "array"},
                "peakTorqueRatio": {"type": "number"},
                "fell": {"type": "boolean"},
            },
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

    parts.append(_make_record(OP_DATA_END, struct.pack("<I", 0)))
    parts.append(_make_record(OP_FOOTER, b"\x00" * 20))
    parts.append(MCAP_MAGIC)
    return b"".join(parts)


def _read_records_into(buf: bytes, start_off: int, end_off: int, frames: list[dict[str, Any]]) -> None:
    off = start_off
    while off < end_off:
        if off + 9 > end_off:
            raise ValueError("Truncated MCAP record header.")
        opcode, length = struct.unpack_from("<BQ", buf, off)
        rec_start = off + 9
        rec_end = rec_start + length
        if rec_end > end_off:
            raise ValueError(f"Truncated MCAP record (opcode=0x{opcode:02x}, length={length}).")
        if opcode == OP_MESSAGE and length > 22:
            try:
                raw_json = buf[rec_start + 22 : rec_end].decode("utf-8")
                obj = json.loads(raw_json)
                if isinstance(obj, dict):
                    frames.append(obj)
            except (UnicodeDecodeError, json.JSONDecodeError):
                # Skip non-JSON channels (e.g. CDR/protobuf camera or auxiliary topics).
                pass
        elif opcode == OP_CHUNK:
            # Chunk: start_time(8) end_time(8) uncompressed_size(8) crc(4) compression(str) records(bytes)
            if length < 36:
                raise ValueError("Malformed MCAP Chunk record.")
            comp_len = struct.unpack_from("<I", buf, rec_start + 28)[0]
            comp_start = rec_start + 32
            comp_end = comp_start + comp_len
            if comp_end + 8 > rec_end:
                raise ValueError("Malformed MCAP Chunk compression header.")
            compression = buf[comp_start:comp_end].decode("utf-8", errors="replace").strip().lower()
            records_len = struct.unpack_from("<Q", buf, comp_end)[0]
            records_start = comp_end + 8
            records_end = records_start + records_len
            if records_end > rec_end:
                raise ValueError("Malformed MCAP Chunk records payload.")
            if compression in ("", "none"):
                _read_records_into(buf, records_start, records_end, frames)
            else:
                raise ValueError(
                    f"Compressed MCAP chunk ('{compression}') is not supported by zero-dep decoder; "
                    "decompress with `mcap decompress` first."
                )
        elif opcode == OP_FOOTER:
            break
        off = rec_end


def decode_mcap(data: bytes) -> list[dict[str, Any]]:
    """Decode JSON telemetry messages out of an MCAP v0 binary container."""
    if len(data) < 16 or not data.startswith(MCAP_MAGIC) or not data.endswith(MCAP_MAGIC):
        raise ValueError("Invalid MCAP v0 magic header or trailer.")
    frames: list[dict[str, Any]] = []
    _read_records_into(data, len(MCAP_MAGIC), len(data) - len(MCAP_MAGIC), frames)
    return frames


def _align_joint_slices(a: list[Any], b: list[Any]) -> tuple[list[float], list[float]]:
    """Align actuated joint arrays, stripping a 7-DoF MuJoCo freejoint only where present."""
    if len(a) == len(b):
        start = 7 if len(a) > 7 else 0
        return [float(x) for x in a[start:]], [float(x) for x in b[start:]]
    if len(a) == len(b) + 7:
        return [float(x) for x in a[7:]], [float(x) for x in b]
    if len(b) == len(a) + 7:
        return [float(x) for x in a], [float(x) for x in b[7:]]
    raise ValueError(f"Incompatible qpos lengths ({len(a)} vs {len(b)}); cannot align actuated joints.")


def _pair_frames(
    sim_frames: list[dict[str, Any]],
    real_frames: list[dict[str, Any]],
    max_time_skew_s: float = 0.05,
) -> list[tuple[dict[str, Any], dict[str, Any]]]:
    """Pair frames by nearest timestamp when both logs carry numeric `time`, else by index."""
    if not sim_frames or not real_frames:
        return []
    has_times = all("time" in f for f in sim_frames) and all("time" in f for f in real_frames)
    if not has_times:
        n = min(len(sim_frames), len(real_frames))
        return [(sim_frames[i], real_frames[i]) for i in range(n)]

    pairs: list[tuple[dict[str, Any], dict[str, Any]]] = []
    j = 0
    nr = len(real_frames)
    for sf in sim_frames:
        st = float(sf["time"])
        while j + 1 < nr and abs(float(real_frames[j + 1]["time"]) - st) <= abs(float(real_frames[j]["time"]) - st):
            j += 1
        if abs(float(real_frames[j]["time"]) - st) <= max_time_skew_s:
            pairs.append((sf, real_frames[j]))
    return pairs


def sim_real_diff_deg(
    sim_frames: list[dict[str, Any]],
    real_frames: list[dict[str, Any]],
    *,
    min_ticks: int = R43_MIN_TICKS,
    max_diff_deg: float = R43_MAX_DIFF_DEG,
) -> dict[str, Any]:
    """Compare actuated joint angles against the UNITE R43 `< 5 deg` & `>= min_ticks` hardware gate."""
    pairs = _pair_frames(sim_frames, real_frames)
    if not pairs:
        return {
            "steps": 0,
            "max_deg": None,
            "mean_deg": None,
            "min_ticks": min_ticks,
            "pass_r43": False,
            "reason": "no overlapping telemetry frames",
        }
    max_deg = 0.0
    sum_deg = 0.0
    count = 0
    for sf, rf in pairs:
        a = sf.get("qpos", [])
        b = rf.get("qpos", [])
        if not a or not b:
            continue
        ja, jb = _align_joint_slices(a, b)
        for va, vb in zip(ja, jb, strict=True):
            if not math.isfinite(va) or not math.isfinite(vb):
                return {
                    "steps": len(pairs),
                    "max_deg": None,
                    "mean_deg": None,
                    "min_ticks": min_ticks,
                    "pass_r43": False,
                    "reason": "non-finite qpos value encountered",
                }
            d = abs(va - vb) * (180.0 / math.pi)
            if d > max_deg:
                max_deg = d
            sum_deg += d
            count += 1

    if count == 0:
        return {
            "steps": len(pairs),
            "max_deg": None,
            "mean_deg": None,
            "min_ticks": min_ticks,
            "pass_r43": False,
            "reason": "no actuated joint angles compared",
        }

    mean_deg = sum_deg / count
    reasons: list[str] = []
    if len(pairs) < min_ticks:
        reasons.append(f"steps {len(pairs)} < min_ticks {min_ticks}")
    if max_deg >= max_diff_deg:
        reasons.append(f"max_deg {max_deg:.4f} >= {max_diff_deg}")
    return {
        "steps": len(pairs),
        "max_deg": round(max_deg, 4),
        "mean_deg": round(mean_deg, 4),
        "min_ticks": min_ticks,
        "pass_r43": len(reasons) == 0,
        "reason": "; ".join(reasons) if reasons else None,
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Inspect or diff UNITE MCAP v0 robotics flight recordings.")
    ap.add_argument("sim_mcap", type=Path)
    ap.add_argument("--real", type=Path, default=None, help="Optional physical Unitree R1 MCAP log to diff against")
    ap.add_argument("--min-ticks", type=int, default=R43_MIN_TICKS, help="R43 minimum overlapping ticks (default 500)")
    args = ap.parse_args(argv)
    sim_frames = decode_mcap(args.sim_mcap.read_bytes())
    if args.real is None:
        print(json.dumps({"frames": len(sim_frames), "first": sim_frames[0] if sim_frames else None}, indent=2))
        return 0
    real_frames = decode_mcap(args.real.read_bytes())
    diff = sim_real_diff_deg(sim_frames, real_frames, min_ticks=args.min_ticks)
    print(json.dumps(diff, indent=2))
    return 0 if diff["pass_r43"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
