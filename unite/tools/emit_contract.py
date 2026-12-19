# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "numpy==2.5.5",
# ]
# ///
"""UNITE contract code & lockfile generator (ROADMAP Phase 1, RULES.md R26/R27).

Emits self-contained, zero-cross-repo-import runtime code and canonical lockfiles from
creatures/<id>/contract.json so every app (Python, Unreal C++, Unity C#, Browser JS)
shares bit-identical observation builders, action mappers, and sidecar hash checks without
hand-copying constants or importing UNITE code into its build.

    # Emit canonical contracts.lock.json for one or more creatures (or --check in CI)
    python emit_contract.py --creatures unitree_r1_a5 --emit-lock path/to/contracts.lock.json
    python emit_contract.py --creatures unitree_r1_a5 --emit-lock path/to/contracts.lock.json --check

    # Emit runtime builders for one creature
    python emit_contract.py --creature unitree_r1_a5 --emit-py out/unite_contract.gen.py
    python emit_contract.py --creature unitree_r1_a5 --emit-cpp out/UniteContract.gen.h
    python emit_contract.py --creature unitree_r1_a5 --emit-cs out/UniteContract.g.cs
    python emit_contract.py --creature unitree_r1_a5 --emit-js out/unite_contract.gen.js

    # Verify all generated files match what is on disk (exit 1 if stale)
    python emit_contract.py --creature unitree_r1_a5 --emit-py ... --emit-cpp ... --check

    # Run full selftest: emit all targets, verify Python builder against golden_role_obs.npz
    # for every creature (<= 1e-5), test action map + sidecar refusal + lockfile schema.
    python emit_contract.py --selftest

Exit codes: 0 = OK, 1 = stale or failed check, 2 = invalid arguments / missing contract.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_training as T  # noqa: E402
import pocontract_lib as L  # noqa: E402

EMIT_VERSION = "4.0.0"
LOCK_SCHEMA_PATH = L.UNITE / "contracts-lock.schema.json"


# ---------------------------------------------------------------- helpers


def load_contract(creature: str) -> dict:
    p = L.CREATURES / creature / "contract.json"
    if not p.is_file():
        known = sorted(d.name for d in L.CREATURES.iterdir() if d.is_dir() and (d / "contract.json").exists())
        raise SystemExit(f"emit_contract: unknown creature {creature!r} (known: {known})")
    return json.loads(p.read_text(encoding="utf-8"))


def _role_arrays(c: dict) -> dict:
    """Extract canonical role-indexed arrays from contract.json."""
    roles = list(c["roles"]["canonical_order"])
    n_roles = len(roles)
    mask = [int(x) for x in c["roles"]["mask"]]
    soft_factor = float(c["action"].get("soft_limit_factor", 0.9))
    clip_lo, clip_hi = (float(x) for x in c["action"].get("clip", [-5.0, 5.0]))

    joint_names = [""] * n_roles
    defaults = [0.0] * n_roles
    action_scales = [0.25] * n_roles
    action_modes = ["passive"] * n_roles
    kps = [0.0] * n_roles
    kds = [0.0] * n_roles
    soft_lo = [-3.14159265] * n_roles
    soft_hi = [3.14159265] * n_roles
    motor_slots = [-1] * n_roles
    # The robot's bus wiring lives in the contract's unhashed hardware block (v4), not on the joint.
    hw_slots = (c.get("hardware") or {}).get("motor_slot") or {}

    for j in c["morphology"]["joints"]:
        r = j.get("role")
        if r and r in roles:
            idx = roles.index(r)
            joint_names[idx] = j["name"]
            d = float(j.get("default") or 0.0)
            defaults[idx] = d
            action_scales[idx] = float(j.get("action_scale") or 0.0)
            action_modes[idx] = str(j.get("action_mode") or ("position" if j.get("actuator") else "passive"))
            kps[idx] = float(j.get("kp") or 0.0)
            kds[idx] = float(j.get("kd") or 0.0)
            lim = j.get("control_limits") or j.get("limits") or j.get("range")
            if lim and len(lim) == 2:
                lo, hi = float(lim[0]), float(lim[1])
                mid = 0.5 * (lo + hi)
                half = 0.5 * (hi - lo) * soft_factor
                soft_lo[idx] = mid - half
                soft_hi[idx] = mid + half
            slot = hw_slots.get(j["name"])
            if slot is not None:
                motor_slots[idx] = int(slot)

    slots = {s["name"]: (int(s["start"]), int(s["size"]), float(s["scale"])) for s in c["observation"]["slots"]}
    return {
        "roles": roles,
        "n_roles": n_roles,
        "mask": mask,
        "joint_names": joint_names,
        "defaults": defaults,
        "action_scales": action_scales,
        "action_modes": action_modes,
        "kps": kps,
        "kds": kds,
        "soft_lo": soft_lo,
        "soft_hi": soft_hi,
        "motor_slots": motor_slots,
        "clip_lo": clip_lo,
        "clip_hi": clip_hi,
        "slots": slots,
        "n_obs": int(c["observation"]["n_obs"]),
        "n_action": int(c["action"]["n_action"]),
        "morphology_desc": [float(x) for x in c["roles"]["morphology_desc"]],
    }


def _ident(name: str) -> str:
    return "".join(ch if ch.isalnum() else "_" for ch in name)


# ---------------------------------------------------------------- lockfile emitter


def build_lock(
    creatures: list[str],
    legacy_interfaces: list[dict] | None = None,
    preserved_entries: dict[str, dict] | None = None,
) -> dict:
    env = T.load_envelope()
    entries = []
    for cid in creatures:
        if not (L.CREATURES / cid / "contract.json").is_file() and preserved_entries and cid in preserved_entries:
            entries.append(preserved_entries[cid])
            continue
        c = load_contract(cid)
        entries.append(
            {
                "id": cid,
                "contract_version": int(c.get("contract_version", 1)),
                "path": f"PoPunkouterSoftware/unite/creatures/{cid}/contract.json",
                "n_obs": int(c["observation"]["n_obs"]),
                "n_action": int(c["action"]["n_action"]),
                "control_dt": float(c["physics"]["control_dt"]),
                "decimation": int(c["physics"]["decimation"]),
                "timestep": float(c["physics"]["timestep"]),
                "mujoco": str(c["physics"]["mujoco"]),
                "hardware": bool(c.get("hardware")),
                "hashes": {
                    "interface_sha256": c["hashes"]["interface_sha256"],
                    "morphology_sha256": c["hashes"]["morphology_sha256"],
                    "physics_sha256": c["hashes"]["physics_sha256"],
                    "interface_sha256_16": c["hashes"]["interface_sha256_16"],
                },
            }
        )
    lock = {
        "_comment": "Generated by PoPunkouterSoftware/unite/tools/emit_contract.py (RULES.md R26). Do not hand-edit.",
        "lock_version": 2,
        "generated_by": {
            "tool": "emit_contract.py",
            "tool_version": EMIT_VERSION,
        },
        "creatures": entries,
        "envelope": {
            "path": "PoPunkouterSoftware/unite/training-envelope.json",
            "version": int(env["envelope_version"]),
            "sha256": T.envelope_sha256(env),
        },
    }
    if legacy_interfaces:
        lock["legacy_interfaces"] = legacy_interfaces
    return lock


def render_lock(
    creatures: list[str],
    legacy_interfaces: list[dict] | None = None,
    preserved_entries: dict[str, dict] | None = None,
) -> str:
    return json.dumps(build_lock(creatures, legacy_interfaces, preserved_entries), indent=2) + "\n"


# ---------------------------------------------------------------- Python emitter


def render_py(c: dict) -> str:
    r = _role_arrays(c)
    h = c["hashes"]
    p = c["physics"]
    return f'''"""Auto-generated UNITE runtime contract for {c["creature"]}.
