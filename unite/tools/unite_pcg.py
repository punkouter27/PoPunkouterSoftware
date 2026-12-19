"""UNITE Procedural Content Generation (PCG) Arenas & MuJoCo 4.1 Softbody/Cloth Builder.

Generates deterministic, seed-reproducible arenas (`rocky`, `stairs`, `curbs`, `court`, `track`, `soft_mat`)
for:
  1. MuJoCo training/eval (heightfield grids + valid single-root `<mujoco>` `<flexcomp>` & tether MJCF),
  2. Browser 3D viewer (`unite-sim.js`-compatible uint16 heightfield + metadata JSON),
  3. Unreal Engine 5 PCG graph descriptor (`ue_pcg_arena.json`) for `PoBasketballUnreal`, `PoRaceUnreal`, etc.
"""

from __future__ import annotations

import argparse
import json
import math
import random
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any

ARENA_PRESETS = ("rocky", "stairs", "curbs", "court", "track", "soft_mat")
R37_ROUGH_MAX_M = 0.03


@dataclass(frozen=True)
class ArenaSpec:
    preset: str
    seed: int
    n: int
    half_size_m: float
    cell_m: float
    top_m: float
    base_m: float
    off_z_m: float
    group: int
    rgba: tuple[float, float, float, float]
    friction: float
    solref: tuple[float, float]
    ue_lighting_profile: str
    within_r37_rough_limit: bool
    description: str


def build_arena_spec(preset: str, seed: int = 20261204, n: int = 129, half_size_m: float = 8.0) -> ArenaSpec:
    if preset not in ARENA_PRESETS:
        raise ValueError(f"Unknown arena preset '{preset}'. Expected one of {ARENA_PRESETS}.")
    if n < 2:
        raise ValueError(f"Grid size n must be >= 2, got {n}.")
    if half_size_m <= 0.0:
        raise ValueError(f"half_size_m must be > 0, got {half_size_m}.")
    cell_m = (2.0 * half_size_m) / (n - 1)
    configs: dict[str, tuple[float, float, tuple[float, float], str, tuple[float, float, float, float], str]] = {
        "rocky": (
            0.03,
            0.9,
            (0.02, 1.0),
            "outdoor_overcast",
            (0.45, 0.42, 0.38, 1.0),
            "Natural rocky/lumpy R37 heightfield",
        ),
        "stairs": (
            0.18,
            0.95,
            (0.02, 1.0),
            "lab_neutral",
            (0.50, 0.52, 0.56, 1.0),
            "Concentric stepped stairs & curbs around spawn",
        ),
        "curbs": (
            0.08,
            0.9,
            (0.02, 1.0),
            "lab_neutral",
            (0.48, 0.49, 0.51, 1.0),
            "Urban curb ledges and tactile paving strips",
        ),
        "court": (
            0.01,
            1.15,
            (0.018, 1.0),
            "court_megalights",
            (0.72, 0.56, 0.36, 1.0),
            "Hardwood basketball court with painted key",
        ),
        "track": (
            0.02,
            1.05,
            (0.02, 1.0),
            "track_stadium",
            (0.66, 0.27, 0.22, 1.0),
            "High-grip oval athletics sprint track",
        ),
        "soft_mat": (
            0.015,
            0.82,
            (0.048, 0.72),
            "lab_neutral",
            (0.24, 0.42, 0.62, 1.0),
            "Compliant foam gym mat (soft contact impedance)",
        ),
    }
    top_m, friction, solref, lighting, rgba, desc = configs[preset]
    return ArenaSpec(
        preset=preset,
        seed=seed,
        n=n,
        half_size_m=half_size_m,
        cell_m=cell_m,
        top_m=top_m,
        base_m=0.05,
        off_z_m=-1.5,
        group=2,
        rgba=rgba,
        friction=friction,
        solref=solref,
        ue_lighting_profile=lighting,
        within_r37_rough_limit=(top_m <= R37_ROUGH_MAX_M),
        description=desc,
    )


def generate_heightfield(spec: ArenaSpec) -> list[list[float]]:
    """Return an (n x n) normalized [0, 1] heightfield grid deterministic for `spec.seed`."""
    rng = random.Random(spec.seed)
    n = spec.n
    half = spec.half_size_m
    cell = spec.cell_m
    grid: list[list[float]] = [[0.0] * n for _ in range(n)]

    if spec.preset == "stairs":
        for r in range(n):
            y = r * cell - half
            for c in range(n):
                x = c * cell - half
                dist = max(abs(x), abs(y))
                grid[r][c] = 0.0 if dist < 0.8 else min(1.0, math.floor((dist - 0.8) / 0.45) * 0.34)
    elif spec.preset == "curbs":
        for r in range(n):
            for c in range(n):
                x = c * cell - half
                stripe = abs(x) % 2.2
                grid[r][c] = 0.85 if 0.9 <= stripe <= 1.35 else 0.0
    elif spec.preset in ("court", "track"):
        for r in range(n):
            for c in range(n):
                grid[r][c] = 0.05 + 0.05 * math.sin(r * 0.15) * math.cos(c * 0.15)
    elif spec.preset == "soft_mat":
        for r in range(n):
            for c in range(n):
                grid[r][c] = 0.2 + 0.12 * math.sin(r * 0.25) * math.sin(c * 0.25)
    else:
        phases = [(rng.uniform(0.3, 1.4), rng.uniform(0.3, 1.4), rng.uniform(0, math.tau)) for _ in range(4)]
        for r in range(n):
            y = r * cell - half
            for c in range(n):
                x = c * cell - half
                val = 0.5
                for i, (fx, fy, ph) in enumerate(phases):
                    val += (0.25 / (i + 1)) * math.sin(x * fx + ph) * math.cos(y * fy - ph)
                grid[r][c] = max(0.0, min(1.0, val + rng.uniform(-0.04, 0.04)))
    return grid


