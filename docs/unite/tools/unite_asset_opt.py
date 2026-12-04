"""UNITE Creature GLB Asset Optimizer & R47 Bone-Binding Verifier.

Inspects and optimizes rigged `skin.glb` assets while strictly preserving UNITE R47 body-to-bone naming
and `asset.extras.unite` contract metadata:
  1. Parses GLB v2 binary container (JSON + BIN chunks) with strict bounds validation,
  2. Strips non-UNITE top-level/node extras & redundant JSON whitespace, re-packing 4-byte aligned chunks atomically,
  3. Optionally invokes `gltf-transform optimize` ONLY when explicitly enabled (disabled by default because
     Meshopt/KHR_mesh_quantization encodes integer WEIGHTS_0 / compressed buffers incompatible with `build_skin.py`),
  4. Reports exact byte savings, UNITE extras preservation, and R47 bone coverage.
"""

from __future__ import annotations

import argparse
import json
import shutil
import struct
import subprocess
import tempfile
from pathlib import Path
from typing import Any

GLB_MAGIC = b"glTF"
CHUNK_JSON = 0x4E4F534A
CHUNK_BIN = 0x004E4942


def parse_glb(data: bytes) -> tuple[dict[str, Any], bytes]:
    if len(data) < 20 or data[:4] != GLB_MAGIC:
        raise ValueError("Not a valid binary glTF (.glb) file.")
    version, total_len = struct.unpack_from("<II", data, 4)
    if version != 2 or total_len < 20 or total_len > len(data):
        raise ValueError(f"Unsupported GLB header (version={version}, length={total_len}).")

    offset = 12
    gltf_json: dict[str, Any] | None = None
    bin_chunk = b""
    while offset < total_len:
        if offset + 8 > total_len:
            raise ValueError(f"Truncated GLB chunk header at offset {offset}.")
        chunk_len, chunk_type = struct.unpack_from("<II", data, offset)
        start = offset + 8
        end = start + chunk_len
        if end > total_len:
            raise ValueError(f"Truncated GLB chunk payload (type=0x{chunk_type:08x}, len={chunk_len}).")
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


def _unite_extras(gltf_json: dict[str, Any]) -> Any:
    asset = gltf_json.get("asset")
    if isinstance(asset, dict) and isinstance(asset.get("extras"), dict):
        return asset["extras"].get("unite")
    return None


def optimize_skin_glb(
    src_path: Path,
    dst_path: Path | None = None,
    use_external_gltf_transform: bool = False,
    required_bones: set[str] | None = None,
) -> dict[str, Any]:
    """Optimize a creature `skin.glb` atomically while preserving every R47 skinned bone name & UNITE metadata.

    `use_external_gltf_transform` defaults to False so Meshopt/quantized WEIGHTS_0 never break `build_skin.py --check`.
    """
    src_resolved = src_path.resolve()
    if not src_resolved.is_file():
        raise FileNotFoundError(f"GLB not found: {src_resolved}")
    raw = src_resolved.read_bytes()
    orig_bytes = len(raw)
    gltf, bin_chunk = parse_glb(raw)
    bones_before = extract_bone_names(gltf)
    unite_meta_before = _unite_extras(gltf)

    out_path = (dst_path or src_resolved).resolve()
    out_path.parent.mkdir(parents=True, exist_ok=True)
    tool_used = "builtin-compact"

    # Strip top-level and node editor extras while preserving asset.extras.unite, bones, skins, meshes, and materials.
    gltf.pop("extras", None)
    for node in gltf.get("nodes", []):
        if isinstance(node, dict):
            node.pop("extras", None)
    compact = pack_glb(gltf, bin_chunk)

    with tempfile.TemporaryDirectory(dir=out_path.parent) as tmp_dir:
        stage = Path(tmp_dir) / "stage.glb"
        stage.write_bytes(compact)

        cli = shutil.which("gltf-transform") if use_external_gltf_transform else None
        if cli:
            opt_tmp = Path(tmp_dir) / "opt.glb"
            proc = subprocess.run(
                [cli, "optimize", str(stage), str(opt_tmp), "--compress", "false", "--prune", "false"],
                capture_output=True,
                text=True,
                timeout=60,
            )
            if proc.returncode == 0 and opt_tmp.is_file():
                try:
                    opt_json, _ = parse_glb(opt_tmp.read_bytes())
                    bones_after_cli = extract_bone_names(opt_json)
                    exts = set(opt_json.get("extensionsRequired", [])) | set(opt_json.get("extensionsUsed", []))
                    r47_safe = (
                        bones_before.issubset(bones_after_cli)
                        and _unite_extras(opt_json) == unite_meta_before
                        and "EXT_meshopt_compression" not in exts
                        and "KHR_mesh_quantization" not in exts
                    )
                    if r47_safe:
                        opt_tmp.replace(stage)
                        tool_used = "gltf-transform-r47-safe"
                except (ValueError, json.JSONDecodeError, OSError):
                    pass

        final_bytes_raw = stage.read_bytes()
        final_json, _ = parse_glb(final_bytes_raw)
        bones_after = extract_bone_names(final_json)
        expected_bones = bones_before | (required_bones or set())
        missing_bones = sorted(expected_bones - bones_after)
        meta_preserved = _unite_extras(final_json) == unite_meta_before
        ok = len(missing_bones) == 0 and len(bones_after) > 0 and meta_preserved
        if ok:
            stage.replace(out_path)
            final_size = out_path.stat().st_size
        else:
            final_size = orig_bytes

    return {
        "ok": ok,
        "path": str(out_path),
        "tool": tool_used,
        "bytes_before": orig_bytes,
        "bytes_after": final_size,
        "bytes_saved": orig_bytes - final_size,
        "bones_count": len(bones_after),
        "missing_bones": missing_bones,
        "unite_extras_preserved": meta_preserved,
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Optimize UNITE skin.glb assets while preserving R47 bone names.")
    ap.add_argument("glb", type=Path)
    ap.add_argument("--out", type=Path, default=None)
    ap.add_argument("--no-cli", action="store_true", help="Skip external gltf-transform CLI (default)")
    ap.add_argument("--use-cli", action="store_true", help="Invoke external gltf-transform (R47-safe flags only)")
    args = ap.parse_args(argv)
    use_cli = bool(args.use_cli and not args.no_cli)
    res = optimize_skin_glb(args.glb, args.out, use_external_gltf_transform=use_cli)
    print(json.dumps(res, indent=2))
    return 0 if res["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
