# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.2.0",
#   "numpy==2.5.5",
#   "pyyaml==6.0.4",
# ]
# ///
"""Create non-skinned UNITE creatures and objects from code: MuJoCo primitives only, no rig and no skinned mesh.

    python tools/unite_primitive.py worm --id worm3 --segments 3
    python tools/unite_primitive.py spider --id spider8 --legs 8
    python tools/unite_primitive.py chair --id wood_chair
    python tools/unite_primitive.py cabinet --id lab_cabinet --doors 2
    python tools/unite_primitive.py custom --id my_obj --mjcf draft.xml --contract-kind free --category object --json
    python tools/unite_primitive.py --preview-mjcf draft.xml --json
    python tools/unite_primitive.py --preview-preset spider --legs 8 --json
    python tools/unite_primitive.py --selftest

Owner decision 2026-12-05 (expanded 2026-12-08): simple creatures (worms, spiders, quadrupeds) and rigid or
articulated objects (chairs, cabinets, doors, props) can be built programmatically from MuJoCo shapes (box,
capsule, cylinder, sphere, ellipsoid) with no skin.glb; their MuJoCo shapes are their visuals in the trainer,
the site's 3D player and every app.

What it writes, like unite_import.py, so every other UNITE tool treats the model the same way:

    creatures/<id>/import/source.xml   the generated/validated MJCF (rebuilt by build_creatures.py)
    creatures/<id>/import/import.json  provenance: this tool, parameters/prompt, "primitive": true
    creatures/<id>/role_map.json       joint -> role on the archetype's socket
    creatures/<id>/creature.xml, scene.xml, contract.json, golden_role_obs.npz

"primitive": true in import.json tells build_skin.py / check_creatures.py that the missing skin.glb is intended (R47).
"""

from __future__ import annotations

import argparse
import json
import math
import re
import shutil
import sys
import tempfile
import xml.etree.ElementTree as ET
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pocontract_lib as L  # noqa: E402

TOOL_VERSION = "2.0.0"
PRESET_KINDS = ("humanoid", "worm", "spider", "chair", "cabinet")
KINDS = (*PRESET_KINDS, "custom")
CONTRACT_KINDS = ("humanoid", "quadruped", "arachnid", "worm", "wheeled", "free")
CATEGORIES = ("auto", "creature", "object")

MIN_SEGMENTS, MAX_SEGMENTS = 2, 7  # the worm socket has seg1..seg6 behind the head (seg0)
SPIDER_LEGS = (4, 6, 8)
CABINET_DOORS = (1, 2)

MAX_MJCF_BYTES = 65536
MAX_BODIES = 80
MAX_GEOMS = 200
MAX_JOINTS = 64
ALLOWED_GEOM_TYPES = {"sphere", "capsule", "ellipsoid", "cylinder", "box"}
GEOM_TYPE_NAMES = {
    2: "sphere",
    3: "capsule",
    4: "ellipsoid",
    5: "cylinder",
    6: "box",
}

# One worm segment: capsule half-length and radius, mass and inertia. The head is a little bigger, the tail smaller.
SEG_PITCH = 0.13  # distance between segment centres (m)
JOINT_RANGE = 1.1  # rad, each way
HEAD = dict(lo=-0.04, hi=0.05, radius=0.040, mass=0.14, inertia=(0.00015, 0.00035, 0.00035))
BODY = dict(lo=-0.04, hi=0.04, radius=0.036, mass=0.12, inertia=(0.00012, 0.00030, 0.00030))
TAIL = dict(lo=-0.035, hi=0.035, radius=0.032, mass=0.10, inertia=(0.00010, 0.00025, 0.00025))
ROOT_Z = 0.045


class BadInput(Exception):
    def __init__(self, msg: str):
        super().__init__(msg)
        self.msg = msg


def _f(x: float) -> str:
    return f"{x:.6g}"


def _local(tag: str) -> str:
    return tag.split("}")[-1] if "}" in tag else tag


def _colour(i: int) -> str:
    """Head to tail, a green that alternates a little so the segments read as separate shapes."""
    shade = (0.0, 0.06, -0.04)[i % 3]
    r, g, b = 0.22 + shade, 0.72 + shade, 0.56 + shade
    return f"{r:.2f} {g:.2f} {b:.2f} 1"


# ---------------------------------------------------------------- built-in presets


def worm_xml(cid: str, segments: int) -> str:
    """The MJCF of a worm with `segments` capsules (segments - 1 joint pairs)."""

    def seg(i):
        return HEAD if i == 0 else (TAIL if i == segments - 1 else BODY)

    def body(i, indent):
        p, s = " " * indent, seg(i)
        lines = []
        if i == 0:
            lines.append(f'{p}<body name="seg0" pos="0 0 {_f(ROOT_Z)}">')
            lines.append(f'{p}  <freejoint name="root"/>')
        else:
            lines.append(f'{p}<body name="seg{i}" pos="{_f(-SEG_PITCH)} 0 0">')
            for axis, vec in (("pitch", "0 1 0"), ("yaw", "0 0 1")):
                lines.append(
                    f'{p}  <joint name="seg{i}_{axis}" type="hinge" axis="{vec}" '
                    f'pos="{_f(SEG_PITCH / 2)} 0 0" range="{_f(-JOINT_RANGE)} {_f(JOINT_RANGE)}"/>'
                )
        ix, iy, iz = s["inertia"]
        lines.append(f'{p}  <inertial pos="0 0 0" mass="{_f(s["mass"])}" diaginertia="{_f(ix)} {_f(iy)} {_f(iz)}"/>')
        lines.append(
            f'{p}  <geom name="seg{i}_geom" type="capsule" '
            f'fromto="{_f(s["lo"])} 0 0 {_f(s["hi"])} 0 0" '
            f'size="{_f(s["radius"])}" rgba="{_colour(i)}"/>'
        )
        if i == 0:
            for side, y in (("l", 0.022), ("r", -0.022)):
                lines.append(
                    f'{p}  <geom name="eye_{side}" type="sphere" pos="0.055 {_f(y)} 0.022" size="0.011" '
                    'contype="0" conaffinity="0" rgba="0.10 0.12 0.16 1"/>'
                )
        if i + 1 < segments:
            lines.append("")
            lines += body(i + 1, indent + 2)
        lines.append(f"{p}</body>")
        return lines

    joints = [f"seg{i}_{axis}" for i in range(1, segments) for axis in ("pitch", "yaw")]
    actuators = [
        f'    <position name="act_{j}" joint="{j}" kp="3.0" kv="0.15" '
        f'ctrlrange="{_f(-JOINT_RANGE)} {_f(JOINT_RANGE)}" forcerange="-2.5 2.5"/>'
        for j in joints
    ]
    qpos = " ".join(["0 0", _f(ROOT_Z), "1 0 0 0"] + ["0"] * len(joints))
    return "\n".join(
        [
            f'<mujoco model="{cid}">',
            '  <compiler angle="radian" autolimits="true"/>',
            '  <option timestep="0.005" integrator="implicitfast" gravity="0 0 -9.81"/>',
            "",
            "  <default>",
            '    <geom friction="0.9 0.005 0.0001" condim="3" contype="1" conaffinity="1"/>',
            '    <joint damping="0.05" armature="0.002" limited="true"/>',
            "  </default>",
            "",
            "  <worldbody>",
            *body(0, 4),
            "  </worldbody>",
            "",
            "  <actuator>",
            *actuators,
            "  </actuator>",
            "",
            "  <keyframe>",
            f'    <key name="home" qpos="{qpos}"/>',
            "  </keyframe>",
            "</mujoco>",
            "",
        ]
    )


