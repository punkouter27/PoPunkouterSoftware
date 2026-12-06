"""UNITE Whole-Body Biomechanics, Cost of Transport, Support-Polygon & Gait Symmetry Analyzer (Item #10).

Zero-dependency pure-Python biomechanics analyzer for UNITE rollout frames, MCAP logs, or live MuJoCo
telemetry. Computes:
  1. Cost of Transport (CoT = mechanical energy / (mass * g * distance)),
  2. Exact 2D convex-hull support polygon (Andrew's monotone chain) and signed CoM/CoP stability margin (mm),
  3. Left/Right gait symmetry index (Robinson SI, 0% = symmetric, >25% = asymmetric limp),
  4. Cumulative gearbox torque-load RMS and high-impact foot-strike rate.
"""

from __future__ import annotations

import argparse
import json
import math
import sys
from collections.abc import Sequence
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any

G_ACCEL = 9.81
TOOLS_DIR = Path(__file__).resolve().parent


@dataclass(frozen=True)
class BiomechSummary:
    frames: int
    duration_s: float
    distance_m: float
    mechanical_energy_j: float
    cost_of_transport: float | None
    mean_power_w: float
    min_support_margin_mm: float
    mean_support_margin_mm: float
    gait_symmetry_pct: float | None
    rms_torque_ratio: float
    peak_torque_ratio: float
    impact_strikes_per_min: float
    flags: list[str]


def convex_hull_2d(points: Sequence[tuple[float, float]]) -> list[tuple[float, float]]:
    """Compute counter-clockwise 2D convex hull via Andrew's monotone chain."""
    pts = sorted(
        {(round(float(x), 6), round(float(y), 6)) for x, y in points if math.isfinite(x) and math.isfinite(y)}
    )
    if len(pts) <= 2:
        return pts

    def cross(o: tuple[float, float], a: tuple[float, float], b: tuple[float, float]) -> float:
        return (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0])

    lower: list[tuple[float, float]] = []
    for p in pts:
        while len(lower) >= 2 and cross(lower[-2], lower[-1], p) <= 0.0:
            lower.pop()
        lower.append(p)

    upper: list[tuple[float, float]] = []
    for p in reversed(pts):
        while len(upper) >= 2 and cross(upper[-2], upper[-1], p) <= 0.0:
            upper.pop()
        upper.append(p)

    return lower[:-1] + upper[:-1]


def _point_to_segment_dist(px: float, py: float, ax: float, ay: float, bx: float, by: float) -> float:
    dx, dy = bx - ax, by - ay
    l2 = dx * dx + dy * dy
    if l2 <= 1e-12:
        return math.hypot(px - ax, py - ay)
    t = max(0.0, min(1.0, ((px - ax) * dx + (py - ay) * dy) / l2))
    return math.hypot(px - (ax + t * dx), py - (ay + t * dy))


def support_polygon_margin_m(
    point_xy: tuple[float, float],
    contact_points_xy: Sequence[tuple[float, float]],
    foot_pad_m: float = 0.045,
) -> float:
    """Signed distance (m) from projected CoM/CoP to the 2D convex support polygon (+ inside, - outside).

    Single or collinear contacts are buffered by `foot_pad_m` to model finite sole patch radius.
    """
    if not contact_points_xy:
        return -0.25
    px, py = float(point_xy[0]), float(point_xy[1])
    if not (math.isfinite(px) and math.isfinite(py)):
        return -0.25

    hull = convex_hull_2d(contact_points_xy)
    n = len(hull)
    if n == 0:
        return -0.25
    if n == 1:
        return foot_pad_m - math.hypot(px - hull[0][0], py - hull[0][1])
    if n == 2:
        return foot_pad_m - _point_to_segment_dist(px, py, hull[0][0], hull[0][1], hull[1][0], hull[1][1])

    inside = True
    min_edge_dist = float("inf")
    for i in range(n):
        ax, ay = hull[i]
        bx, by = hull[(i + 1) % n]
        edge_cross = (bx - ax) * (py - ay) - (by - ay) * (px - ax)
        if edge_cross < 0.0:
            inside = False
        d = _point_to_segment_dist(px, py, ax, ay, bx, by)
        if d < min_edge_dist:
            min_edge_dist = d
    return min_edge_dist if inside else -min_edge_dist


def robinson_symmetry_index(left_load: float, right_load: float) -> float | None:
    """Robinson Symmetry Index (%): 0 = identical, higher = more asymmetric."""
    l_val = max(0.0, float(left_load))
    r_val = max(0.0, float(right_load))
    denom = 0.5 * (l_val + r_val)
    if denom <= 1e-6:
        return None
    return abs(l_val - r_val) / denom * 100.0


