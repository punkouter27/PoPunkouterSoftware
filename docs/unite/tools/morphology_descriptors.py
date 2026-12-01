# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.0.0",
#   "numpy==2.5.5",
# ]
# ///
"""Compute continuous 8-float morphology descriptors for UNITE interface_v2.

Replaces the fixed 8-slot `morphology_onehot` with deterministic physical descriptors
extracted directly from each creature's compiled MuJoCo model, allowing unlimited
creatures without breaking `interface_sha256` and giving multi-body policies real
geometric context.

    python morphology_descriptors.py              # print table for all creatures
    python morphology_descriptors.py --json       # emit JSON dict
    python morphology_descriptors.py --selftest   # verify determinism & bounds
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pocontract_lib as L  # noqa: E402

DESCRIPTOR_NAMES = (
    "total_mass_norm",
    "pelvis_height_norm",
    "leg_span_norm",
    "arm_span_norm",
    "torso_width_norm",
    "dof_frac",
    "torque_scale_norm",
    "has_head_flag",
)


def compute_descriptors(creature: str) -> dict:
    import mujoco

    c_path = L.CREATURES / creature / "contract.json"
    scene_path = L.CREATURES / creature / "scene.xml"
    c = json.loads(c_path.read_text(encoding="utf-8"))
    m = mujoco.MjModel.from_xml_path(str(scene_path))
    d = mujoco.MjData(m)
    mujoco.mj_resetData(m, d)
    if m.nkey > 0:
        mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)

    total_mass = float(np.sum(m.body_mass[1:]))  # exclude worldbody
    pelvis_z = float(d.qpos[2]) if m.nq >= 3 else 0.7

    # Body positions (excluding worldbody 0)
    bpos = d.xpos[1:] if m.nbody > 1 else np.zeros((1, 3))
    min_z = float(np.min(bpos[:, 2]))
    leg_span = max(0.0, pelvis_z - min_z)
    lateral_span = float(np.max(bpos[:, 1]) - np.min(bpos[:, 1])) if len(bpos) > 1 else 0.0

    # Shoulder width from bodies containing 'shoulder' if present, else 0.5 * lateral_span
    shoulder_ys = []
    for bi in range(1, m.nbody):
        bn = (mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_BODY, bi) or "").lower()
        if "shoulder" in bn or "hip" in bn:
            shoulder_ys.append(float(d.xpos[bi, 1]))
    torso_width = (max(shoulder_ys) - min(shoulder_ys)) if len(shoulder_ys) >= 2 else 0.5 * lateral_span

    mask = c["roles"]["mask"]
    roles = c["roles"]["canonical_order"]
    mapped = int(sum(int(x) for x in mask))
    has_head = 1.0 if any(
        mask[i] == 1 and roles[i].startswith("head_") for i in range(len(roles))
    ) else 0.0

    if m.nu > 0:
        flims = np.abs(m.actuator_forcerange[:, 1])
        mean_torque = float(np.mean(flims[flims > 0])) if np.any(flims > 0) else 50.0
    else:
        mean_torque = 50.0

    vec = [
        round(total_mass / 50.0, 5),
        round(pelvis_z / 1.0, 5),
        round(leg_span / 1.0, 5),
        round(lateral_span / 2.0, 5),
        round(torso_width / 0.6, 5),
        round(mapped / float(len(roles)), 5),
        round(mean_torque / 100.0, 5),
        round(has_head, 5),
    ]
    return {
        "creature": creature,
        "kind": c.get("kind", "humanoid"),
        "raw": {
            "total_mass_kg": round(total_mass, 3),
            "pelvis_height_m": round(pelvis_z, 3),
            "leg_span_m": round(leg_span, 3),
            "lateral_span_m": round(lateral_span, 3),
            "torso_width_m": round(torso_width, 3),
            "mapped_roles": mapped,
            "mean_forcerange_nm": round(mean_torque, 2),
            "has_head": bool(has_head),
        },
        "vector": vec,
    }


def selftest() -> int:
    creatures = sorted(d.name for d in L.CREATURES.iterdir()
                       if d.is_dir() and (d / "contract.json").exists())
    assert len(creatures) >= 1
    for cid in creatures:
        r1 = compute_descriptors(cid)
        r2 = compute_descriptors(cid)
        assert r1["vector"] == r2["vector"], f"{cid}: non-deterministic"
        assert len(r1["vector"]) == 8
        assert all(np.isfinite(r1["vector"])), f"{cid}: non-finite descriptor"
    print(f"MORPHOLOGY_DESCRIPTORS SELFTEST OK ({len(creatures)} creatures)")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--json", action="store_true")
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args()

    if a.selftest:
        return selftest()

    creatures = sorted(d.name for d in L.CREATURES.iterdir()
                       if d.is_dir() and (d / "contract.json").exists())
    rows = [compute_descriptors(cid) for cid in creatures]
    if a.json:
        print(json.dumps({"names": list(DESCRIPTOR_NAMES), "creatures": rows}, indent=2))
        return 0

    print(f"{'creature':22s} {'kind':10s} {'mass':>6s} {'z':>5s} {'leg':>5s} "
          f"{'span':>5s} {'w':>5s} {'dof':>5s} {'tau':>6s} {'head':>4s}")
    for r in rows:
        raw = r["raw"]
        print(
            f"{r['creature']:22s} {r['kind']:10s} "
            f"{raw['total_mass_kg']:6.2f} {raw['pelvis_height_m']:5.2f} {raw['leg_span_m']:5.2f} "
            f"{raw['lateral_span_m']:5.2f} {raw['torso_width_m']:5.2f} {raw['mapped_roles']:5d} "
            f"{raw['mean_forcerange_nm']:6.1f} {'yes' if raw['has_head'] else 'no':>4s}"
        )
    return 0


if __name__ == "__main__":
    sys.exit(main())