def spider_xml(cid: str, legs: int = 8) -> str:
    """Parametric spider/arachnid with 4, 6, or 8 three-segment articulated legs (coxa/femur/tibia)."""
    if legs not in SPIDER_LEGS:
        raise BadInput(f"spider legs must be one of {SPIDER_LEGS}")
    pairs = legs // 2
    root_z = 0.175
    coxa_len = 0.055
    femur_dx, femur_dz = 0.115, 0.065
    tibia_dx, tibia_dz = 0.085, -0.220
    if pairs == 1:
        x_offsets, yaw_spread = [0.0], [0.0]
    else:
        x_offsets = [0.065 + (-0.130) * i / (pairs - 1) for i in range(pairs)]
        yaw_spread = [0.45 + (-0.90) * i / (pairs - 1) for i in range(pairs)]

    nc = 'contype="0" conaffinity="0"'
    body_lines = [
        f'    <body name="thorax" pos="0 0 {_f(root_z)}">',
        '      <freejoint name="root"/>',
        '      <inertial pos="-0.03 0 0" mass="0.85" diaginertia="0.004 0.005 0.006"/>',
        '      <geom name="thorax_geom" type="ellipsoid" pos="0.01 0 0" '
        'size="0.10 0.075 0.055" rgba="0.16 0.15 0.18 1"/>',
        '      <geom name="abdomen_geom" type="ellipsoid" pos="-0.155 0 0.018" '
        'size="0.125 0.095 0.08" rgba="0.24 0.19 0.22 1"/>',
        f'      <geom name="abdomen_stripe" type="ellipsoid" pos="-0.16 0 0.072" '
        f'size="0.065 0.038 0.032" {nc} rgba="0.82 0.24 0.18 1"/>',
        f'      <geom name="eye_fl" type="sphere" pos="0.102 0.022 0.018" size="0.013" {nc} rgba="0.90 0.20 0.15 1"/>',
        f'      <geom name="eye_fr" type="sphere" pos="0.102 -0.022 0.018" size="0.013" {nc} rgba="0.90 0.20 0.15 1"/>',
        f'      <geom name="eye_sl" type="sphere" pos="0.094 0.044 0.012" size="0.008" {nc} rgba="0.90 0.20 0.15 1"/>',
        f'      <geom name="eye_sr" type="sphere" pos="0.094 -0.044 0.012" size="0.008" {nc} rgba="0.90 0.20 0.15 1"/>',
    ]

    joints: list[tuple[str, float, float]] = []
    for side, sgn in (("l", 1.0), ("r", -1.0)):
        for idx in range(pairs):
            leg_num = idx + 1
            prefix = f"{side}{leg_num}"
            x0 = x_offsets[idx]
            y0 = sgn * 0.068
            ang = sgn * yaw_spread[idx]
            ca, sa = math.cos(ang), math.sin(ang)
            ux, uy = -sgn * sa, sgn * ca
            px, py = -uy, ux

            cx, cy = ux * coxa_len, uy * coxa_len
            fx, fy = ux * femur_dx, uy * femur_dx
            tx, ty = ux * tibia_dx, uy * tibia_dx

            j_coxa = f"{prefix}_coxa"
            j_femur = f"{prefix}_femur"
            j_tibia = f"{prefix}_tibia"
            joints.extend([(j_coxa, -0.55, 0.55), (j_femur, -0.85, 0.85), (j_tibia, -1.1, 0.8)])

            body_lines.extend(
                [
                    f'      <body name="{prefix}_coxa_body" pos="{_f(x0)} {_f(y0)} -0.01">',
                    f'        <joint name="{j_coxa}" type="hinge" axis="0 0 1" range="-0.55 0.55"/>',
                    f'        <inertial pos="{_f(cx * 0.5)} {_f(cy * 0.5)} 0" mass="0.06" '
                    'diaginertia="0.00008 0.00008 0.00008"/>',
                    f'        <geom name="{prefix}_coxa_geom" type="capsule" '
                    f'fromto="0 0 0 {_f(cx)} {_f(cy)} 0" size="0.016" rgba="0.22 0.21 0.25 1"/>',
                    f'        <body name="{prefix}_femur_body" pos="{_f(cx)} {_f(cy)} 0">',
                    f'          <joint name="{j_femur}" type="hinge" axis="{_f(px)} {_f(py)} 0" range="-0.85 0.85"/>',
                    f'          <inertial pos="{_f(fx * 0.5)} {_f(fy * 0.5)} {_f(femur_dz * 0.5)}" mass="0.08" '
                    'diaginertia="0.00012 0.00012 0.00012"/>',
                    f'          <geom name="{prefix}_femur_geom" type="capsule" '
                    f'fromto="0 0 0 {_f(fx)} {_f(fy)} {_f(femur_dz)}" size="0.015" rgba="0.28 0.25 0.30 1"/>',
                    f'          <body name="{prefix}_tibia_body" pos="{_f(fx)} {_f(fy)} {_f(femur_dz)}">',
                    f'            <joint name="{j_tibia}" type="hinge" axis="{_f(px)} {_f(py)} 0" range="-1.1 0.8"/>',
                    f'            <inertial pos="{_f(tx * 0.5)} {_f(ty * 0.5)} {_f(tibia_dz * 0.5)}" mass="0.06" '
                    'diaginertia="0.00010 0.00010 0.00010"/>',
                    f'            <geom name="{prefix}_tibia_geom" type="capsule" '
                    f'fromto="0 0 0 {_f(tx)} {_f(ty)} {_f(tibia_dz)}" size="0.012" rgba="0.18 0.17 0.20 1"/>',
                    "          </body>",
                    "        </body>",
                    "      </body>",
                ]
            )

    body_lines.append("    </body>")
    actuators = [
        f'    <position name="act_{jn}" joint="{jn}" kp="12.0" kv="0.8" '
        f'ctrlrange="{_f(lo)} {_f(hi)}" forcerange="-8.0 8.0"/>'
        for jn, lo, hi in joints
    ]
    qpos = " ".join(["0 0", _f(root_z), "1 0 0 0"] + ["0"] * len(joints))
    return "\n".join(
        [
            f'<mujoco model="{cid}">',
            '  <compiler angle="radian" autolimits="true"/>',
            '  <option timestep="0.005" integrator="implicitfast" gravity="0 0 -9.81"/>',
            "",
            "  <default>",
            '    <geom friction="1.0 0.005 0.0001" condim="3" contype="1" conaffinity="1"/>',
            '    <joint damping="0.15" armature="0.005" limited="true"/>',
            "  </default>",
            "",
            "  <worldbody>",
            *body_lines,
            "  </worldbody>",
            "",
            "  <actuator>",
            *actuators,
            "  </actuator>",
            "",
            "  <keyframe>",
            f'    <key name="home" qpos="{qpos}"/>',
            "  </keyframe>",
            "</mujoco>",
            "",
        ]
    )


def chair_xml(cid: str, armrests: bool = False, actuated: bool = True) -> str:
    """Non-skinned wooden chair resting cleanly on z = 0.

    When actuated=True (default), each of the 4 legs has motorized hip-pitch and knee-pitch
    hinges (axis="0 1 0", 8 joints & 8 position actuators) so the chair/armchair can walk, hop,
    and move around. When actuated=False (--passive), builds a single rigid body (0 joints).
    """
    seat_z = 0.45
    wood = "0.58 0.39 0.22 1"
    dark = "0.45 0.29 0.16 1"
    cushion = "0.26 0.34 0.44 1"
    joint_metal = "0.30 0.32 0.36 1"
    foot_rubber = "0.18 0.19 0.22 1"
    nc = 'contype="0" conaffinity="0"'

    seat_geoms = [
        f'      <geom name="seat" type="box" pos="0 0 0" size="0.22 0.22 0.022" rgba="{wood}"/>',
        f'      <geom name="cushion" type="box" pos="0.01 0 0.030" size="0.195 0.195 0.014" rgba="{cushion}"/>',
        f'      <geom name="back_post_l" type="box" pos="-0.195 0.185 0.24" size="0.020 0.020 0.24" rgba="{dark}"/>',
        f'      <geom name="back_post_r" type="box" pos="-0.195 -0.185 0.24" size="0.020 0.020 0.24" rgba="{dark}"/>',
        f'      <geom name="back_slat_top" type="box" pos="-0.195 0 0.42" size="0.016 0.17 0.055" rgba="{wood}"/>',
        f'      <geom name="back_slat_mid" type="box" pos="-0.195 0 0.24" size="0.014 0.17 0.040" rgba="{wood}"/>',
    ]
    if armrests:
        seat_geoms.extend(
            [
                f'      <geom name="arm_post_l" type="box" pos="0.14 0.205 0.11" '
                f'size="0.016 0.016 0.11" rgba="{dark}"/>',
                f'      <geom name="arm_post_r" type="box" pos="0.14 -0.205 0.11" '
                f'size="0.016 0.016 0.11" rgba="{dark}"/>',
                f'      <geom name="arm_rest_l" type="box" pos="-0.02 0.205 0.22" '
                f'size="0.19 0.024 0.014" rgba="{wood}"/>',
                f'      <geom name="arm_rest_r" type="box" pos="-0.02 -0.205 0.22" '
                f'size="0.19 0.024 0.014" rgba="{wood}"/>',
            ]
        )

    if not actuated:
        leg_h = 0.43
        leg_z = _f(-seat_z + leg_h / 2)
        leg_hh = _f(leg_h / 2)
        rigid_geoms = [
            *seat_geoms,
            f'      <geom name="leg_fl" type="box" pos="0.185 0.185 {leg_z}" '
            f'size="0.022 0.022 {leg_hh}" rgba="{dark}"/>',
            f'      <geom name="leg_fr" type="box" pos="0.185 -0.185 {leg_z}" '
            f'size="0.022 0.022 {leg_hh}" rgba="{dark}"/>',
            f'      <geom name="leg_rl" type="box" pos="-0.185 0.185 {leg_z}" '
            f'size="0.022 0.022 {leg_hh}" rgba="{dark}"/>',
            f'      <geom name="leg_rr" type="box" pos="-0.185 -0.185 {leg_z}" '
            f'size="0.022 0.022 {leg_hh}" rgba="{dark}"/>',
            f'      <geom name="stretcher_l" type="box" pos="0 0.185 -0.26" size="0.17 0.014 0.014" rgba="{dark}"/>',
            f'      <geom name="stretcher_r" type="box" pos="0 -0.185 -0.26" size="0.17 0.014 0.014" rgba="{dark}"/>',
        ]
        qpos = f"0 0 {_f(seat_z)} 1 0 0 0"
        return "\n".join(
            [
                f'<mujoco model="{cid}">',
                '  <compiler angle="radian" autolimits="true"/>',
                '  <option timestep="0.005" integrator="implicitfast" gravity="0 0 -9.81"/>',
                "",
                "  <default>",
                '    <geom friction="0.8 0.005 0.0001" condim="3" contype="1" conaffinity="1"/>',
                '    <joint damping="0.1" armature="0.005" limited="true"/>',
                "  </default>",
                "",
                "  <worldbody>",
                f'    <body name="chair_root" pos="0 0 {_f(seat_z)}">',
                '      <freejoint name="root"/>',
                '      <inertial pos="-0.03 0 -0.02" mass="5.5" diaginertia="0.22 0.22 0.16"/>',
                *rigid_geoms,
                "    </body>",
                "  </worldbody>",
                "",
                "  <keyframe>",
                f'    <key name="home" qpos="{qpos}"/>',
                "  </keyframe>",
                "</mujoco>",
                "",
            ]
        )

    # Articulated 4-legged chair: each leg has hip-pitch and knee-pitch hinges on axis="0 1 0" (+X locomotion).
    leg_bodies: list[str] = []
    joints: list[tuple[str, float, float, float, float, float]] = []
    leg_specs = (
        ("fl", 0.185, 0.185),
        ("fr", 0.185, -0.185),
        ("rl", -0.185, 0.185),
        ("rr", -0.185, -0.185),
    )
    for tag, lx, ly in leg_specs:
        j_hip = f"leg_{tag}_hip"
        j_knee = f"leg_{tag}_knee"
        joints.append((j_hip, -0.75, 0.75, 45.0, 3.5, 30.0))
        joints.append((j_knee, -1.0, 0.9, 35.0, 2.5, 25.0))
        leg_bodies.extend(
            [
                f'      <body name="leg_{tag}_upper" pos="{_f(lx)} {_f(ly)} -0.022">',
                f'        <joint name="{j_hip}" type="hinge" axis="0 1 0" pos="0 0 0" '
                'range="-0.75 0.75" damping="0.6" armature="0.01"/>',
                '        <inertial pos="0 0 -0.107" mass="0.25" diaginertia="0.0012 0.0012 0.0002"/>',
                f'        <geom name="leg_{tag}_hip_hub" type="cylinder" pos="0 0 0" euler="1.5708 0 0" '
                f'size="0.020 0.024" {nc} rgba="{joint_metal}"/>',
                f'        <geom name="leg_{tag}_upper_geom" type="box" pos="0 0 -0.110" '
                f'size="0.020 0.020 0.098" rgba="{dark}"/>',
                f'        <body name="leg_{tag}_lower" pos="0 0 -0.214">',
                f'          <joint name="{j_knee}" type="hinge" axis="0 1 0" pos="0 0 0" '
                'range="-1.0 0.9" damping="0.5" armature="0.01"/>',
                '          <inertial pos="0 0 -0.107" mass="0.20" diaginertia="0.0010 0.0010 0.0002"/>',
                f'          <geom name="leg_{tag}_knee_hub" type="cylinder" pos="0 0 0" euler="1.5708 0 0" '
                f'size="0.018 0.022" {nc} rgba="{joint_metal}"/>',
                f'          <geom name="leg_{tag}_lower_geom" type="box" pos="0 0 -0.105" '
                f'size="0.018 0.018 0.095" rgba="{dark}"/>',
                f'          <geom name="leg_{tag}_foot" type="cylinder" pos="0 0 -0.207" '
                f'size="0.024 0.007" rgba="{foot_rubber}"/>',
                "        </body>",
                "      </body>",
            ]
        )

    actuators = [
        f'    <position name="act_{jn}" joint="{jn}" kp="{_f(kp)}" kv="{_f(kv)}" '
        f'ctrlrange="{_f(lo)} {_f(hi)}" forcerange="{_f(-fmax)} {_f(fmax)}"/>'
        for jn, lo, hi, kp, kv, fmax in joints
    ]
    qpos = " ".join(["0 0", _f(seat_z), "1 0 0 0"] + ["0"] * len(joints))
    return "\n".join(
        [
            f'<mujoco model="{cid}">',
            '  <compiler angle="radian" autolimits="true"/>',
            '  <option timestep="0.005" integrator="implicitfast" gravity="0 0 -9.81"/>',
            "",
            "  <default>",
            '    <geom friction="0.9 0.005 0.0001" condim="3" contype="1" conaffinity="1"/>',
            '    <joint damping="0.5" armature="0.01" limited="true"/>',
            "  </default>",
            "",
            "  <worldbody>",
            f'    <body name="chair_root" pos="0 0 {_f(seat_z)}">',
            '      <freejoint name="root"/>',
            '      <inertial pos="-0.03 0 0.06" mass="3.8" diaginertia="0.16 0.16 0.12"/>',
            *seat_geoms,
            *leg_bodies,
            "    </body>",
            "  </worldbody>",
            "",
            "  <actuator>",
            *actuators,
            "  </actuator>",
            "",
            "  <keyframe>",
            f'    <key name="home" qpos="{qpos}"/>',
            "  </keyframe>",
            "</mujoco>",
            "",
        ]
    )