def pair_left_right_indices(role_names: Sequence[str]) -> list[tuple[int, int]]:
    """Match `left_*` / `right_*` or `l_*` / `r_*` role indices for gait symmetry analysis."""
    by_name = {name.lower(): idx for idx, name in enumerate(role_names)}
    pairs: list[tuple[int, int]] = []
    seen: set[int] = set()
    for name, idx in by_name.items():
        if idx in seen:
            continue
        mirror: str | None = None
        if name.startswith("left_"):
            mirror = "right_" + name[5:]
        elif name.startswith("l_"):
            mirror = "r_" + name[2:]
        elif "_left_" in name:
            mirror = name.replace("_left_", "_right_", 1)
        if mirror and mirror in by_name and by_name[mirror] != idx:
            j = by_name[mirror]
            pairs.append((idx, j))
            seen.add(idx)
            seen.add(j)
    return pairs


def analyze_rollout(
    frames: Sequence[dict[str, Any]],
    *,
    total_mass_kg: float = 25.0,
    role_names: Sequence[str] | None = None,
    dt_fallback_s: float = 0.02,
) -> BiomechSummary:
    """Analyze a sequence of rollout frames into whole-body biomechanics metrics.

    Each frame may supply:
      - `time` (float, s)
      - `com` ([x, y, z]) or `qpos` ([x, y, z, ...])
      - `contacts` (list of `{px, py, pz, fn}`)
      - `joint_torques` / `jointTorques` (list of Nm) and `joint_vels` / `jointVels` (list of rad/s)
      - `joint_torque_ratios` / `jointTorqueRatios` (list of 0..1+ normalized ratios)
      - `peakTorqueRatio` / `peak_torque_ratio` (float)
    """
    if not frames:
        return BiomechSummary(
            frames=0,
            duration_s=0.0,
            distance_m=0.0,
            mechanical_energy_j=0.0,
            cost_of_transport=None,
            mean_power_w=0.0,
            min_support_margin_mm=0.0,
            mean_support_margin_mm=0.0,
            gait_symmetry_pct=None,
            rms_torque_ratio=0.0,
            peak_torque_ratio=0.0,
            impact_strikes_per_min=0.0,
            flags=["No frames recorded."],
        )

    mass = max(0.5, float(total_mass_kg))
    lr_pairs = pair_left_right_indices(role_names) if role_names else []

    energy_j = 0.0
    distance_m = 0.0
    prev_xy: tuple[float, float] | None = None
    prev_t: float | None = None
    margins_mm: list[float] = []
    torque_sq_sum = 0.0
    torque_sq_n = 0
    peak_torque = 0.0
    left_sum = 0.0
    right_sum = 0.0
    prev_contacts = 0
    impact_strikes = 0
    first_t = float(frames[0].get("time", 0.0))
    last_t = first_t

    for frame in frames:
        t = float(frame.get("time", (prev_t + dt_fallback_s) if prev_t is not None else 0.0))
        dt = max(1e-4, min(0.25, t - prev_t)) if prev_t is not None else dt_fallback_s
        prev_t = t
        last_t = t

        com = frame.get("com")
        qpos = frame.get("qpos")
        xy: tuple[float, float] | None = None
        if isinstance(com, Sequence) and len(com) >= 2:
            xy = (float(com[0]), float(com[1]))
        elif isinstance(qpos, Sequence) and len(qpos) >= 2:
            xy = (float(qpos[0]), float(qpos[1]))

        if xy is not None and math.isfinite(xy[0]) and math.isfinite(xy[1]):
            if prev_xy is not None:
                distance_m += math.hypot(xy[0] - prev_xy[0], xy[1] - prev_xy[1])
            prev_xy = xy

        contacts_raw = frame.get("contacts") or []
        c_pts: list[tuple[float, float]] = []
        high_fn = False
        for c in contacts_raw:
            if isinstance(c, dict) and "px" in c and "py" in c:
                c_pts.append((float(c["px"]), float(c["py"])))
                if float(c.get("fn", 0.0)) > 1.35 * mass * G_ACCEL:
                    high_fn = True
        if len(c_pts) > prev_contacts and (high_fn or prev_contacts == 0):
            impact_strikes += 1
        prev_contacts = len(c_pts)

        if xy is not None and c_pts:
            margins_mm.append(support_polygon_margin_m(xy, c_pts) * 1000.0)

        torques = frame.get("joint_torques") or frame.get("jointTorques")
        vels = frame.get("joint_vels") or frame.get("jointVels")
        if isinstance(torques, Sequence) and isinstance(vels, Sequence):
            m = min(len(torques), len(vels))
            step_power = 0.0
            for i in range(m):
                p_i = abs(float(torques[i]) * float(vels[i]))
                if math.isfinite(p_i):
                    step_power += p_i
            energy_j += step_power * dt

        ratios = frame.get("joint_torque_ratios") or frame.get("jointTorqueRatios")
        if isinstance(ratios, Sequence) and len(ratios) > 0:
            for r in ratios:
                rv = abs(float(r))
                if math.isfinite(rv):
                    torque_sq_sum += rv * rv
                    torque_sq_n += 1
                    if rv > peak_torque:
                        peak_torque = rv
            for li, ri in lr_pairs:
                if li < len(ratios) and ri < len(ratios):
                    left_sum += abs(float(ratios[li]))
                    right_sum += abs(float(ratios[ri]))
        else:
            pt = abs(float(frame.get("peakTorqueRatio", frame.get("peak_torque_ratio", 0.0))))
            if math.isfinite(pt):
                torque_sq_sum += pt * pt
                torque_sq_n += 1
                if pt > peak_torque:
                    peak_torque = pt

    duration_s = max(dt_fallback_s, last_t - first_t)
    cot: float | None = None
    if distance_m >= 0.25 and energy_j > 0.0:
        cot = energy_j / (mass * G_ACCEL * distance_m)

    mean_power = energy_j / duration_s
    min_margin = min(margins_mm) if margins_mm else 0.0
    mean_margin = (sum(margins_mm) / len(margins_mm)) if margins_mm else 0.0
    sym = robinson_symmetry_index(left_sum, right_sum) if lr_pairs else None
    rms_torque = math.sqrt(torque_sq_sum / torque_sq_n) if torque_sq_n > 0 else 0.0
    strikes_per_min = impact_strikes / (duration_s / 60.0)

    flags: list[str] = []
    if peak_torque > 0.90:
        flags.append(f"Peak actuator torque {peak_torque * 100:.0f}% exceeds UNITE 90% R40 limit.")
    if cot is not None and cot > 2.5:
        flags.append(f"High Cost of Transport ({cot:.2f}): policy is spending excess mechanical energy.")
    if sym is not None and sym > 25.0:
        flags.append(f"Asymmetric gait detected (Robinson SI {sym:.1f}% > 25%).")
    if margins_mm and min_margin < -15.0:
        flags.append(f"CoM exited support polygon by {-min_margin:.0f} mm.")
    if not flags:
        flags.append("Biomechanics within nominal efficiency and stability bounds.")

    return BiomechSummary(
        frames=len(frames),
        duration_s=round(duration_s, 3),
        distance_m=round(distance_m, 3),
        mechanical_energy_j=round(energy_j, 2),
        cost_of_transport=round(cot, 3) if cot is not None else None,
        mean_power_w=round(mean_power, 2),
        min_support_margin_mm=round(min_margin, 1),
        mean_support_margin_mm=round(mean_margin, 1),
        gait_symmetry_pct=round(sym, 1) if sym is not None else None,
        rms_torque_ratio=round(rms_torque, 3),
        peak_torque_ratio=round(peak_torque, 3),
        impact_strikes_per_min=round(strikes_per_min, 1),
        flags=flags,
    )


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Analyze whole-body biomechanics from a UNITE MCAP recording.")
    parser.add_argument("--mcap", type=Path, help="Input .mcap file recorded by unite-mcap.js or unite_mcap.py")
    parser.add_argument("--mass-kg", type=float, default=25.0, help="Creature total mass in kg (default: 25.0)")
    parser.add_argument("--selftest", action="store_true", help="Run built-in synthetic biomechanics verification")
    args = parser.parse_args(argv)

    if args.selftest:
        synthetic = [
            {
                "time": i * 0.02,
                "com": [i * 0.02, 0.0, 0.78],
                "contacts": [
                    {"px": i * 0.02 - 0.06, "py": -0.09, "fn": 120.0},
                    {"px": i * 0.02 + 0.06, "py": 0.09, "fn": 125.0},
                ],
                "joint_torques": [8.0, 8.2, 4.0, 4.1],
                "joint_vels": [1.0, 1.0, 0.5, 0.5],
                "joint_torque_ratios": [0.35, 0.36, 0.20, 0.21],
            }
            for i in range(60)
        ]
        summary = analyze_rollout(
            synthetic,
            total_mass_kg=25.0,
            role_names=["left_hip_pitch", "right_hip_pitch", "left_knee", "right_knee"],
        )
        print(json.dumps(asdict(summary), indent=2))
        return 0

    if not args.mcap:
        parser.error("Provide --mcap <path> or --selftest.")

    if str(TOOLS_DIR) not in sys.path:
        sys.path.insert(0, str(TOOLS_DIR))
    import unite_mcap

    frames = unite_mcap.decode_mcap(args.mcap.read_bytes())
    summary = analyze_rollout(frames, total_mass_kg=args.mass_kg)
    print(json.dumps(asdict(summary), indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
