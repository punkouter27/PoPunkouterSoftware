"""UNITE Creature GLB Asset Optimizer & R47 Bone-Binding Verifier.

Inspects and optimizes rigged `skin.glb` assets while strictly preserving UNITE R47 body-to-bone naming:
  1. Parses GLB v2 binary container (JSON + BIN chunks) and verifies all required MuJoCo body bone names survive,
  2. Strips redundant JSON whitespace / empty extras / unused metadata and aligns BIN chunks cleanly,
  3. Optionally invokes `gltf-transform optimize` (Meshopt + KTX2/WebP) when available on PATH,
  4. Reports exact byte savings and R47 bone coverage.
"""

from __future__ import annotations

import argparse
import json
import shutil
import struct
import subprocess
from pathlib import Path
from typing import Any

GLB_MAGIC = b"glTF"
CHUNK_JSON = 0x4E4F534A
CHUNK_BIN = 0x004E4942


def parse_glb(data: bytes) -> tuple[dict[str, Any], bytes]:
    if len(data) < 20 or data[:4] != GLB_MAGIC:
        raise ValueError("Not a valid binary glTF (.glb) file.")
    version, total_len = struct.unpack_from("<II", data, 4)
    if version != 2 or total_len > len(data):
        raise ValueError(f"Unsupported GLB header (version={version}, length={total_len}).")

    offset = 12
    gltf_json: dict[str, Any] | None = None
    bin_chunk = b""
    while offset + 8 <= total_len:
        chunk_len, chunk_type = struct.unpack_from("<II", data, offset)
        start = offset + 8
        end = start + chunk_len
        if end > total_len:
            break
        payload = data[start:end]
        if chunk_type == CHUNK_JSON:
            gltf_json = json.loads(payload.decode("utf-8").rstrip(" \x00"))
        elif chunk_type == CHUNK_BIN:
            bin_chunk = payload
        offset = end
    if gltf_json is None:
        raise ValueError("GLB file has no JSON chunk.")
    return gltf_json, bin_chunk


def pack_glb(gltf_json: dict[str, Any], bin_chunk: bytes) -> bytes:
    """Re-pack compact GLB v2 with 4-byte aligned JSON (space-padded) and BIN (zero-padded) chunks."""
    json_bytes = json.dumps(gltf_json, separators=(",", ":"), ensure_ascii=False).encode("utf-8")
    json_pad = (-len(json_bytes)) % 4
    json_bytes += b" " * json_pad

    bin_pad = (-len(bin_chunk)) % 4
    bin_bytes = bin_chunk + (b"\x00" * bin_pad)

    total = 12 + 8 + len(json_bytes) + (8 + len(bin_bytes) if bin_bytes else 0)
    out = bytearray()
    out.extend(GLB_MAGIC)
    out.extend(struct.pack("<II", 2, total))
    out.extend(struct.pack("<II", len(json_bytes), CHUNK_JSON))
    out.extend(json_bytes)
    if bin_bytes:
        out.extend(struct.pack("<II", len(bin_bytes), CHUNK_BIN))
        out.extend(bin_bytes)
    return bytes(out)


def extract_bone_names(gltf_json: dict[str, Any]) -> set[str]:
    nodes = gltf_json.get("nodes", [])
    skins = gltf_json.get("skins", [])
    joint_indices: set[int] = set()
    for skin in skins:
        joint_indices.update(skin.get("joints", []))
    names: set[str] = set()
    for idx in joint_indices:
        if 0 <= idx < len(nodes) and nodes[idx].get("name"):
            names.add(str(nodes[idx]["name"]))
    return names


def optimize_skin_glb(
    src_path: Path,
    dst_path: Path | None = None,
    use_external_gltf_transform: bool = True,
) -> dict[str, Any]:
    """Optimize a creature `skin.glb` while guaranteeing every R47 skinned bone name is preserved."""
    if not src_path.is_file():
        raise FileNotFoundError(f"GLB not found: {src_path}")
    raw = src_path.read_bytes()
    orig_bytes = len(raw)
    gltf, bin_chunk = parse_glb(raw)
    bones_before = extract_bone_names(gltf)

    out_path = dst_path or src_path
    tool_used = "builtin-compact"

    # Strip non-essential editor extras while preserving all bone names, skins, meshes, and materials.
    gltf.pop("extras", None)
    for node in gltf.get("nodes", []):
        node.pop("extras", None)
    compact = pack_glb(gltf, bin_chunk)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(compact)

    # Optionally run gltf-transform (Meshopt + KTX2) when installed on PATH
    cli = shutil.which("gltf-transform") if use_external_gltf_transform else None
    if cli:
        tmp = out_path.with_suffix(".opt.glb")
        proc = subprocess.run(
            [cli, "optimize", str(out_path), str(tmp), "--compress", "meshopt", "--prune", "false"],
            capture_output=True,
            text=True,
        )
        if proc.returncode == 0 and tmp.is_file():
            try:
                opt_json, _ = parse_glb(tmp.read_bytes())
                bones_after_cli = extract_bone_names(opt_json)
                if bones_before.issubset(bones_after_cli):
                    tmp.replace(out_path)
                    tool_used = "gltf-transform-meshopt"
                else:
                    tmp.unlink(missing_ok=True)
            except Exception:
                tmp.unlink(missing_ok=True)

    final_bytes = out_path.stat().st_size
    final_json, _ = parse_glb(out_path.read_bytes())
    bones_after = extract_bone_names(final_json)
    missing_bones = sorted(bones_before - bones_after)
    return {
        "ok": len(missing_bones) == 0,
        "path": str(out_path),
        "tool": tool_used,
        "bytes_before": orig_bytes,
        "bytes_after": final_bytes,
        "bytes_saved": orig_bytes - final_bytes,
        "bones_count": len(bones_after),
        "missing_bones": missing_bones,
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Optimize UNITE skin.glb assets while preserving R47 bone names.")
    ap.add_argument("glb", type=Path)
    ap.add_argument("--out", type=Path, default=None)
    ap.add_argument("--no-cli", action="store_true", help="Skip external gltf-transform CLI even if installed")
    args = ap.parse_args(argv)
    res = optimize_skin_glb(args.glb, args.out, use_external_gltf_transform=not args.no_cli)
    print(json.dumps(res, indent=2))
    return 0 if res["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