def cabinet_xml(cid: str, doors: int = 2, actuated: bool = True) -> str:
    """Articulated storage cabinet with 1 or 2 hinged front doors and a sliding top drawer."""
    if doors not in CABINET_DOORS:
        raise BadInput(f"cabinet doors must be one of {CABINET_DOORS}")
    root_z = 0.45
    body_c = "0.52 0.37 0.24 1"
    door_c = "0.62 0.45 0.30 1"
    metal = "0.75 0.78 0.82 1"

    lines = [
        f'    <body name="cabinet_body" pos="0 0 {_f(root_z)}">',
        '      <freejoint name="root"/>',
        '      <inertial pos="-0.02 0 0" mass="24.0" diaginertia="2.2 1.8 1.6"/>',
        f'      <geom name="bottom_panel" type="box" pos="0 0 -0.435" size="0.24 0.38 0.015" rgba="{body_c}"/>',
        f'      <geom name="top_panel" type="box" pos="0 0 0.435" size="0.25 0.39 0.015" rgba="{body_c}"/>',
        f'      <geom name="back_panel" type="box" pos="-0.225 0 0" size="0.015 0.38 0.42" rgba="{body_c}"/>',
        f'      <geom name="side_left" type="box" pos="0 0.365 0" size="0.24 0.015 0.42" rgba="{body_c}"/>',
        f'      <geom name="side_right" type="box" pos="0 -0.365 0" size="0.24 0.015 0.42" rgba="{body_c}"/>',
        f'      <geom name="shelf_upper" type="box" pos="-0.01 0 0.22" size="0.21 0.35 0.012" rgba="{body_c}"/>',
        f'      <geom name="shelf_mid" type="box" pos="-0.01 0 -0.10" size="0.21 0.35 0.012" rgba="{body_c}"/>',
        '      <body name="top_drawer" pos="0.03 0 0.325">',
        '        <joint name="drawer_slide" type="slide" axis="1 0 0" range="0 0.28" damping="4.0"/>',
        '        <inertial pos="0 0 0" mass="2.2" diaginertia="0.04 0.08 0.08"/>',
        f'        <geom name="drawer_front" type="box" pos="0.215 0 0" size="0.012 0.345 0.085" rgba="{door_c}"/>',
        f'        <geom name="drawer_bottom" type="box" pos="0.02 0 -0.07" size="0.185 0.32 0.01" rgba="{body_c}"/>',
        f'        <geom name="drawer_handle" type="capsule" '
        f'fromto="0.238 -0.07 0 0.238 0.07 0" size="0.010" rgba="{metal}"/>',
        "      </body>",
    ]

    joints: list[tuple[str, float, float, float]] = [("drawer_slide", 0.0, 0.28, 30.0)]
    if doors == 1:
        lines.extend(
            [
                '      <body name="door_left" pos="0.245 0.35 -0.11">',
                '        <joint name="door_left_hinge" type="hinge" axis="0 0 1" range="0 1.8" damping="0.8"/>',
                '        <inertial pos="0 -0.35 0" mass="2.6" diaginertia="0.08 0.06 0.12"/>',
                f'        <geom name="door_left_panel" type="box" pos="0 -0.35 0" '
                f'size="0.012 0.345 0.31" rgba="{door_c}"/>',
                f'        <geom name="door_left_handle" type="capsule" '
                f'fromto="0.022 -0.63 -0.06 0.022 -0.63 0.06" size="0.010" rgba="{metal}"/>',
                "      </body>",
            ]
        )
        joints.append(("door_left_hinge", 0.0, 1.8, 12.0))
    else:
        lines.extend(
            [
                '      <body name="door_left" pos="0.245 0.35 -0.11">',
                '        <joint name="door_left_hinge" type="hinge" axis="0 0 1" range="0 1.8" damping="0.8"/>',
                '        <inertial pos="0 -0.172 0" mass="1.5" diaginertia="0.04 0.03 0.06"/>',
                f'        <geom name="door_left_panel" type="box" pos="0 -0.172 0" '
                f'size="0.012 0.168 0.31" rgba="{door_c}"/>',
                f'        <geom name="door_left_handle" type="capsule" '
                f'fromto="0.022 -0.30 -0.06 0.022 -0.30 0.06" size="0.010" rgba="{metal}"/>',
                "      </body>",
                '      <body name="door_right" pos="0.245 -0.35 -0.11">',
                '        <joint name="door_right_hinge" type="hinge" axis="0 0 1" range="-1.8 0" damping="0.8"/>',
                '        <inertial pos="0 0.172 0" mass="1.5" diaginertia="0.04 0.03 0.06"/>',
                f'        <geom name="door_right_panel" type="box" pos="0 0.172 0" '
                f'size="0.012 0.168 0.31" rgba="{door_c}"/>',
                f'        <geom name="door_right_handle" type="capsule" '
                f'fromto="0.022 0.30 -0.06 0.022 0.30 0.06" size="0.010" rgba="{metal}"/>',
                "      </body>",
            ]
        )
        joints.extend([("door_left_hinge", 0.0, 1.8, 12.0), ("door_right_hinge", -1.8, 0.0, 12.0)])

    lines.append("    </body>")
    act_block: list[str] = []
    if actuated:
        act_block = [
            "",
            "  <actuator>",
            *[
                f'    <position name="act_{jn}" joint="{jn}" kp="{_f(kp)}" kv="{_f(kp * 0.1)}" '
                f'ctrlrange="{_f(lo)} {_f(hi)}" forcerange="{_f(-kp)} {_f(kp)}"/>'
                for jn, lo, hi, kp in joints
            ],
            "  </actuator>",
        ]
    qpos = " ".join(["0 0", _f(root_z), "1 0 0 0"] + ["0"] * len(joints))
    return "\n".join(
        [
            f'<mujoco model="{cid}">',
            '  <compiler angle="radian" autolimits="true"/>',
            '  <option timestep="0.005" integrator="implicitfast" gravity="0 0 -9.81"/>',
            "",
            "  <default>",
            '    <geom friction="0.8 0.005 0.0001" condim="3" contype="1" conaffinity="1"/>',
            '    <joint damping="0.5" armature="0.01" limited="true"/>',
            "  </default>",
            "",
            "  <worldbody>",
            *lines,
            "  </worldbody>",
            *act_block,
            "",
            "  <keyframe>",
            f'    <key name="home" qpos="{qpos}"/>',
            "  </keyframe>",
            "</mujoco>",
            "",
        ]
    )