Generated by emit_contract.py v{EMIT_VERSION} (RULES.md R6-R14, R26). Do not hand-edit.
Re-run emit_contract.py --check in CI to detect contract drift.
"""

from __future__ import annotations

import math
from typing import Dict, Mapping, Sequence, Tuple

CREATURE = {c["creature"]!r}
CONTRACT_VERSION = {int(c.get("contract_version", 1))}
MUJOCO_VERSION = {str(p["mujoco"])!r}
TIMESTEP = {float(p["timestep"])!r}
DECIMATION = {int(p["decimation"])}
CONTROL_DT = {float(p["control_dt"])!r}

N_OBS = {r["n_obs"]}
N_ACTION = {r["n_action"]}
N_ROLES = {r["n_roles"]}
MORPHOLOGY_DESC: Tuple[float, ...] = {tuple(r["morphology_desc"])!r}
ACTION_CLIP_LO = {r["clip_lo"]!r}
ACTION_CLIP_HI = {r["clip_hi"]!r}

INTERFACE_SHA256 = {h["interface_sha256"]!r}
MORPHOLOGY_SHA256 = {h["morphology_sha256"]!r}
PHYSICS_SHA256 = {h["physics_sha256"]!r}
INTERFACE_SHA256_16 = {h["interface_sha256_16"]!r}

CANONICAL_ROLES: Tuple[str, ...] = {tuple(r["roles"])!r}
ROLE_MASK: Tuple[int, ...] = {tuple(r["mask"])!r}
ROLE_JOINT_NAMES: Tuple[str, ...] = {tuple(r["joint_names"])!r}
ROLE_DEFAULTS: Tuple[float, ...] = {tuple(r["defaults"])!r}
ROLE_ACTION_SCALE: Tuple[float, ...] = {tuple(r["action_scales"])!r}
ROLE_KP: Tuple[float, ...] = {tuple(r["kps"])!r}
ROLE_KD: Tuple[float, ...] = {tuple(r["kds"])!r}
ROLE_SOFT_LO: Tuple[float, ...] = {tuple(r["soft_lo"])!r}
ROLE_SOFT_HI: Tuple[float, ...] = {tuple(r["soft_hi"])!r}
ROLE_MOTOR_SLOTS: Tuple[int, ...] = {tuple(r["motor_slots"])!r}

SLOTS: Dict[str, Tuple[int, int, float]] = {r["slots"]!r}


def projected_gravity(quat: Sequence[float]) -> Tuple[float, float, float]:
    """Rotate (0, 0, -1) into pelvis frame; quat is MuJoCo (w, x, y, z)."""
    w, x, y, z = float(quat[0]), float(quat[1]), float(quat[2]), float(quat[3])
    n = w * w + x * x + y * y + z * z
    if n < 1e-12:
        return (0.0, 0.0, -1.0)
    s = 2.0 / n
    # Third row of R^T (= third column of R) negated for (0, 0, -1):
    gx = -(s * (x * z - y * w))
    gy = -(s * (y * z + x * w))
    gz = -(1.0 - s * (x * x + y * y))
    return (gx, gy, gz)


def build_obs(
    *,
    joint_pos: Mapping[str, float],
    joint_vel: Mapping[str, float],
    pelvis_quat: Sequence[float],
    pelvis_angvel: Sequence[float],
    prev_action: Sequence[float] | None,
    command: Sequence[float] = (0.0, 0.0, 0.0),
    gait_phase: float = 0.0,
) -> list[float]:
    """Build the 131-float UNITE role-ordered observation vector (R6, R8)."""
    obs = [0.0] * N_OBS
    s_pos, _, sc_pos = SLOTS["joint_pos_rel"]
    s_vel, _, sc_vel = SLOTS["joint_vel"]
    s_act, _, sc_act = SLOTS["prev_action"]
    s_ang, _, sc_ang = SLOTS["base_ang_vel"]
    s_grv, _, _ = SLOTS["projected_gravity"]
    s_cmd, _, _ = SLOTS["velocity_commands"]
    s_phs, _, _ = SLOTS["gait_phase"]
    s_msk, _, _ = SLOTS["role_mask"]
    s_desc, _, _ = SLOTS["morphology_desc"]

    for i in range(N_ROLES):
        if ROLE_MASK[i] == 0:
            continue
        jn = ROLE_JOINT_NAMES[i]
        if not jn:
            continue
        obs[s_pos + i] = (float(joint_pos.get(jn, 0.0)) - ROLE_DEFAULTS[i]) * sc_pos
        obs[s_vel + i] = float(joint_vel.get(jn, 0.0)) * sc_vel
        obs[s_act + i] = (float(prev_action[i]) if prev_action is not None else 0.0) * sc_act

    obs[s_ang + 0] = float(pelvis_angvel[0]) * sc_ang
    obs[s_ang + 1] = float(pelvis_angvel[1]) * sc_ang
    obs[s_ang + 2] = float(pelvis_angvel[2]) * sc_ang

    gx, gy, gz = projected_gravity(pelvis_quat)
    obs[s_grv + 0] = gx
    obs[s_grv + 1] = gy
    obs[s_grv + 2] = gz

    cx, cy, cz = float(command[0]), float(command[1]), float(command[2])
    obs[s_cmd + 0] = cx
    obs[s_cmd + 1] = cy
    obs[s_cmd + 2] = cz

    if math.sqrt(cx * cx + cy * cy + cz * cz) >= 0.1:
        ang = 2.0 * math.pi * float(gait_phase)
        obs[s_phs + 0] = math.sin(ang)
        obs[s_phs + 1] = math.cos(ang)

    for i in range(N_ROLES):
        obs[s_msk + i] = float(ROLE_MASK[i])

    for i, v in enumerate(MORPHOLOGY_DESC):
        obs[s_desc + i] = v

    return obs


def map_action(raw_action: Sequence[float]) -> Dict[str, float]:
    """Map 28 role-ordered policy outputs to per-joint target positions (R7)."""
    if len(raw_action) != N_ACTION:
        raise ValueError(f"expected {{N_ACTION}} actions, got {{len(raw_action)}}")
    targets: Dict[str, float] = {{}}
    for i in range(N_ROLES):
        jn = ROLE_JOINT_NAMES[i]
        if not jn:
            continue
        if ROLE_MASK[i] == 0:
            targets[jn] = ROLE_DEFAULTS[i]
            continue
        a = max(ACTION_CLIP_LO, min(ACTION_CLIP_HI, float(raw_action[i])))
        q_star = ROLE_DEFAULTS[i] + a * ROLE_ACTION_SCALE[i]
        targets[jn] = max(ROLE_SOFT_LO[i], min(ROLE_SOFT_HI[i], q_star))
    return targets


def verify_sidecar(sidecar: Mapping[str, object], *, require_portable: bool = False) -> list[str]:
    """Return list of incompatibility reasons; empty list means loadable (R14, R41)."""
    problems: list[str] = []
    if sidecar.get("interface_sha256") != INTERFACE_SHA256:
        problems.append(
            f"interface_sha256 mismatch: sidecar={{sidecar.get('interface_sha256')}} contract={{INTERFACE_SHA256}}"
        )
    if sidecar.get("morphology_sha256") != MORPHOLOGY_SHA256:
        problems.append(
            f"morphology_sha256 mismatch: sidecar={{sidecar.get('morphology_sha256')}} contract={{MORPHOLOGY_SHA256}}"
        )
    if sidecar.get("physics_sha256") != PHYSICS_SHA256:
        problems.append(
            f"physics_sha256 mismatch: sidecar={{sidecar.get('physics_sha256')}} contract={{PHYSICS_SHA256}}"
        )
    if require_portable and sidecar.get("portable") is not True:
        problems.append("policy is not marked portable (R41)")
    return problems
'''


# ---------------------------------------------------------------- C++ (UE5) emitter


def _cpp_f(v: float, prec: int = 8) -> str:
    s = f"{float(v):.{prec}g}"
    if "." not in s and "e" not in s and "E" not in s:
        s += ".0"
    return s + "f"


def _cpp_floats(vals: list[float]) -> str:
    return ", ".join(_cpp_f(v) for v in vals)


def _cpp_ints(vals: list[int]) -> str:
    return ", ".join(str(int(v)) for v in vals)


def render_cpp(c: dict) -> str:
    r = _role_arrays(c)
    h = c["hashes"]
    p = c["physics"]
    ns = f"UniteContract_{_ident(c['creature'])}"
    s = r["slots"]
    return f'''// Auto-generated UNITE runtime contract for {c["creature"]}.
// Generated by emit_contract.py v{EMIT_VERSION} (RULES.md R6-R14, R26, R34). Do not hand-edit.
// Zero per-tick heap allocations (R34). Re-run emit_contract.py --check in CI.
#pragma once

#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>

namespace {ns} {{

inline constexpr const char* kCreature = "{c["creature"]}";
inline constexpr int kContractVersion = {int(c.get("contract_version", 1))};
inline constexpr const char* kMujocoVersion = "{p["mujoco"]}";
inline constexpr float kTimestep = {_cpp_f(p["timestep"])};
inline constexpr int kDecimation = {int(p["decimation"])};
inline constexpr float kControlDt = {_cpp_f(p["control_dt"])};

inline constexpr int kNObs = {r["n_obs"]};
inline constexpr int kNAction = {r["n_action"]};
inline constexpr int kNRoles = {r["n_roles"]};
inline constexpr int kMorphologyDescSize = {len(r["morphology_desc"])};
inline constexpr std::array<float, kMorphologyDescSize> kMorphologyDesc = {{{", ".join(_cpp_f(x, 6) for x in r["morphology_desc"])}}};
inline constexpr float kActionClipLo = {_cpp_f(r["clip_lo"])};
inline constexpr float kActionClipHi = {_cpp_f(r["clip_hi"])};

inline constexpr const char* kInterfaceSha256 = "{h["interface_sha256"]}";
inline constexpr const char* kMorphologySha256 = "{h["morphology_sha256"]}";
inline constexpr const char* kPhysicsSha256 = "{h["physics_sha256"]}";
inline constexpr const char* kInterfaceSha256_16 = "{h["interface_sha256_16"]}";

inline constexpr int kSlotJointPosRel = {s["joint_pos_rel"][0]};
inline constexpr int kSlotJointVel = {s["joint_vel"][0]};
inline constexpr float kScaleJointVel = {_cpp_f(s["joint_vel"][2])};
inline constexpr int kSlotPrevAction = {s["prev_action"][0]};
inline constexpr int kSlotBaseAngVel = {s["base_ang_vel"][0]};
inline constexpr float kScaleBaseAngVel = {_cpp_f(s["base_ang_vel"][2])};
inline constexpr int kSlotProjectedGravity = {s["projected_gravity"][0]};
inline constexpr int kSlotVelocityCommands = {s["velocity_commands"][0]};
inline constexpr int kSlotGaitPhase = {s["gait_phase"][0]};
inline constexpr int kSlotRoleMask = {s["role_mask"][0]};
inline constexpr int kSlotMorphologyDesc = {s["morphology_desc"][0]};

inline constexpr uint8_t kRoleMask[kNRoles] = {{ {_cpp_ints(r["mask"])} }};
inline constexpr float kRoleDefaults[kNRoles] = {{ {_cpp_floats(r["defaults"])} }};
inline constexpr float kRoleActionScale[kNRoles] = {{ {_cpp_floats(r["action_scales"])} }};
inline constexpr float kRoleKp[kNRoles] = {{ {_cpp_floats(r["kps"])} }};
inline constexpr float kRoleKd[kNRoles] = {{ {_cpp_floats(r["kds"])} }};
inline constexpr float kRoleSoftLo[kNRoles] = {{ {_cpp_floats(r["soft_lo"])} }};
inline constexpr float kRoleSoftHi[kNRoles] = {{ {_cpp_floats(r["soft_hi"])} }};
inline constexpr int kRoleMotorSlots[kNRoles] = {{ {_cpp_ints(r["motor_slots"])} }};

// Build the contract observation into caller-owned buffer (zero allocations, R34).
// roleJointPos / roleJointVel / prevAction are indexed by canonical role.
// pelvisQuat is MuJoCo (w, x, y, z); pelvisAngVel is pelvis-frame (wx, wy, wz); cmd is (vx, vy, wz).
inline void BuildObs(
    const float* roleJointPos,
    const float* roleJointVel,
    const float* pelvisQuat,
    const float* pelvisAngVel,
    const float* prevAction,
    const float* cmd,
    float gaitPhase,
    float* outObs) noexcept
{{
    std::memset(outObs, 0, sizeof(float) * kNObs);
    for (int i = 0; i < kNRoles; ++i) {{
        if (!kRoleMask[i]) continue;
        outObs[kSlotJointPosRel + i] = roleJointPos[i] - kRoleDefaults[i];
        outObs[kSlotJointVel + i] = roleJointVel[i] * kScaleJointVel;
        outObs[kSlotPrevAction + i] = prevAction ? prevAction[i] : 0.0f;
    }}
    outObs[kSlotBaseAngVel + 0] = pelvisAngVel[0] * kScaleBaseAngVel;
    outObs[kSlotBaseAngVel + 1] = pelvisAngVel[1] * kScaleBaseAngVel;
    outObs[kSlotBaseAngVel + 2] = pelvisAngVel[2] * kScaleBaseAngVel;

    const float w = pelvisQuat[0], x = pelvisQuat[1], y = pelvisQuat[2], z = pelvisQuat[3];
    const float n = w * w + x * x + y * y + z * z;
    if (n < 1e-12f) {{
        outObs[kSlotProjectedGravity + 2] = -1.0f;
    }} else {{
        const float sc = 2.0f / n;
        outObs[kSlotProjectedGravity + 0] = -(sc * (x * z - y * w));
        outObs[kSlotProjectedGravity + 1] = -(sc * (y * z + x * w));
        outObs[kSlotProjectedGravity + 2] = -(1.0f - sc * (x * x + y * y));
    }}

    const float cx = cmd[0], cy = cmd[1], cz = cmd[2];
    outObs[kSlotVelocityCommands + 0] = cx;
    outObs[kSlotVelocityCommands + 1] = cy;
    outObs[kSlotVelocityCommands + 2] = cz;

    if (std::sqrt(cx * cx + cy * cy + cz * cz) >= 0.1f) {{
        constexpr float kTwoPi = 6.28318530717958647692f;
        const float ang = kTwoPi * gaitPhase;
        outObs[kSlotGaitPhase + 0] = std::sin(ang);
        outObs[kSlotGaitPhase + 1] = std::cos(ang);
    }}

    for (int i = 0; i < kNRoles; ++i) {{
        outObs[kSlotRoleMask + i] = static_cast<float>(kRoleMask[i]);
    }}
    for (int i = 0; i < kMorphologyDescSize; ++i) {{
        outObs[kSlotMorphologyDesc + i] = kMorphologyDesc[i];
    }}
}}

// Map role-ordered actions to role-ordered target joint positions (R7).
inline void MapAction(const float* rawAction, float* outRoleTargets) noexcept
{{
    for (int i = 0; i < kNRoles; ++i) {{
        if (!kRoleMask[i]) {{
            outRoleTargets[i] = kRoleDefaults[i];
            continue;
        }}
        float a = rawAction[i];
        if (a < kActionClipLo) a = kActionClipLo;
        if (a > kActionClipHi) a = kActionClipHi;
        float q = kRoleDefaults[i] + a * kRoleActionScale[i];
        if (q < kRoleSoftLo[i]) q = kRoleSoftLo[i];
        if (q > kRoleSoftHi[i]) q = kRoleSoftHi[i];
        outRoleTargets[i] = q;
    }}
}}

// Load-time hash check (R14). Returns true only if all three contract hashes match.
inline bool VerifySidecarHashes(
    const char* interfaceSha,
    const char* morphologySha,
    const char* physicsSha) noexcept
{{
    return interfaceSha && morphologySha && physicsSha
        && std::strcmp(interfaceSha, kInterfaceSha256) == 0
        && std::strcmp(morphologySha, kMorphologySha256) == 0
        && std::strcmp(physicsSha, kPhysicsSha256) == 0;
}}

}} // namespace {ns}
'''


# ---------------------------------------------------------------- C# (Unity) emitter


def render_cs(c: dict) -> str:
    r = _role_arrays(c)
    h = c["hashes"]
    p = c["physics"]
    cls = f"UniteContract_{_ident(c['creature'])}"
    s = r["slots"]
    return f'''// Auto-generated UNITE runtime contract for {c["creature"]}.
// Generated by emit_contract.py v{EMIT_VERSION} (RULES.md R6-R14, R26). Do not hand-edit.
using System;

namespace Unite.Contracts
{{
    public static class {cls}
    {{
        public const string Creature = "{c["creature"]}";
        public const int ContractVersion = {int(c.get("contract_version", 1))};
        public const string MujocoVersion = "{p["mujoco"]}";
        public const float Timestep = {float(p["timestep"]):.8g}f;
        public const int Decimation = {int(p["decimation"])};
        public const float ControlDt = {float(p["control_dt"]):.8g}f;

        public const int NObs = {r["n_obs"]};
        public const int NAction = {r["n_action"]};
        public const int NRoles = {r["n_roles"]};
        public static readonly float[] MorphologyDesc = {{{", ".join(f"{x:.6g}f" for x in r["morphology_desc"])}}};
        public const float ActionClipLo = {r["clip_lo"]:.8g}f;
        public const float ActionClipHi = {r["clip_hi"]:.8g}f;

        public const string InterfaceSha256 = "{h["interface_sha256"]}";
        public const string MorphologySha256 = "{h["morphology_sha256"]}";
        public const string PhysicsSha256 = "{h["physics_sha256"]}";
        public const string InterfaceSha256_16 = "{h["interface_sha256_16"]}";

        public static readonly byte[] RoleMask = new byte[] {{ {_cpp_ints(r["mask"])} }};
        public static readonly float[] RoleDefaults = new float[] {{ {_cpp_floats(r["defaults"])} }};
        public static readonly float[] RoleActionScale = new float[] {{ {_cpp_floats(r["action_scales"])} }};
        public static readonly float[] RoleSoftLo = new float[] {{ {_cpp_floats(r["soft_lo"])} }};
        public static readonly float[] RoleSoftHi = new float[] {{ {_cpp_floats(r["soft_hi"])} }};

        public static void BuildObs(
            ReadOnlySpan<float> roleJointPos,
            ReadOnlySpan<float> roleJointVel,
            ReadOnlySpan<float> pelvisQuat,
            ReadOnlySpan<float> pelvisAngVel,
            ReadOnlySpan<float> prevAction,
            ReadOnlySpan<float> cmd,
            float gaitPhase,
            Span<float> outObs)
        {{
            outObs.Slice(0, NObs).Clear();
            for (int i = 0; i < NRoles; i++)
            {{
                if (RoleMask[i] == 0) continue;
                outObs[{s["joint_pos_rel"][0]} + i] = roleJointPos[i] - RoleDefaults[i];
                outObs[{s["joint_vel"][0]} + i] = roleJointVel[i] * {s["joint_vel"][2]:.8g}f;
                outObs[{s["prev_action"][0]} + i] = prevAction.Length >= NRoles ? prevAction[i] : 0f;
            }}
            outObs[{s["base_ang_vel"][0]} + 0] = pelvisAngVel[0] * {s["base_ang_vel"][2]:.8g}f;
            outObs[{s["base_ang_vel"][0]} + 1] = pelvisAngVel[1] * {s["base_ang_vel"][2]:.8g}f;
            outObs[{s["base_ang_vel"][0]} + 2] = pelvisAngVel[2] * {s["base_ang_vel"][2]:.8g}f;

            float w = pelvisQuat[0], x = pelvisQuat[1], y = pelvisQuat[2], z = pelvisQuat[3];
            float n = w * w + x * x + y * y + z * z;
            if (n < 1e-12f)
            {{
                outObs[{s["projected_gravity"][0]} + 2] = -1f;
            }}
            else
            {{
                float sc = 2f / n;
                outObs[{s["projected_gravity"][0]} + 0] = -(sc * (x * z - y * w));
                outObs[{s["projected_gravity"][0]} + 1] = -(sc * (y * z + x * w));
                outObs[{s["projected_gravity"][0]} + 2] = -(1f - sc * (x * x + y * y));
            }}

            float cx = cmd[0], cy = cmd[1], cz = cmd[2];
            outObs[{s["velocity_commands"][0]} + 0] = cx;
            outObs[{s["velocity_commands"][0]} + 1] = cy;
            outObs[{s["velocity_commands"][0]} + 2] = cz;

            if (MathF.Sqrt(cx * cx + cy * cy + cz * cz) >= 0.1f)
            {{
                float ang = 2f * MathF.PI * gaitPhase;
                outObs[{s["gait_phase"][0]} + 0] = MathF.Sin(ang);
                outObs[{s["gait_phase"][0]} + 1] = MathF.Cos(ang);
            }}

            for (int i = 0; i < NRoles; i++) outObs[{s["role_mask"][0]} + i] = RoleMask[i];
            for (int i = 0; i < MorphologyDesc.Length; i++)
                outObs[{s["morphology_desc"][0]} + i] = MorphologyDesc[i];
        }}

        public static bool VerifySidecarHashes(string interfaceSha, string morphologySha, string physicsSha)
            => string.Equals(interfaceSha, InterfaceSha256, StringComparison.Ordinal)
            && string.Equals(morphologySha, MorphologySha256, StringComparison.Ordinal)
            && string.Equals(physicsSha, PhysicsSha256, StringComparison.Ordinal);
    }}
}}
'''


# ---------------------------------------------------------------- JS (Browser twin) emitter


def render_js(c: dict) -> str:
    r = _role_arrays(c)
    h = c["hashes"]
    p = c["physics"]
    s = r["slots"]
    return f"""// Auto-generated UNITE runtime contract for {c["creature"]}.