def build_flexcomp_mjcf(
    include_soft_mat: bool = True,
    include_cloth_cape: bool = False,
    include_safety_tether: bool = True,
) -> str:
    """Emit a well-formed MuJoCo 4.1 `<mujoco>` XML document for deformable mats, cloth, and safety tether."""
    world_items: list[str] = []
    tendon_items: list[str] = []
    if include_soft_mat:
        world_items.append(
            '    <flexcomp name="unite_soft_mat" type="grid" count="9 9 1" spacing="0.35 0.35 0.04" '
            'pos="0 0 0.02" dim="2" mass="12.0">'
            '<contact condim="3" solref="0.045 0.72" friction="0.82 0.005 0.0001"/>'
            '<edge equality="true" solref="0.03 0.8"/>'
            "</flexcomp>"
        )
    if include_cloth_cape:
        world_items.append(
            '    <flexcomp name="unite_cloth_garment" type="grid" count="6 8 1" spacing="0.06 0.06 0.01" '
            'pos="-0.14 0 1.08" dim="2" mass="0.35">'
            '<contact selfcollide="none" internal="false"/>'
            '<edge damping="0.05"/>'
            "</flexcomp>"
        )
    if include_safety_tether:
        world_items.append('    <site name="gantry_anchor" pos="0 0 2.20" size="0.02" rgba="0.98 0.80 0.08 1"/>')
        world_items.append('    <site name="pelvis_tether" pos="0 0 0.78" size="0.02" rgba="0.98 0.80 0.08 1"/>')
        tendon_items.append(
            '    <spatial name="unite_r1_safety_tether" limited="true" range="0 1.85" '
            'stiffness="180" damping="18" width="0.008" rgba="0.98 0.80 0.08 0.9">'
            '<site site="gantry_anchor"/><site site="pelvis_tether"/>'
            "</spatial>"
        )

    lines = [
        '<mujoco model="unite_pcg_extension">',
        "  <!-- UNITE PCG Softbody / Cloth / Tether Extension (MuJoCo 4.1 flexcomp) -->",
        "  <worldbody>",
        *world_items,
        "  </worldbody>",
    ]
    if tendon_items:
        lines.extend(["  <tendon>", *tendon_items, "  </tendon>"])
    lines.append("</mujoco>")
    return "\n".join(lines)


def build_ue5_pcg_descriptor(spec: ArenaSpec) -> dict[str, Any]:
    """Emit a deterministic Unreal Engine 5 PCG graph descriptor for UE5 consumer repos."""
    return {
        "schema": "unite.ue5.pcg.v1",
        "preset": spec.preset,
        "seed": spec.seed,
        "within_r37_rough_limit": spec.within_r37_rough_limit,
        "bounds_m": {"half_x": spec.half_size_m, "half_y": spec.half_size_m, "max_z": spec.top_m},
        "surface": {
            "physical_material_friction": spec.friction,
            "compliant_softbody": spec.preset == "soft_mat",
            "solref": list(spec.solref),
        },
        "lighting_profile": spec.ue_lighting_profile,
        "pcg_nodes": [
            {"type": "SurfaceSampler", "points_per_m2": 4.0 if spec.preset == "rocky" else 0.5, "seed": spec.seed},
            {"type": "BoundsModifier", "max_height_cm": round(spec.top_m * 100.0, 2)},
            {"type": "StaticMeshSpawner", "tag": f"UNITE_{spec.preset.upper()}"},
        ],
    }


def export_arena_bundle(preset: str, out_dir: Path, seed: int = 20261204, n: int = 65) -> dict[str, Any]:
    out_dir.mkdir(parents=True, exist_ok=True)
    spec = build_arena_spec(preset=preset, seed=seed, n=n)
    grid = generate_heightfield(spec)

    # Write uint16 binary heightfield for unite-sim.js
    raw = bytearray()
    for row in grid:
        for v in row:
            q = max(0, min(65535, round(v * 65535)))
            raw.extend(q.to_bytes(2, "little"))
    stem = f"pcg-{preset}-{seed}"
    bin_name = f"{stem}.bin"
    (out_dir / bin_name).write_bytes(bytes(raw))

    meta = {
        **asdict(spec),
        "rgba": list(spec.rgba),
        "solref": list(spec.solref),
        "file": bin_name,
        "ue5_pcg": build_ue5_pcg_descriptor(spec),
    }
    meta_path = out_dir / f"{stem}.json"
    meta_path.write_text(json.dumps(meta, indent=2) + "\n", encoding="utf-8")

    mjcf_path = out_dir / f"{stem}-flexcomp.xml"
    mjcf_xml = build_flexcomp_mjcf(
        include_soft_mat=(preset == "soft_mat"),
        include_cloth_cape=True,
        include_safety_tether=True,
    )
    mjcf_path.write_text(mjcf_xml + "\n", encoding="utf-8")
    return {"ok": True, "meta": str(meta_path), "bin": str(out_dir / bin_name), "flexcomp": str(mjcf_path)}


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Generate UNITE PCG arenas (MuJoCo + Web + UE5 PCG descriptor).")
    ap.add_argument("--preset", choices=ARENA_PRESETS, default="stairs")
    ap.add_argument("--seed", type=int, default=20261204)
    ap.add_argument("--grid", type=int, default=65)
    ap.add_argument("--out", type=Path, required=True)
    args = ap.parse_args(argv)
    res = export_arena_bundle(args.preset, args.out, seed=args.seed, n=args.grid)
    print(json.dumps(res))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