def humanoid_xml(cid: str) -> str:
    """Bipedal 20-DOF humanoid preset in an athletic bent-knee stance grounded cleanly on z = 0.

    Includes 2-axis ankles (ankle_pitch + ankle_roll, matching Unitree R1) so the feet conform cleanly to 5-deg
    side slopes, generous stop margins, and zero self-collisions at rest.
    """
    # Joint order (20):
    #   waist_yaw, waist_pitch, head_yaw, head_pitch,
    #   left_shoulder, left_elbow, right_shoulder, right_elbow,
    #   left_hip_roll, left_hip_yaw, left_hip_pitch, left_knee, left_ankle_pitch, left_ankle_roll,
    #   right_hip_roll, right_hip_yaw, right_hip_pitch, right_knee, right_ankle_pitch, right_ankle_roll
    home_joints = [
        0.0, 0.0, 0.0, 0.0,
        0.0, 0.25, 0.0, 0.25,
        0.0, 0.0, -0.15, 0.30, -0.15, 0.0,
        0.0, 0.0, -0.15, 0.30, -0.15, 0.0,
    ]
    qpos = " ".join(["0 0 0.794 1 0 0 0"] + [_f(v) for v in home_joints])
    return "\n".join(
        [
            f'<mujoco model="{cid}">',
            '  <compiler angle="radian" autolimits="true"/>',
            '  <option timestep="0.005" integrator="implicitfast" gravity="0 0 -9.81"/>',
            "",
            "  <default>",
            '    <joint limited="true" damping="0.6" armature="0.01"/>',
            '    <geom contype="1" conaffinity="1" friction="0.9 0.1 0.05" rgba="0.7 0.7 0.75 1"/>',
            '    <position kp="60" kv="6" forcerange="-100 100"/>',
            "  </default>",
            "",
            "  <worldbody>",
            '    <body name="humanoid" pos="0 0 0.794">',
            '      <freejoint name="root"/>',
            '      <inertial pos="0 0 0.08" mass="10.0" diaginertia="0.22 0.20 0.12"/>',
            '      <geom name="pelvis" type="box" pos="0 0 0" size="0.09 0.07 0.05" rgba="0.20 0.24 0.30 1"/>',
            '      <geom name="waist_cover" type="box" pos="0 0 0.07" size="0.08 0.06 0.03" rgba="0.25 0.35 0.55 1" contype="0" conaffinity="0"/>',
            '      <body name="torso_yaw_link" pos="0 0 0.07">',
            '        <joint name="waist_yaw" type="hinge" axis="0 0 1" range="-0.85 0.85" damping="0.8" armature="0.02"/>',
            '        <inertial pos="0 0 0.16" mass="5.5" diaginertia="0.12 0.10 0.08"/>',
            '        <body name="torso_pitch_link" pos="0 0 0">',
            '          <joint name="waist_pitch" type="hinge" axis="0 1 0" range="-0.65 0.65" damping="0.8" armature="0.02"/>',
            '          <geom name="torso_main" type="box" pos="0 0 0.16" size="0.10 0.085 0.145" rgba="0.25 0.35 0.55 1"/>',
            '          <geom name="chest_plate" type="box" pos="0.05 0 0.16" size="0.015 0.07 0.11" rgba="0.75 0.78 0.82 1" contype="0" conaffinity="0"/>',
            '          <body name="head_yaw_link" pos="0 0 0.32">',
            '            <joint name="head_yaw" type="hinge" axis="0 0 1" range="-0.8 0.8" damping="0.3" armature="0.005"/>',
            '            <inertial pos="0 0 0.08" mass="1.2" diaginertia="0.01 0.01 0.008"/>',
            '            <body name="head_pitch_link" pos="0 0 0">',
            '              <joint name="head_pitch" type="hinge" axis="0 1 0" range="-0.65 0.65" damping="0.3" armature="0.005"/>',
            '              <geom name="neck" type="cylinder" pos="0 0 0.025" size="0.025 0.025" rgba="0.55 0.58 0.62 1"/>',
            '              <geom name="head" type="ellipsoid" pos="0 0 0.10" size="0.07 0.055 0.09" rgba="0.78 0.80 0.84 1"/>',
            '              <geom name="eye_l" type="sphere" pos="0.055 0.022 0.115" size="0.008" rgba="0.06 0.07 0.10 1" contype="0" conaffinity="0"/>',
            '              <geom name="eye_r" type="sphere" pos="0.055 -0.022 0.115" size="0.008" rgba="0.06 0.07 0.10 1" contype="0" conaffinity="0"/>',
            "            </body>",
            "          </body>",
            '          <body name="left_arm" pos="0 0.175 0.25">',
            '            <joint name="left_shoulder" type="hinge" axis="0 1 0" range="-1.5 1.5" damping="0.5" armature="0.01"/>',
            '            <inertial pos="0 0 -0.12" mass="1.6" diaginertia="0.025 0.025 0.006"/>',
            '            <geom name="left_upper_arm" type="capsule" fromto="0 0 0 0 0 -0.18" size="0.03" rgba="0.72 0.52 0.30 1"/>',
            '            <body name="left_forearm" pos="0 0 -0.18">',
            '              <joint name="left_elbow" type="hinge" axis="0 1 0" range="-0.30 1.65" damping="0.4" armature="0.008"/>',
            '              <inertial pos="0 0 -0.10" mass="1.0" diaginertia="0.014 0.014 0.004"/>',
            '              <geom name="left_lower_arm" type="capsule" fromto="0 0 0 0 0 -0.16" size="0.024" rgba="0.68 0.48 0.27 1"/>',
            '              <geom name="left_hand" type="sphere" pos="0 0 -0.18" size="0.028" rgba="0.20 0.24 0.30 1"/>',
            "            </body>",
            "          </body>",
            '          <body name="right_arm" pos="0 -0.175 0.25">',
            '            <joint name="right_shoulder" type="hinge" axis="0 1 0" range="-1.5 1.5" damping="0.5" armature="0.01"/>',
            '            <inertial pos="0 0 -0.12" mass="1.6" diaginertia="0.025 0.025 0.006"/>',
            '            <geom name="right_upper_arm" type="capsule" fromto="0 0 0 0 0 -0.18" size="0.03" rgba="0.72 0.52 0.30 1"/>',
            '            <body name="right_forearm" pos="0 0 -0.18">',
            '              <joint name="right_elbow" type="hinge" axis="0 1 0" range="-0.30 1.65" damping="0.4" armature="0.008"/>',
            '              <inertial pos="0 0 -0.10" mass="1.0" diaginertia="0.014 0.014 0.004"/>',
            '              <geom name="right_lower_arm" type="capsule" fromto="0 0 0 0 0 -0.16" size="0.024" rgba="0.68 0.48 0.27 1"/>',
            '              <geom name="right_hand" type="sphere" pos="0 0 -0.18" size="0.028" rgba="0.20 0.24 0.30 1"/>',
            "            </body>",
            "          </body>",
            "        </body>",
            "      </body>",
            '      <body name="left_hip_roll_link" pos="0 0.085 -0.055">',
            '        <joint name="left_hip_roll" type="hinge" axis="1 0 0" range="-0.65 0.65" damping="1.0" armature="0.02"/>',
            '        <inertial pos="0 0 -0.02" mass="0.8" diaginertia="0.004 0.004 0.003"/>',
            '        <body name="left_hip_yaw_link" pos="0 0 0">',
            '          <joint name="left_hip_yaw" type="hinge" axis="0 0 1" range="-0.75 0.75" damping="1.0" armature="0.02"/>',
            '          <inertial pos="0 0 -0.02" mass="0.8" diaginertia="0.004 0.004 0.003"/>',
            '          <body name="left_thigh_link" pos="0 0 0">',
            '            <joint name="left_hip_pitch" type="hinge" axis="0 1 0" range="-1.5 1.2" damping="1.2" armature="0.03"/>',
            '            <inertial pos="0 0 -0.18" mass="3.2" diaginertia="0.045 0.045 0.010"/>',
            '            <geom name="left_thigh" type="capsule" fromto="0 0 -0.06 0 0 -0.34" size="0.048" rgba="0.18 0.22 0.28 1"/>',
            '            <body name="left_shin_link" pos="0 0 -0.36">',
            '              <joint name="left_knee" type="hinge" axis="0 1 0" range="-0.25 2.0" damping="1.0" armature="0.02"/>',
            '              <inertial pos="0 0 -0.17" mass="2.4" diaginertia="0.030 0.030 0.008"/>',
            '              <geom name="left_shin" type="capsule" fromto="0 0 -0.04 0 0 -0.32" size="0.04" rgba="0.30 0.34 0.40 1"/>',
            '              <body name="left_ankle_pitch_link" pos="0 0 -0.34">',
            '                <joint name="left_ankle_pitch" type="hinge" axis="0 1 0" range="-0.80 0.65" damping="0.8" armature="0.01"/>',
            '                <inertial pos="0 0 -0.01" mass="0.2" diaginertia="0.001 0.001 0.001"/>',
            '                <body name="left_ankle_roll_link" pos="0 0 0">',
            '                  <joint name="left_ankle_roll" type="hinge" axis="1 0 0" range="-0.38 0.38" damping="0.8" armature="0.01"/>',
            '                  <inertial pos="0.03 0 -0.035" mass="0.8" diaginertia="0.006 0.010 0.008"/>',
            '                  <geom name="left_foot" type="box" pos="0.03 0 -0.035" size="0.10 0.052 0.025" rgba="0.12 0.12 0.14 1"/>',
            '                  <geom name="left_toe_cap" type="sphere" pos="0.12 0 -0.035" size="0.025" rgba="0.12 0.12 0.14 1"/>',
            "                </body>",
            "              </body>",
            "            </body>",
            "          </body>",
            "        </body>",
            "      </body>",
            '      <body name="right_hip_roll_link" pos="0 -0.085 -0.055">',
            '        <joint name="right_hip_roll" type="hinge" axis="1 0 0" range="-0.65 0.65" damping="1.0" armature="0.02"/>',
            '        <inertial pos="0 0 -0.02" mass="0.8" diaginertia="0.004 0.004 0.003"/>',
            '        <body name="right_hip_yaw_link" pos="0 0 0">',
            '          <joint name="right_hip_yaw" type="hinge" axis="0 0 1" range="-0.75 0.75" damping="1.0" armature="0.02"/>',
            '          <inertial pos="0 0 -0.02" mass="0.8" diaginertia="0.004 0.004 0.003"/>',
            '          <body name="right_thigh_link" pos="0 0 0">',
            '            <joint name="right_hip_pitch" type="hinge" axis="0 1 0" range="-1.5 1.2" damping="1.2" armature="0.03"/>',
            '            <inertial pos="0 0 -0.18" mass="3.2" diaginertia="0.045 0.045 0.010"/>',
            '            <geom name="right_thigh" type="capsule" fromto="0 0 -0.06 0 0 -0.34" size="0.048" rgba="0.18 0.22 0.28 1"/>',
            '            <body name="right_shin_link" pos="0 0 -0.36">',
            '              <joint name="right_knee" type="hinge" axis="0 1 0" range="-0.25 2.0" damping="1.0" armature="0.02"/>',
            '              <inertial pos="0 0 -0.17" mass="2.4" diaginertia="0.030 0.030 0.008"/>',
            '              <geom name="right_shin" type="capsule" fromto="0 0 -0.04 0 0 -0.32" size="0.04" rgba="0.30 0.34 0.40 1"/>',
            '              <body name="right_ankle_pitch_link" pos="0 0 -0.34">',
            '                <joint name="right_ankle_pitch" type="hinge" axis="0 1 0" range="-0.80 0.65" damping="0.8" armature="0.01"/>',
            '                <inertial pos="0 0 -0.01" mass="0.2" diaginertia="0.001 0.001 0.001"/>',
            '                <body name="right_ankle_roll_link" pos="0 0 0">',
            '                  <joint name="right_ankle_roll" type="hinge" axis="1 0 0" range="-0.38 0.38" damping="0.8" armature="0.01"/>',
            '                  <inertial pos="0.03 0 -0.035" mass="0.8" diaginertia="0.006 0.010 0.008"/>',
            '                  <geom name="right_foot" type="box" pos="0.03 0 -0.035" size="0.10 0.052 0.025" rgba="0.12 0.12 0.14 1"/>',
            '                  <geom name="right_toe_cap" type="sphere" pos="0.12 0 -0.035" size="0.025" rgba="0.12 0.12 0.14 1"/>',
            "                </body>",
            "              </body>",
            "            </body>",
            "          </body>",
            "        </body>",
            "      </body>",
            "    </body>",
            "  </worldbody>",
            "",
            "  <contact>",
            '    <exclude body1="humanoid" body2="torso_pitch_link"/>',
            '    <exclude body1="humanoid" body2="left_thigh_link"/>',
            '    <exclude body1="humanoid" body2="right_thigh_link"/>',
            '    <exclude body1="left_shin_link" body2="left_ankle_roll_link"/>',
            '    <exclude body1="right_shin_link" body2="right_ankle_roll_link"/>',
            "  </contact>",
            "",
            "  <actuator>",
            '    <position name="waist_yaw_act" joint="waist_yaw" ctrlrange="-0.85 0.85" kp="80" kv="8" forcerange="-140 140"/>',
            '    <position name="waist_pitch_act" joint="waist_pitch" ctrlrange="-0.65 0.65" kp="80" kv="8" forcerange="-140 140"/>',
            '    <position name="head_yaw_act" joint="head_yaw" ctrlrange="-0.8 0.8" kp="20" kv="3" forcerange="-30 30"/>',
            '    <position name="head_pitch_act" joint="head_pitch" ctrlrange="-0.65 0.65" kp="20" kv="3" forcerange="-30 30"/>',
            '    <position name="left_shoulder_act" joint="left_shoulder" ctrlrange="-1.5 1.5" kp="30" kv="4" forcerange="-45 45"/>',
            '    <position name="left_elbow_act" joint="left_elbow" ctrlrange="-0.30 1.65" kp="25" kv="3" forcerange="-35 35"/>',
            '    <position name="right_shoulder_act" joint="right_shoulder" ctrlrange="-1.5 1.5" kp="30" kv="4" forcerange="-45 45"/>',
            '    <position name="right_elbow_act" joint="right_elbow" ctrlrange="-0.30 1.65" kp="25" kv="3" forcerange="-35 35"/>',
            '    <position name="left_hip_roll_act" joint="left_hip_roll" ctrlrange="-0.65 0.65" kp="100" kv="10" forcerange="-180 180"/>',
            '    <position name="left_hip_yaw_act" joint="left_hip_yaw" ctrlrange="-0.75 0.75" kp="100" kv="10" forcerange="-180 180"/>',
            '    <position name="left_hip_pitch_act" joint="left_hip_pitch" ctrlrange="-1.5 1.2" kp="120" kv="12" forcerange="-220 220"/>',
            '    <position name="left_knee_act" joint="left_knee" ctrlrange="-0.25 2.0" kp="120" kv="12" forcerange="-220 220"/>',
            '    <position name="left_ankle_pitch_act" joint="left_ankle_pitch" ctrlrange="-0.80 0.65" kp="60" kv="6" forcerange="-120 120"/>',
            '    <position name="left_ankle_roll_act" joint="left_ankle_roll" ctrlrange="-0.38 0.38" kp="45" kv="5" forcerange="-90 90"/>',
            '    <position name="right_hip_roll_act" joint="right_hip_roll" ctrlrange="-0.65 0.65" kp="100" kv="10" forcerange="-180 180"/>',
            '    <position name="right_hip_yaw_act" joint="right_hip_yaw" ctrlrange="-0.75 0.75" kp="100" kv="10" forcerange="-180 180"/>',
            '    <position name="right_hip_pitch_act" joint="right_hip_pitch" ctrlrange="-1.5 1.2" kp="120" kv="12" forcerange="-220 220"/>',
            '    <position name="right_knee_act" joint="right_knee" ctrlrange="-0.25 2.0" kp="120" kv="12" forcerange="-220 220"/>',
            '    <position name="right_ankle_pitch_act" joint="right_ankle_pitch" ctrlrange="-0.80 0.65" kp="60" kv="6" forcerange="-120 120"/>',
            '    <position name="right_ankle_roll_act" joint="right_ankle_roll" ctrlrange="-0.38 0.38" kp="45" kv="5" forcerange="-90 90"/>',
            "  </actuator>",
            "",
            "  <keyframe>",
            f'    <key name="home" qpos="{qpos}"/>',
            "  </keyframe>",
            "</mujoco>",
            "",
        ]
    )