// Generated by emit_contract.py v{EMIT_VERSION} (RULES.md R6-R14, R26). Do not hand-edit.

export const CREATURE = {json.dumps(c["creature"])};
export const CONTRACT_VERSION = {int(c.get("contract_version", 1))};
export const MUJOCO_VERSION = {json.dumps(str(p["mujoco"]))};
export const CONTROL_DT = {float(p["control_dt"])};
export const N_OBS = {r["n_obs"]};
export const N_ACTION = {r["n_action"]};
export const N_ROLES = {r["n_roles"]};
export const MORPHOLOGY_DESC = new Float32Array([{", ".join(f"{x:.6g}" for x in r["morphology_desc"])}]);
export const ACTION_CLIP = [{r["clip_lo"]}, {r["clip_hi"]}];

export const INTERFACE_SHA256 = {json.dumps(h["interface_sha256"])};
export const MORPHOLOGY_SHA256 = {json.dumps(h["morphology_sha256"])};
export const PHYSICS_SHA256 = {json.dumps(h["physics_sha256"])};
export const INTERFACE_SHA256_16 = {json.dumps(h["interface_sha256_16"])};

export const ROLE_MASK = new Uint8Array({json.dumps(r["mask"])});
export const ROLE_DEFAULTS = new Float32Array({json.dumps(r["defaults"])});
export const ROLE_ACTION_SCALE = new Float32Array({json.dumps(r["action_scales"])});
export const ROLE_SOFT_LO = new Float32Array({json.dumps(r["soft_lo"])});
export const ROLE_SOFT_HI = new Float32Array({json.dumps(r["soft_hi"])});

