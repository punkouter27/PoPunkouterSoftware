"""UNITE 131-Observation Policy Saliency & Sim-to-Real Sensitivity Probe (Item #17).

Computes finite-difference Jacobian sensitivity ||d(action) / d(obs_i)||_2 over the canonical UNITE v1
131-float role-ordered observation vector on any unmodified plain-MLP ONNX policy (R9-compliant,
zero graph changes). Groups attribution across the 9 standard UNITE observation slots and emits
automated sim-to-real sensitivity diagnostics (e.g., over-reliance on noisy gyro or joint velocities).
"""

from __future__ import annotations

import argparse
import json
import math
from collections.abc import Callable, Sequence
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any

UNITE_V1_OBS_SLOTS: tuple[tuple[str, int, int], ...] = (
    ("joint_pos_rel", 0, 28),
    ("joint_vel", 28, 56),
    ("prev_action", 56, 84),
    ("base_ang_vel", 84, 87),
    ("projected_gravity", 87, 90),
    ("velocity_commands", 90, 93),
    ("gait_phase", 93, 95),
    ("role_mask", 95, 123),
    ("morphology_onehot", 123, 131),
)
UNITE_V1_OBS_DIM = 131


@dataclass(frozen=True)
class SlotAttribution:
    slot: str
    start: int
    end: int
    total_sensitivity: float
    share_pct: float
    peak_index: int
    peak_sensitivity: float


@dataclass(frozen=True)
class SaliencyReport:
    obs_dim: int
    action_dim: int
    epsilon: float
    total_jacobian_norm: float
    slots: list[SlotAttribution]
    top_indices: list[dict[str, Any]]
    warnings: list[str]


def _l2_diff(a: Sequence[float], b: Sequence[float]) -> float:
    total = 0.0
    for x, y in zip(a, b, strict=False):
        d = float(x) - float(y)
        if math.isfinite(d):
            total += d * d
    return math.sqrt(total)


def slot_name_for_index(idx: int, slots: Sequence[tuple[str, int, int]] = UNITE_V1_OBS_SLOTS) -> str:
    for name, start, end in slots:
        if start <= idx < end:
            return name
    return "extra"


def compute_policy_saliency(
    policy_fn: Callable[[list[float]], Sequence[float]],
    obs: Sequence[float],
    *,
    epsilon: float = 0.02,
    slots: Sequence[tuple[str, int, int]] = UNITE_V1_OBS_SLOTS,
    top_k: int = 6,
) -> SaliencyReport:
    """Compute central-difference input-to-action Jacobian sensitivity over `obs`."""
    if epsilon <= 0.0 or not math.isfinite(epsilon):
        raise ValueError("epsilon must be a positive finite number.")
    base_obs = [float(v) for v in obs]
    obs_dim = len(base_obs)
    if obs_dim == 0:
        raise ValueError("obs must be non-empty.")

    base_act = list(policy_fn(base_obs))
    act_dim = len(base_act)
    sens = [0.0] * obs_dim
    inv_2eps = 1.0 / (2.0 * epsilon)

    work = list(base_obs)
    for i in range(obs_dim):
        orig = work[i]
        work[i] = orig + epsilon
        plus = policy_fn(work)
        work[i] = orig - epsilon
        minus = policy_fn(work)
        work[i] = orig
        sens[i] = _l2_diff(plus, minus) * inv_2eps

    total_norm = sum(sens)
    denom = total_norm if total_norm > 1e-9 else 1.0

    slot_results: list[SlotAttribution] = []
    for name, start, end in slots:
        hi = min(end, obs_dim)
        if start >= hi:
            continue
        sub = sens[start:hi]
        slot_sum = sum(sub)
        peak_offset = max(range(len(sub)), key=lambda k: sub[k])
        slot_results.append(
            SlotAttribution(
                slot=name,
                start=start,
                end=hi,
                total_sensitivity=round(slot_sum, 4),
                share_pct=round((slot_sum / denom) * 100.0, 2),
                peak_index=start + peak_offset,
                peak_sensitivity=round(sub[peak_offset], 4),
            )
        )

    slot_results.sort(key=lambda s: s.share_pct, reverse=True)
    ranked_indices = sorted(range(obs_dim), key=lambda i: sens[i], reverse=True)[: max(1, top_k)]
    top_indices = [
        {
            "index": i,
            "slot": slot_name_for_index(i, slots),
            "sensitivity": round(sens[i], 4),
            "share_pct": round((sens[i] / denom) * 100.0, 2),
        }
        for i in ranked_indices
    ]

    share_by_slot = {s.slot: s.share_pct for s in slot_results}
    warnings: list[str] = []
    vel_share = share_by_slot.get("joint_vel", 0.0) + share_by_slot.get("base_ang_vel", 0.0)
    if vel_share > 55.0:
        warnings.append(
            f"High velocity-sensor sensitivity ({vel_share:.1f}% across joint_vel + base_ang_vel): "
            "increase R37 sensor noise DR to prevent hardware chatter."
        )
    if share_by_slot.get("prev_action", 0.0) > 45.0:
        warnings.append(
            f"Heavy prev_action reliance ({share_by_slot['prev_action']:.1f}%): "
            "policy may oscillate under latency_max (25 ms)."
        )
    if share_by_slot.get("projected_gravity", 0.0) < 3.0 and obs_dim >= 90:
        warnings.append("Low projected_gravity attribution (< 3%): verify slope and tilt balance robustness.")
    if total_norm <= 1e-6:
        warnings.append("Near-zero policy gradient: policy outputs appear saturated or constant.")
    if not warnings:
        warnings.append("Observation attribution is balanced across proprioception and orientation channels.")

    return SaliencyReport(
        obs_dim=obs_dim,
        action_dim=act_dim,
        epsilon=epsilon,
        total_jacobian_norm=round(total_norm, 4),
        slots=slot_results,
        top_indices=top_indices,
        warnings=warnings,
    )