def preset_xml(
    kind: str,
    cid: str,
    *,
    segments: int = 3,
    legs: int = 8,
    armrests: bool = False,
    doors: int = 2,
    actuated: bool = True,
) -> tuple[str, str, str, dict]:
    """Return (xml, contract_kind, category, params) for a built-in primitive preset."""
    if kind == "humanoid":
        return humanoid_xml(cid), "humanoid", "creature", {"kind": "humanoid"}
    if kind == "worm":
        if not MIN_SEGMENTS <= segments <= MAX_SEGMENTS:
            raise BadInput(f"a worm has {MIN_SEGMENTS} to {MAX_SEGMENTS} segments")
        return worm_xml(cid, segments), "worm", "creature", {"kind": "worm", "segments": segments}
    if kind == "spider":
        if legs not in SPIDER_LEGS:
            raise BadInput(f"a spider has {', '.join(str(x) for x in SPIDER_LEGS)} legs")
        ckind = "arachnid" if legs == 8 else "free"
        return spider_xml(cid, legs), ckind, "creature", {"kind": "spider", "legs": legs}
    if kind == "chair":
        return (
            chair_xml(cid, armrests=armrests, actuated=actuated),
            "free",
            "object",
            {
                "kind": "chair",
                "armrests": bool(armrests),
                "actuated": bool(actuated),
            },
        )
    if kind == "cabinet":
        if doors not in CABINET_DOORS:
            raise BadInput(f"a cabinet has {', '.join(str(x) for x in CABINET_DOORS)} door(s)")
        return (
            cabinet_xml(cid, doors=doors, actuated=actuated),
            "free",
            "object",
            {
                "kind": "cabinet",
                "doors": doors,
                "actuated": bool(actuated),
            },
        )
    raise BadInput(f"preset kind must be one of: {', '.join(PRESET_KINDS)}")


# ---------------------------------------------------------------- custom MJCF validation, grounding & 3D preview


def _geom_world_aabb(m, d, g: int):
    """World-space bounding box of one compiled primitive geom."""
    import mujoco
    import numpy as np

    t = int(m.geom_type[g])
    s = np.asarray(m.geom_size[g], dtype=np.float64)
    pos = np.asarray(d.geom_xpos[g], dtype=np.float64)
    R = np.asarray(d.geom_xmat[g], dtype=np.float64).reshape(3, 3)
    G = mujoco.mjtGeom
    if t == G.mjGEOM_SPHERE:
        ext = np.array([s[0], s[0], s[0]])
    elif t == G.mjGEOM_CAPSULE:
        axis = R[:, 2]
        ext = np.abs(axis) * s[1] + s[0]
    elif t == G.mjGEOM_CYLINDER:
        r, h = s[0], s[1]
        a = R[:, 2]
        ext = np.abs(a) * h + r * np.sqrt(np.maximum(0.0, 1.0 - a * a))
    elif t == G.mjGEOM_BOX:
        ext = np.abs(R) @ s[:3]
    elif t == G.mjGEOM_ELLIPSOID:
        ext = np.sqrt(np.sum((R * s[:3]) ** 2, axis=1))
    else:
        return None
    return pos - ext, pos + ext


def _scene_bounds(m, d):
    import numpy as np

    lows, highs = [], []
    for g in range(m.ngeom):
        if int(m.geom_bodyid[g]) == 0:
            continue
        box = _geom_world_aabb(m, d, g)
        if box is not None:
            lows.append(box[0])
            highs.append(box[1])
    if not lows:
        return np.array([-0.25, -0.25, 0.0]), np.array([0.25, 0.25, 0.5])
    return np.min(np.vstack(lows), axis=0), np.max(np.vstack(highs), axis=0)


def _stability_rollout(xml: str, seconds: float = 1.5) -> tuple[bool, float, str | None]:
    """Drop the model onto a nominal Earth floor for `seconds` and verify it stays finite and calm."""
    import mujoco
    import numpy as np

    tree = ET.fromstring(xml)
    wb = tree.find("worldbody")
    if wb is not None:
        floor = ET.Element(
            "geom",
            {
                "name": "__preview_floor",
                "type": "plane",
                "size": "0 0 0.05",
                "friction": "0.8 0.005 0.0001",
                "condim": "3",
            },
        )
        wb.insert(0, floor)
    test_xml = ET.tostring(tree, encoding="unicode")
    m = mujoco.MjModel.from_xml_string(test_xml)
    d = mujoco.MjData(m)
    if m.nkey > 0:
        mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    max_v = 0.0
    steps = max(1, int(seconds / max(float(m.opt.timestep), 1e-4)))
    for _ in range(steps):
        mujoco.mj_step(m, d)
        if not np.isfinite(d.qpos).all() or not np.isfinite(d.qvel).all():
            return (
                False,
                float("inf"),
                ("physics rollout became non-finite (NaN/Inf — check inertias and overlapping geoms)"),
            )
        if d.qvel.size:
            max_v = max(max_v, float(np.abs(d.qvel).max()))
        if max_v > 200.0:
            return False, max_v, f"physics rollout reached |qvel|={max_v:.1f} (unstable — check joint gains/masses)"
    return True, round(max_v, 3), None


def _convert_degrees_to_radians(root: ET.Element) -> None:
    for el in root.iter():
        if _local(el.tag) != "joint":
            continue
        for attr in ("range", "ref", "springref"):
            if attr in el.attrib:
                vals = [float(v) * math.pi / 180.0 for v in el.attrib[attr].split()]
                el.set(attr, " ".join(f"{v:.10g}" for v in vals))