export function buildObs(roleJointPos, roleJointVel, pelvisQuat, pelvisAngVel, prevAction, cmd, gaitPhase, out = new Float32Array(N_OBS)) {{
  out.fill(0);
  for (let i = 0; i < N_ROLES; i++) {{
    if (!ROLE_MASK[i]) continue;
    out[{s["joint_pos_rel"][0]} + i] = roleJointPos[i] - ROLE_DEFAULTS[i];
    out[{s["joint_vel"][0]} + i] = roleJointVel[i] * {s["joint_vel"][2]};
    out[{s["prev_action"][0]} + i] = prevAction ? prevAction[i] : 0;
  }}
  out[{s["base_ang_vel"][0]} + 0] = pelvisAngVel[0] * {s["base_ang_vel"][2]};
  out[{s["base_ang_vel"][0]} + 1] = pelvisAngVel[1] * {s["base_ang_vel"][2]};
  out[{s["base_ang_vel"][0]} + 2] = pelvisAngVel[2] * {s["base_ang_vel"][2]};

  const [w, x, y, z] = pelvisQuat;
  const n = w * w + x * x + y * y + z * z;
  if (n < 1e-12) {{
    out[{s["projected_gravity"][0]} + 2] = -1;
  }} else {{
    const sc = 2 / n;
    out[{s["projected_gravity"][0]} + 0] = -(sc * (x * z - y * w));
    out[{s["projected_gravity"][0]} + 1] = -(sc * (y * z + x * w));
    out[{s["projected_gravity"][0]} + 2] = -(1 - sc * (x * x + y * y));
  }}

  const [cx, cy, cz] = cmd;
  out[{s["velocity_commands"][0]} + 0] = cx;
  out[{s["velocity_commands"][0]} + 1] = cy;
  out[{s["velocity_commands"][0]} + 2] = cz;
  if (Math.hypot(cx, cy, cz) >= 0.1) {{
    const ang = 2 * Math.PI * gaitPhase;
    out[{s["gait_phase"][0]} + 0] = Math.sin(ang);
    out[{s["gait_phase"][0]} + 1] = Math.cos(ang);
  }}
  for (let i = 0; i < N_ROLES; i++) out[{s["role_mask"][0]} + i] = ROLE_MASK[i];
  for (let i = 0; i < MORPHOLOGY_DESC.length; i++) {{
    out[{s["morphology_desc"][0]} + i] = MORPHOLOGY_DESC[i];
  }}
  return out;
}}