def probe_onnx_policy(onnx_path: Path, obs: Sequence[float] | None = None, *, epsilon: float = 0.02) -> SaliencyReport:
    """Run finite-difference saliency directly on an exported UNITE `.onnx` file via onnxruntime."""
    import numpy as np
    import onnxruntime as ort

    sess = ort.InferenceSession(str(onnx_path), providers=["CPUExecutionProvider"])
    in_meta = sess.get_inputs()[0]
    in_name = in_meta.name
    out_name = sess.get_outputs()[0].name
    in_dim = int(in_meta.shape[-1]) if isinstance(in_meta.shape[-1], int) else UNITE_V1_OBS_DIM
    base = list(obs) if obs is not None else [0.0] * in_dim

    def run(vec: list[float]) -> list[float]:
        arr = np.asarray([vec], dtype=np.float32)
        out = sess.run([out_name], {in_name: arr})[0]
        return [float(v) for v in out[0]]

    return compute_policy_saliency(run, base, epsilon=epsilon)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Compute 131-observation policy saliency on a UNITE ONNX brain.")
    parser.add_argument("--onnx", type=Path, help="Path to plain-MLP policy.onnx")
    parser.add_argument("--eps", type=float, default=0.02, help="Central-difference perturbation epsilon")
    parser.add_argument("--selftest", action="store_true", help="Run synthetic linear-policy self-test")
    args = parser.parse_args(argv)

    if args.selftest:
        # Synthetic policy sensitive to projected_gravity (87..90) and joint_pos_rel (0..4)
        def synthetic(v: list[float]) -> list[float]:
            return [2.0 * v[87] + 1.5 * v[88] + 0.8 * v[0], -1.2 * v[89] + 0.5 * v[1] + 0.2 * v[28]]

        rep = compute_policy_saliency(synthetic, [0.0] * UNITE_V1_OBS_DIM, epsilon=args.eps)
        print(json.dumps(asdict(rep), indent=2))
        return 0

    if not args.onnx:
        parser.error("Provide --onnx <policy.onnx> or --selftest.")

    rep = probe_onnx_policy(args.onnx, epsilon=args.eps)
    print(json.dumps(asdict(rep), indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