def _normalize_mjcf_tree(xml_text: str, cid: str) -> tuple[ET.Element, str, list[str]]:
    """Safety-check and normalize an MJCF string into a portable UNITE primitive model."""
    if not xml_text or not xml_text.strip():
        raise BadInput("MJCF XML is empty.")
    raw = xml_text.encode("utf-8")
    if len(raw) > MAX_MJCF_BYTES:
        raise BadInput(f"MJCF XML exceeds {MAX_MJCF_BYTES} bytes.")

    try:
        root = ET.fromstring(xml_text.strip())
    except ET.ParseError as ex:
        raise BadInput(f"Invalid XML: {ex}") from ex

    if _local(root.tag) != "mujoco":
        raise BadInput(f"Root XML tag must be <mujoco>, got <{_local(root.tag)}>.")

    warnings: list[str] = []
    root.set("model", cid)

    for el in root.iter():
        tag = _local(el.tag)
        if tag == "include":
            raise BadInput("<include> is not allowed in programmatic primitive models.")
        if "file" in el.attrib:
            raise BadInput(f"External file references ({tag} file=...) are not allowed in primitive models.")
        if tag in ("mesh", "hfield"):
            raise BadInput(
                f"<{tag}> assets are not allowed; use MuJoCo primitives (box, capsule, cylinder, sphere, ellipsoid)."
            )

    comp = root.find("compiler")
    if comp is None:
        comp = ET.Element("compiler", {"angle": "radian", "autolimits": "true"})
        root.insert(0, comp)
    else:
        if (comp.get("angle") or "").lower() == "degree":
            _convert_degrees_to_radians(root)
            warnings.append("Converted joint angles from degrees to radians.")
        for attr in ("meshdir", "assetdir", "texturedir"):
            comp.attrib.pop(attr, None)
        comp.set("angle", "radian")
        comp.set("autolimits", "true")

    opt = root.find("option")
    if opt is None:
        opt = ET.Element("option", {"timestep": "0.005", "integrator": "implicitfast", "gravity": "0 0 -9.81"})
        root.insert(1, opt)
    else:
        grav = [float(x) for x in (opt.get("gravity") or "0 0 -9.81").split()]
        if len(grav) != 3 or [round(x, 4) for x in grav] != [0.0, 0.0, -9.81]:
            opt.set("gravity", "0 0 -9.81")
            warnings.append("Normalized gravity to Earth [0, 0, -9.81].")
        ts = float(opt.get("timestep") or 0.005)
        if ts <= 0 or ts > 0.01 or abs((0.02 / ts) - round(0.02 / ts)) > 1e-6:
            opt.set("timestep", "0.005")
            warnings.append("Normalized timestep to 0.005 s (50 Hz control compatible).")
        if not opt.get("integrator"):
            opt.set("integrator", "implicitfast")

    wb = root.find("worldbody")
    if wb is None:
        raise BadInput("Missing <worldbody> element.")

    top_bodies = []
    for child in list(wb):
        tag = _local(child.tag)
        if tag == "body":
            top_bodies.append(child)
        else:
            wb.remove(child)
            if tag in ("geom", "light", "camera"):
                warnings.append(
                    f"Removed scene-level <{tag}> from worldbody (the host scene supplies floor and lights)."
                )

    if len(top_bodies) == 0:
        raise BadInput("<worldbody> must contain a root <body>.")
    if len(top_bodies) > 1:
        raise BadInput(
            f"<worldbody> must have exactly 1 root <body>, found {len(top_bodies)}. "
            "Nest child parts inside the root body."
        )

    root_body_el = top_bodies[0]
    root_name = root_body_el.get("name") or f"{cid}_root"
    root_body_el.set("name", root_name)

    has_free = any(
        _local(c.tag) == "freejoint" or (_local(c.tag) == "joint" and c.get("type") == "free") for c in root_body_el
    )
    if not has_free:
        root_body_el.insert(0, ET.Element("freejoint", {"name": "root"}))
        warnings.append('Added <freejoint name="root"/> to the root body so it sits on Earth gravity.')

    body_count = 0
    geom_count = 0
    joint_count = 0
    used_body_names: set[str] = set()
    used_geom_names: set[str] = set()
    used_joint_names: set[str] = set()

    expanded_joint_ranges: dict[str, str] = {}
    for el in root_body_el.iter():
        tag = _local(el.tag)
        if tag == "body":
            body_count += 1
            nm = el.get("name") or f"body_{body_count}"
            if nm in used_body_names:
                nm = f"{nm}_{body_count}"
            el.set("name", nm)
            used_body_names.add(nm)
        elif tag == "geom":
            geom_count += 1
            gtype = (el.get("type") or "sphere").lower()
            if gtype not in ALLOWED_GEOM_TYPES:
                raise BadInput(f"Geom type '{gtype}' is not allowed; use one of {sorted(ALLOWED_GEOM_TYPES)}.")
            nm = el.get("name") or f"geom_{geom_count}"
            if nm in used_geom_names:
                nm = f"{nm}_{geom_count}"
            el.set("name", nm)
            used_geom_names.add(nm)
        elif tag == "joint" and (el.get("type") or "hinge").lower() != "free":
            jtype = (el.get("type") or "hinge").lower()
            if jtype not in ("hinge", "slide"):
                raise BadInput(f"Joint type '{jtype}' is not supported; use 1-DoF 'hinge' or 'slide' joints.")
            joint_count += 1
            nm = el.get("name") or f"joint_{joint_count}"
            if nm in used_joint_names:
                nm = f"{nm}_{joint_count}"
            el.set("name", nm)
            used_joint_names.add(nm)
            if not el.get("range"):
                el.set("range", "-1.57 1.57" if jtype == "hinge" else "-0.3 0.3")
                el.set("limited", "true")
            elif jtype == "hinge":
                # Guardrail: never let a hinge joint's default qpos=0 sit pinned on its hard limit stop (e.g. range="0 1.5"),
                # which causes massive r_task_joint_stop penalties and teaches RL to fall immediately.
                parts = [float(x) for x in (el.get("range") or "").split()]
                if len(parts) == 2 and (parts[0] > -0.18 or parts[1] < 0.18):
                    lo = min(parts[0], -0.22)
                    hi = max(parts[1], 0.22)
                    new_rng = f"{_f(lo)} {_f(hi)}"
                    el.set("range", new_rng)
                    expanded_joint_ranges[nm] = new_rng
                    warnings.append(f"Expanded joint '{nm}' range to [{_f(lo)}, {_f(hi)}] so default pose stays off its hard stop.")
            if not el.get("damping"):
                el.set("damping", "0.2")

    if body_count > MAX_BODIES:
        raise BadInput(f"Model has {body_count} bodies (max {MAX_BODIES}).")
    if geom_count == 0:
        raise BadInput("Model has no <geom> shapes.")
    if geom_count > MAX_GEOMS:
        raise BadInput(f"Model has {geom_count} geoms (max {MAX_GEOMS}).")
    if joint_count > MAX_JOINTS:
        raise BadInput(f"Model has {joint_count} joints (max {MAX_JOINTS}).")

    act_el = root.find("actuator")
    if act_el is not None:
        used_act_names: set[str] = set()
        for idx, child in enumerate(list(act_el), start=1):
            jn = child.get("joint")
            if not jn or jn not in used_joint_names:
                raise BadInput(f"Actuator references unknown joint {jn!r}.")
            nm = child.get("name") or f"act_{jn}"
            if nm in used_act_names:
                nm = f"{nm}_{idx}"
            child.set("name", nm)
            used_act_names.add(nm)
            if jn in expanded_joint_ranges and child.get("ctrlrange"):
                child.set("ctrlrange", expanded_joint_ranges[jn])
            if not child.get("forcerange"):
                child.set("forcerange", "-25 25")
        if len(act_el) == 0:
            root.remove(act_el)

    return root, root_name, warnings


def preview_mjcf(
    xml_text: str, *, cid: str = "preview", kind: str = "free", category: str = "auto", run_rollout: bool = True
) -> dict:
    """Validate, ground, compile, smoke-test, and extract a 3D Three.js preview payload from MJCF XML."""
    import mujoco

    root, root_name, warnings = _normalize_mjcf_tree(xml_text, cid)
    for kf in list(root.findall("keyframe")):
        root.remove(kf)

    ET.indent(root, space="  ")
    candidate = ET.tostring(root, encoding="unicode")
    try:
        m = mujoco.MjModel.from_xml_string(candidate)
    except Exception as ex:  # noqa: BLE001 - MuJoCo raises FatalError/ValueError
        raise BadInput(f"MuJoCo compile error: {ex}") from ex

    d = mujoco.MjData(m)
    mujoco.mj_forward(m, d)
    # Guardrail: auto-exclude any non-floor self-penetrating body pairs at home pose (dist < -0.002)
    # so AI-generated rigs never explode apart on step 1 from overlapping limbs/torso.
    self_pairs: set[tuple[str, str]] = set()
    for ci in range(int(d.ncon)):
        c = d.contact[ci]
        if float(c.dist) >= -0.002:
            continue
        b1 = int(m.geom_bodyid[c.geom1])
        b2 = int(m.geom_bodyid[c.geom2])
        if b1 > 0 and b2 > 0 and b1 != b2:
            n1 = mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_BODY, b1)
            n2 = mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_BODY, b2)
            if n1 and n2:
                pair = (n1, n2) if n1 < n2 else (n2, n1)
                self_pairs.add(pair)
    if self_pairs:
        contact_el = root.find("contact")
        if contact_el is None:
            contact_el = ET.SubElement(root, "contact")
        existing_pairs = {
            tuple(sorted((ex.get("body1") or "", ex.get("body2") or "")))
            for ex in contact_el.findall("exclude")
        }
        added_pairs = 0
        for b1, b2 in sorted(self_pairs):
            if (b1, b2) not in existing_pairs:
                ET.SubElement(contact_el, "exclude", {"body1": b1, "body2": b2})
                added_pairs += 1
        if added_pairs:
            warnings.append(f"Auto-excluded {added_pairs} self-overlapping body pair(s) at rest pose so MuJoCo stays stable.")
            ET.indent(root, space="  ")
            candidate = ET.tostring(root, encoding="unicode")
            m = mujoco.MjModel.from_xml_string(candidate)
            d = mujoco.MjData(m)
            mujoco.mj_forward(m, d)
    lo, hi = _scene_bounds(m, d)

    min_z = float(lo[2])
    if min_z < -0.002 or min_z > 0.05:
        wb = root.find("worldbody")
        rb = wb.find("body") if wb is not None else None
        if rb is not None:
            pos = [float(x) for x in (rb.get("pos") or "0 0 0").split()]
            if len(pos) == 3:
                delta = -min_z + 0.002
                pos[2] = round(pos[2] + delta, 5)
                rb.set("pos", " ".join(_f(v) for v in pos))
                warnings.append(f"Adjusted root height by {delta:+.3f} m so the model rests on z = 0.")
                ET.indent(root, space="  ")
                candidate = ET.tostring(root, encoding="unicode")
                m = mujoco.MjModel.from_xml_string(candidate)
                d = mujoco.MjData(m)
                mujoco.mj_forward(m, d)
                lo, hi = _scene_bounds(m, d)

    qpos_str = " ".join(_f(float(v)) for v in m.qpos0)
    kf_el = ET.SubElement(root, "keyframe")
    ET.SubElement(kf_el, "key", {"name": "home", "qpos": qpos_str})
    ET.indent(root, space="  ")
    final_xml = ET.tostring(root, encoding="unicode") + "\n"

    m = mujoco.MjModel.from_xml_string(final_xml)
    d = mujoco.MjData(m)
    mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    lo, hi = _scene_bounds(m, d)

    if run_rollout:
        stable, max_v, err = _stability_rollout(final_xml)
        if not stable:
            raise BadInput(err or f"Unstable physics rollout (max |qvel|={max_v}).")

    T = mujoco.mjtObj
    geoms = []
    for g in range(m.ngeom):
        bid = int(m.geom_bodyid[g])
        if bid == 0:
            continue
        gtype = GEOM_TYPE_NAMES.get(int(m.geom_type[g]))
        if not gtype:
            continue
        rgba = [round(float(x), 4) for x in m.geom_rgba[g]]
        if rgba[3] <= 0.01:
            continue
        geoms.append(
            {
                "name": mujoco.mj_id2name(m, T.mjOBJ_GEOM, g) or f"geom_{g}",
                "body": mujoco.mj_id2name(m, T.mjOBJ_BODY, bid) or f"body_{bid}",
                "type": gtype,
                "pos": [round(float(x), 5) for x in d.geom_xpos[g]],
                "mat": [round(float(x), 5) for x in d.geom_xmat[g]],
                "size": [round(float(x), 5) for x in m.geom_size[g]],
                "rgba": rgba,
            }
        )

    non_free_joints = [
        mujoco.mj_id2name(m, T.mjOBJ_JOINT, j)
        for j in range(m.njnt)
        if int(m.jnt_type[j]) != int(mujoco.mjtJoint.mjJNT_FREE)
    ]
    non_free_joints = [j for j in non_free_joints if j]
    mass = float(m.body_mass[1:].sum()) if m.nbody > 1 else 0.0
    dims = hi - lo

    eff_kind = kind if kind in CONTRACT_KINDS else "free"
    if eff_kind in L.ARCHETYPE_ROLES and non_free_joints:
        matched = [j for j in non_free_joints if L.auto_role(j, eff_kind)]
        if not matched:
            warnings.append(f"Joint names did not match '{eff_kind}' archetype slots; using flexible 'free' archetype.")
            eff_kind = "free"
    elif eff_kind in L.ARCHETYPE_ROLES and not non_free_joints:
        eff_kind = "free"

    eff_category = (
        category
        if category in ("creature", "object")
        else ("creature" if (eff_kind in ("worm", "arachnid", "quadruped", "humanoid") or m.nu > 0) else "object")
    )

    return {
        "ok": True,
        "kind": eff_kind,
        "category": eff_category,
        "root_body": root_name,
        "bodies": int(m.nbody - 1),
        "joints": len(non_free_joints),
        "joint_names": non_free_joints,
        "actuators": int(m.nu),
        "mass_kg": round(mass, 3),
        "length_m": round(float(dims[0]), 3),
        "width_m": round(float(dims[1]), 3),
        "height_m": round(float(dims[2]), 3),
        "bounds": {
            "min": [round(float(x), 4) for x in lo],
            "max": [round(float(x), 4) for x in hi],
        },
        "geoms": geoms,
        "mjcf": final_xml,
        "warnings": warnings,
        "error": None,
    }