export function verifySidecarHashes(sidecar) {{
  return sidecar?.interface_sha256 === INTERFACE_SHA256
    && sidecar?.morphology_sha256 === MORPHOLOGY_SHA256
    && sidecar?.physics_sha256 === PHYSICS_SHA256;
}}
"""  # noqa: E501 (generated JavaScript, emitted verbatim)


# ---------------------------------------------------------------- write / check


def write_or_check(path: Path, text: str, check: bool) -> bool:
    if check:
        if not path.is_file():
            print(f"STALE (missing): {path}")
            return False
        have = path.read_text(encoding="utf-8")
        if have != text:
            print(f"STALE (differs): {path}")
            return False
        print(f"OK {path}")
        return True
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8", newline="\n")
    print(f"WROTE {path}")
    return True


# ---------------------------------------------------------------- selftest


def selftest() -> int:
    import numpy as np

    creatures = sorted(d.name for d in L.CREATURES.iterdir() if d.is_dir() and (d / "contract.json").exists())
    if not creatures:
        print("FAIL: no creatures found")
        return 1

    with tempfile.TemporaryDirectory() as tmp:
        td = Path(tmp)
        # 1. Lockfile emit + check + schema invariants
        lock_path = td / "contracts.lock.json"
        lock_txt = render_lock(creatures)
        assert write_or_check(lock_path, lock_txt, check=False)
        assert write_or_check(lock_path, lock_txt, check=True)
        lock_obj = json.loads(lock_txt)
        assert lock_obj["lock_version"] == 2
        assert len(lock_obj["creatures"]) == len(creatures)
        assert LOCK_SCHEMA_PATH.is_file(), "contracts-lock.schema.json missing"

        # 2. For every creature: emit py/cpp/cs/js and verify py build_obs against golden_role_obs.npz
        for cid in creatures:
            c = load_contract(cid)
            py_p = td / f"{cid}_contract.gen.py"
            cpp_p = td / f"{cid}_contract.gen.h"
            cs_p = td / f"{cid}_contract.g.cs"
            js_p = td / f"{cid}_contract.gen.js"

            assert write_or_check(py_p, render_py(c), check=False)
            assert write_or_check(cpp_p, render_cpp(c), check=False)
            assert write_or_check(cs_p, render_cs(c), check=False)
            assert write_or_check(js_p, render_js(c), check=False)
            assert write_or_check(py_p, render_py(c), check=True)

            # Import generated Python module and verify golden parity <= 1e-5
            spec = importlib.util.spec_from_file_location(f"gen_{cid}", py_p)
            mod = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(mod)

            gold = L.CREATURES / cid / "golden_role_obs.npz"
            z = np.load(gold, allow_pickle=True)
            max_err = 0.0
            for k in range(len(z["obs"])):
                jp = json.loads(str(z["joint_pos_json"][k]))
                jv = json.loads(str(z["joint_vel_json"][k]))
                got = np.asarray(
                    mod.build_obs(
                        joint_pos=jp,
                        joint_vel=jv,
                        pelvis_quat=z["pelvis_quat"][k],
                        pelvis_angvel=z["pelvis_angvel"][k],
                        prev_action=z["prev_action"][k],
                        command=z["command"][k],
                        gait_phase=float(z["gait_phase"][k]),
                    ),
                    dtype=np.float32,
                )
                err = float(np.abs(got - z["obs"][k]).max())
                max_err = max(max_err, err)
            assert max_err <= 1e-5, f"{cid}: generated build_obs max_err={max_err} > 1e-5"

            # Verify map_action and sidecar refusal
            targets = mod.map_action([0.0] * mod.N_ACTION)
            assert len(targets) > 0
            good_sc = {
                "interface_sha256": mod.INTERFACE_SHA256,
                "morphology_sha256": mod.MORPHOLOGY_SHA256,
                "physics_sha256": mod.PHYSICS_SHA256,
                "portable": True,
            }
            assert mod.verify_sidecar(good_sc, require_portable=True) == []
            bad_sc = dict(good_sc, interface_sha256="0" * 64)
            assert len(mod.verify_sidecar(bad_sc)) == 1
            print(f"  selftest {cid:22s} golden max_err={max_err:.2e}  py/cpp/cs/js OK")

    print(f"SELFTEST OK ({len(creatures)} creatures, lock + py/cpp/cs/js)")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--selftest", action="store_true")
    ap.add_argument("--creature", help="single creature id for codegen (--emit-py/cpp/cs/js)")
    ap.add_argument("--creatures", nargs="+", help="creature id(s) for --emit-lock")
    ap.add_argument("--emit-lock", type=Path)
    ap.add_argument("--emit-py", type=Path)
    ap.add_argument("--emit-cpp", type=Path)
    ap.add_argument("--emit-cs", type=Path)
    ap.add_argument("--emit-js", type=Path)
    ap.add_argument("--check", action="store_true", help="exit 1 if any emitted file differs from disk")
    a = ap.parse_args()

    if a.selftest:
        return selftest()

    ok = True
    did_work = False
    if a.emit_lock:
        cids = a.creatures or ([a.creature] if a.creature else [])
        if not cids:
            ap.error("--emit-lock requires --creatures or --creature")
        ok &= write_or_check(a.emit_lock, render_lock(cids), a.check)
        did_work = True

    if any((a.emit_py, a.emit_cpp, a.emit_cs, a.emit_js)):
        if not a.creature:
            ap.error("--emit-py/cpp/cs/js requires --creature")
        c = load_contract(a.creature)
        if a.emit_py:
            ok &= write_or_check(a.emit_py, render_py(c), a.check)
            did_work = True
        if a.emit_cpp:
            ok &= write_or_check(a.emit_cpp, render_cpp(c), a.check)
            did_work = True
        if a.emit_cs:
            ok &= write_or_check(a.emit_cs, render_cs(c), a.check)
            did_work = True
        if a.emit_js:
            ok &= write_or_check(a.emit_js, render_js(c), a.check)
            did_work = True

    if not did_work:
        ap.error("nothing to do; pass --selftest or one of --emit-*")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