def _step(name: str) -> None:
    print(f"STEP: {name}", flush=True)


def _write_and_build(
    cid: str,
    xml: str,
    contract_kind: str,
    category: str,
    params: dict,
    *,
    force: bool = False,
    morphology_id: int | None = None,
    description: str | None = None,
    ai_model: str | None = None,
    extra_notes: list[str] | None = None,
) -> dict:
    import build_creatures as BC
    import role_obs as RO
    import unite_import as UI

    if not re.fullmatch(r"[a-z][a-z0-9_]{1,40}", cid or ""):
        raise BadInput("--id must be lower-case letters, digits and _ (2-41 chars), starting with a letter")
    if cid in BC.BUILTIN:
        raise BadInput(f"{cid} is a built-in creature built from its own source; this tool never touches it")
    cdir = L.CREATURES / cid
    meta_path = cdir / "import" / "import.json"
    if cdir.exists() and not meta_path.exists() and any(cdir.iterdir()):
        raise BadInput(f"{cdir} exists and was not made by a UNITE import tool; pick another --id")
    if meta_path.exists() and not force:
        raise BadInput(f"{cid} already exists; pass --force to rebuild it")

    _step("physics")
    prev = preview_mjcf(xml, cid=cid, kind=contract_kind, category=category, run_rollout=True)
    eff_kind = prev["kind"]
    eff_cat = prev["category"]
    root_body = prev["root_body"]
    final_xml = prev["mjcf"]
    joints = prev["joint_names"]
    notes: list[str] = list(prev["warnings"]) + list(extra_notes or [])
    mid = UI._free_morphology_id(cid, morphology_id, eff_kind, notes)

    if eff_kind in L.ARCHETYPE_ROLES:
        role_map = {j: L.auto_role(j, eff_kind) for j in joints}
    else:
        role_map = {j: f"joint_{i}" for i, j in enumerate(joints)}
    role_map = L.dedupe_roles(role_map)

    summary_note = (
        f"Made by tools/unite_primitive.py ({eff_cat}, {eff_kind}): "
        f"{prev['bodies']} bodies, {prev['joints']} joints, {prev['actuators']} actuators, "
        f"{prev['mass_kg']:.2f} kg, {prev['length_m']:.2f}x{prev['width_m']:.2f}x{prev['height_m']:.2f} m. "
        "No skin.glb: its MuJoCo shapes are its only visuals."
    )
    if description:
        summary_note = f"{description.strip()} — {summary_note}"

    meta = {
        "_comment": "unite_primitive.py provenance for this non-skinned model; build_creatures.py registers every "
        "creatures/*/import/import.json and rebuilds it from source.xml next to it.",
        "tool": "unite_primitive.py",
        "tool_version": TOOL_VERSION,
        "primitive": True,
        "category": eff_cat,
        "params": params,
        "convention": "primitive",
        "kind": eff_kind,
        "root_body": root_body,
        "morphology_id": mid,
        "height_m": prev["height_m"],
        "length_m": prev["length_m"],
        "width_m": prev["width_m"],
        "mass_kg": prev["mass_kg"],
        "assumptions": notes
        + [
            "frame: MuJoCo Z-up, metres, resting on z = 0 under real-Earth gravity",
            "no rig and no skinned mesh: the MuJoCo shapes are its only visuals (owner, 2026-12-05)",
        ],
        "notes": summary_note,
    }
    if description:
        meta["prompt"] = description.strip()
    if ai_model:
        meta["ai_model"] = ai_model

    if cdir.exists():
        for f in ("creature.xml", "scene.xml", "contract.json", "role_map.json", "skin.glb", "golden_role_obs.npz"):
            (cdir / f).unlink(missing_ok=True)
        shutil.rmtree(cdir / "import", ignore_errors=True)
    (cdir / "import").mkdir(parents=True, exist_ok=True)
    (cdir / "import" / "source.xml").write_text(final_xml, encoding="utf-8", newline="\n")
    L.write_json(meta_path, meta)
    L.write_json(
        cdir / "role_map.json",
        {
            "_comment": "joint -> canonical role. null means held outside the brain (PD-held at default). Written by "
            "unite_primitive.py; rerun it with --force to change the model.",
            "kind": eff_kind,
            "roles": role_map,
        },
    )

    _step("emit")
    contract = BC.build_one(cid, BC.import_spec(cid), L.CREATURES)
    RO.write_golden(cid)
    return {
        "id": cid,
        "convention": "primitive",
        "kind": eff_kind,
        "category": eff_cat,
        "bodies": prev["bodies"],
        "joints": len(contract["morphology"]["joints"]),
        "actuators": prev["actuators"],
        "roles_mapped": int(sum(contract["roles"]["mask"])),
        "roles_total": len(contract["roles"]["canonical_order"]),
        "mass_kg": round(prev["mass_kg"], 2),
        "height_m": round(prev["height_m"], 3),
        "length_m": round(prev["length_m"], 3),
        "morphology_id": mid,
        "zero_action": UI.zero_action_rollout(cid),
        "notes": notes,
    }


def create(
    kind: str,
    cid: str,
    segments: int = 3,
    force: bool = False,
    morphology_id: int | None = None,
    *,
    legs: int = 8,
    armrests: bool = False,
    doors: int = 2,
    actuated: bool = True,
    mjcf_text: str | None = None,
    contract_kind: str = "free",
    category: str = "auto",
    description: str | None = None,
    ai_model: str | None = None,
) -> dict:
    """Create a non-skinned creature or object in creatures/<cid>/ from a preset or custom MJCF."""
    if kind == "custom":
        if not mjcf_text:
            raise BadInput("custom mode requires --mjcf <file.xml>")
        return _write_and_build(
            cid,
            mjcf_text,
            contract_kind,
            category,
            {"kind": "custom", "source": "ai" if ai_model else "mjcf"},
            force=force,
            morphology_id=morphology_id,
            description=description,
            ai_model=ai_model,
        )
    if kind not in PRESET_KINDS:
        raise BadInput(f"kind must be one of: {', '.join(KINDS)}")
    xml, ckind, cat, params = preset_xml(
        kind,
        cid,
        segments=segments,
        legs=legs,
        armrests=armrests,
        doors=doors,
        actuated=actuated,
    )
    return _write_and_build(
        cid,
        xml,
        ckind,
        cat,
        params,
        force=force,
        morphology_id=morphology_id,
        description=description,
    )


# ---------------------------------------------------------------- selftest


def selftest() -> int:
    import unite_import as UI

    ok = True
    real = L.CREATURES
    with tempfile.TemporaryDirectory() as tmp:
        L.CREATURES = Path(tmp) / "creatures"
        L.CREATURES.mkdir()
        try:
            for n in (MIN_SEGMENTS, 3, MAX_SEGMENTS):
                cid = f"selftest_worm{n}"
                r = create("worm", cid, segments=n)
                errs = UI.verify(cid)
                good = (
                    not errs
                    and r["kind"] == "worm"
                    and r["bodies"] == n
                    and r["joints"] == 2 * (n - 1)
                    and r["roles_mapped"] == 2 * (n - 1)
                    and r["zero_action"]["finite"]
                    and not (L.CREATURES / cid / "skin.glb").exists()
                )
                ok &= good
                print(
                    f"{'OK  ' if good else 'FAIL'} {cid}: bodies={r['bodies']} joints={r['joints']} "
                    f"roles={r['roles_mapped']}/{r['roles_total']} mass={r['mass_kg']} kg"
                )
                for e in errs:
                    print(f"       {e}")

            r_sp8 = create("spider", "selftest_spider8", legs=8)
            errs = UI.verify("selftest_spider8")
            good = not errs and r_sp8["kind"] == "arachnid" and r_sp8["joints"] == 24 and r_sp8["roles_mapped"] == 24
            ok &= good
            print(
                f"{'OK  ' if good else 'FAIL'} selftest_spider8: kind={r_sp8['kind']} "
                f"joints={r_sp8['joints']} roles={r_sp8['roles_mapped']}/{r_sp8['roles_total']}"
            )
            for e in errs:
                print(f"       {e}")

            r_ch = create("chair", "selftest_chair", armrests=True, actuated=True)
            errs = UI.verify("selftest_chair")
            good = (
                not errs
                and r_ch["kind"] == "free"
                and r_ch["category"] == "object"
                and r_ch["bodies"] == 9
                and r_ch["joints"] == 8
                and r_ch["actuators"] == 8
                and r_ch["roles_mapped"] == 8
                and r_ch["zero_action"]["finite"]
            )
            ok &= good
            print(
                f"{'OK  ' if good else 'FAIL'} selftest_chair (jointed): kind={r_ch['kind']} "
                f"cat={r_ch['category']} joints={r_ch['joints']} act={r_ch['actuators']} mass={r_ch['mass_kg']} kg"
            )
            for e in errs:
                print(f"       {e}")

            r_ch_rigid = create("chair", "selftest_chair_rigid", armrests=False, actuated=False)
            errs = UI.verify("selftest_chair_rigid")
            good = (
                not errs
                and r_ch_rigid["kind"] == "free"
                and r_ch_rigid["category"] == "object"
                and r_ch_rigid["joints"] == 0
                and r_ch_rigid["actuators"] == 0
            )
            ok &= good
            print(
                f"{'OK  ' if good else 'FAIL'} selftest_chair_rigid: kind={r_ch_rigid['kind']} "
                f"cat={r_ch_rigid['category']} joints={r_ch_rigid['joints']} mass={r_ch_rigid['mass_kg']} kg"
            )
            for e in errs:
                print(f"       {e}")

            r_cab = create("cabinet", "selftest_cabinet", doors=2, actuated=True)
            errs = UI.verify("selftest_cabinet")
            good = not errs and r_cab["kind"] == "free" and r_cab["joints"] == 3 and r_cab["actuators"] == 3
            ok &= good
            print(
                f"{'OK  ' if good else 'FAIL'} selftest_cabinet: kind={r_cab['kind']} "
                f"joints={r_cab['joints']} act={r_cab['actuators']}"
            )
            for e in errs:
                print(f"       {e}")

            custom_xml = """<mujoco model="table_draft">
              <worldbody>
                <geom name="floor" type="plane" size="0 0 0.05"/>
                <body name="table" pos="0 0 0.1">
                  <inertial pos="0 0 0" mass="8.0" diaginertia="0.4 0.6 0.8"/>
                  <geom name="top" type="box" pos="0 0 0.35" size="0.5 0.3 0.02" rgba="0.55 0.38 0.22 1"/>
                  <geom name="leg1" type="cylinder" pos="0.4 0.22 0" size="0.025 0.35" rgba="0.42 0.28 0.16 1"/>
                  <geom name="leg2" type="cylinder" pos="-0.4 0.22 0" size="0.025 0.35" rgba="0.42 0.28 0.16 1"/>
                  <geom name="leg3" type="cylinder" pos="0.4 -0.22 0" size="0.025 0.35" rgba="0.42 0.28 0.16 1"/>
                  <geom name="leg4" type="cylinder" pos="-0.4 -0.22 0" size="0.025 0.35" rgba="0.42 0.28 0.16 1"/>
                </body>
              </worldbody>
            </mujoco>"""
            pv = preview_mjcf(custom_xml, cid="selftest_table", kind="free", category="object")
            good_pv = pv["ok"] and len(pv["geoms"]) == 5 and pv["bounds"]["min"][2] >= -0.005
            ok &= good_pv
            print(
                f"{'OK  ' if good_pv else 'FAIL'} preview_mjcf: geoms={len(pv['geoms'])} min_z={pv['bounds']['min'][2]}"
            )

            r_tbl = create(
                "custom",
                "selftest_table",
                mjcf_text=custom_xml,
                contract_kind="free",
                category="object",
                description="Simple wooden table",
            )
            errs = UI.verify("selftest_table")
            good = not errs and r_tbl["bodies"] == 1 and r_tbl["joints"] == 0
            ok &= good
            print(
                f"{'OK  ' if good else 'FAIL'} selftest_table (custom): "
                f"bodies={r_tbl['bodies']} joints={r_tbl['joints']}"
            )
            for e in errs:
                print(f"       {e}")

            bad_cases = (
                (
                    '<mujoco><include file="/etc/passwd"/><worldbody><body name="a"/></worldbody></mujoco>',
                    "include tag",
                ),
                (
                    '<mujoco><asset><mesh file="x.stl"/></asset>'
                    '<worldbody><body name="a"><geom type="mesh"/></body></worldbody></mujoco>',
                    "mesh file",
                ),
                (
                    '<mujoco><worldbody><body name="a"><geom type="box" size="0.1 0.1 0.1"/></body>'
                    '<body name="b"><geom type="box" size="0.1 0.1 0.1"/></body></worldbody></mujoco>',
                    "multiple root bodies",
                ),
            )
            for bad_xml, why in bad_cases:
                try:
                    preview_mjcf(bad_xml)
                    ok = False
                    print(f"FAIL {why} was accepted")
                except BadInput:
                    print(f"OK   {why} is refused")

            for bad, why in ((1, "too few worm segments"), (8, "too many worm segments")):
                try:
                    create("worm", "selftest_bad", segments=bad)
                    ok = False
                    print(f"FAIL {why} was accepted")
                except BadInput:
                    print(f"OK   {why} is refused")
        finally:
            L.CREATURES = real
    print("SELFTEST", "OK" if ok else "FAILED")
    return 0 if ok else 1


# ---------------------------------------------------------------- cli


def main(argv=None) -> int:
    import unite_import as UI

    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("kind", nargs="?", choices=KINDS, help="preset kind (worm, spider, chair, cabinet) or custom")
    ap.add_argument("--id", help="model id (lower-case); becomes creatures/<id>/")
    ap.add_argument("--segments", type=int, default=3, help=f"worm segments, {MIN_SEGMENTS}-{MAX_SEGMENTS} (default 3)")
    ap.add_argument("--legs", type=int, default=8, help="spider legs: 4, 6 or 8 (default 8)")
    ap.add_argument("--armrests", action="store_true", help="add armrests to a chair")
    ap.add_argument("--doors", type=int, default=2, help="cabinet doors: 1 or 2 (default 2)")
    ap.add_argument(
        "--passive",
        action="store_true",
        help="rigid/passive preset without motors (rigid chair or passive cabinet doors/drawer)",
    )
    ap.add_argument("--mjcf", type=Path, help="MJCF XML file for custom mode")
    ap.add_argument("--contract-kind", default="free", choices=CONTRACT_KINDS, help="archetype kind for custom mode")
    ap.add_argument("--category", default="auto", choices=CATEGORIES, help="creature or object")
    ap.add_argument("--description", help="plain-English description recorded in import.json")
    ap.add_argument("--ai-model", help="AI deployment name recorded in import.json")
    ap.add_argument("--morphology-id", type=int, help="morphology slot (default: the first free of 8)")
    ap.add_argument("--force", action="store_true", help="rebuild over an earlier model of the same id")
    ap.add_argument(
        "--preview-mjcf", type=Path, help="validate/compile an MJCF file and print 3D preview JSON (no save)"
    )
    ap.add_argument(
        "--preview-preset", choices=PRESET_KINDS, help="compile a built-in preset and print 3D preview JSON (no save)"
    )
    ap.add_argument(
        "--json",
        action="store_true",
        help='print one final JSON line {"ok", "id", "kind", ..., "warnings", "error"} for callers',
    )
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args(argv)

    if a.selftest:
        return selftest()

    if a.preview_mjcf or a.preview_preset:
        try:
            if a.preview_preset:
                xml, ckind, cat, _ = preset_xml(
                    a.preview_preset,
                    a.id or f"preview_{a.preview_preset}",
                    segments=a.segments,
                    legs=a.legs,
                    armrests=a.armrests,
                    doors=a.doors,
                    actuated=not a.passive,
                )
                out = preview_mjcf(xml, cid=a.id or f"preview_{a.preview_preset}", kind=ckind, category=cat)
            else:
                xml = a.preview_mjcf.read_text(encoding="utf-8")
                out = preview_mjcf(xml, cid=a.id or "preview", kind=a.contract_kind, category=a.category)
        except BadInput as e:
            out = {"ok": False, "error": str(e.msg), "warnings": []}
            if a.json:
                print(json.dumps(out), flush=True)
            else:
                print(f"BAD INPUT: {e.msg}", file=sys.stderr)
            return 2
        except Exception as e:  # noqa: BLE001
            out = {"ok": False, "error": f"{type(e).__name__}: {e}", "warnings": []}
            if a.json:
                print(json.dumps(out), flush=True)
            else:
                print(f"FAILED: {out['error']}", file=sys.stderr)
            return 1
        if a.json:
            print(json.dumps(out), flush=True)
        else:
            print(
                f"OK preview: {out['category']}/{out['kind']}, {out['bodies']} bodies, {out['joints']} joints, "
                f"{out['actuators']} actuators, {len(out['geoms'])} geoms, {out['mass_kg']} kg"
            )
        return 0

    result = {
        "ok": False,
        "id": a.id,
        "convention": "primitive",
        "kind": a.kind,
        "bodies": 0,
        "joints": 0,
        "roles_mapped": 0,
        "roles_total": 0,
        "mass_kg": 0.0,
        "height_m": 0.0,
        "out_dir": f"unite/creatures/{a.id}",
        "warnings": [],
        "error": None,
    }

    def finish(code: int) -> int:
        if a.json:
            print(json.dumps(result), flush=True)
        return code

    if not a.kind or not a.id:
        if a.json:
            result["error"] = "pass <kind> --id <id>, --preview-mjcf, --preview-preset, or --selftest"
            return finish(2)
        ap.error("pass <kind> --id <id>, --preview-mjcf, --preview-preset, or --selftest")
    try:
        mjcf_text = a.mjcf.read_text(encoding="utf-8") if a.mjcf else None
        r = create(
            a.kind,
            a.id,
            segments=a.segments,
            force=a.force,
            morphology_id=a.morphology_id,
            legs=a.legs,
            armrests=a.armrests,
            doors=a.doors,
            actuated=not a.passive,
            mjcf_text=mjcf_text,
            contract_kind=a.contract_kind,
            category=a.category,
            description=a.description,
            ai_model=a.ai_model,
        )
    except BadInput as e:
        result["error"] = str(e.msg)
        print(f"  BAD INPUT {e.msg}", file=sys.stderr)
        return finish(2)
    except (SystemExit, Exception) as e:  # noqa: BLE001 - any failure is reported, not raised
        result["error"] = f"{type(e).__name__}: {e}"
        print(f"  FAILED {result['error']}", file=sys.stderr)
        return finish(1)

    result.update({k: r[k] for k in ("kind", "bodies", "joints", "roles_mapped", "roles_total", "mass_kg", "height_m")})
    result["warnings"] = list(r["notes"])
    print(
        f"  {r['id']}: {r['category']}/{r['kind']}, {r['bodies']} bodies, {r['joints']} joints, roles "
        f"{r['roles_mapped']}/{r['roles_total']}, {r['mass_kg']} kg, no skin (primitive)"
    )
    _step("checks")
    UI.refresh_index()
    errs = UI.verify(a.id)
    for e in errs:
        print(f"  FAIL {e}")
    print("OK" if not errs else "FAILED")
    result["ok"] = not errs
    result["error"] = "; ".join(errs) or None
    return finish(0 if not errs else 1)


if __name__ == "__main__":
    sys.exit(main())
