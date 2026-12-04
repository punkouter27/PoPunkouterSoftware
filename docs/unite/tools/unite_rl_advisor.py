"""UNITE ML Training Advisor: Failure Replay Bank (#16), Convergence Predictor (#10), & UCB Tuner (#20).

Zero-dependency Python utilities that enhance UNITE training and workshop workflows without touching
UNITE contract hashes or plain-MLP ONNX exports:
  - FailureReplayBank: persists failed eval-corner initial states/disturbances with per-corner diversity.
  - predict_convergence: analyzes `train_log.csv` return, fall-rate & env_steps curves (R41-aware).
  - UcbTuner: Upper-Confidence-Bound bandit recommending PPO learning rate, entropy coef, and `action_rate` scale.
"""

from __future__ import annotations

import argparse
import csv
import json
import math
import random
from dataclasses import asdict, dataclass, fields
from pathlib import Path
from typing import Any

R41_RELEASE_ENV_STEPS = 10_000_000


@dataclass(frozen=True)
class FailureEpisode:
    corner: str
    creature: str
    fell_at_sec: float
    push_mps: float = 0.0
    slope_deg: float = 0.0
    rough_m: float = 0.0
    friction: float = 1.0
    seed: int = 0


_FAILURE_FIELDS = {f.name for f in fields(FailureEpisode)}


class FailureReplayBank:
    """Bounded prioritized episodic bank of hard eval failures (#16) with per-corner diversity."""

    def __init__(self, max_entries: int = 256) -> None:
        self.max_entries = max(1, max_entries)
        self.entries: list[FailureEpisode] = []

    def record(self, ep: FailureEpisode) -> None:
        # Deduplicate exact (corner, creature, seed) replays, keeping the harder (earlier-falling) record.
        key = (ep.corner, ep.creature, ep.seed)
        replaced = False
        for idx, existing in enumerate(self.entries):
            if (existing.corner, existing.creature, existing.seed) == key:
                if ep.fell_at_sec < existing.fell_at_sec:
                    self.entries[idx] = ep
                replaced = True
                break
        if not replaced:
            self.entries.append(ep)

        # Preserve per-corner diversity when capping capacity: round-robin hardest episodes per corner.
        if len(self.entries) > self.max_entries:
            by_corner: dict[str, list[FailureEpisode]] = {}
            for e in sorted(self.entries, key=lambda x: x.fell_at_sec):
                by_corner.setdefault(e.corner, []).append(e)
            corners = sorted(by_corner.keys(), key=lambda c: by_corner[c][0].fell_at_sec)
            kept: list[FailureEpisode] = []
            depth = 0
            while len(kept) < self.max_entries:
                added = False
                for c in corners:
                    if depth < len(by_corner[c]):
                        kept.append(by_corner[c][depth])
                        added = True
                        if len(kept) >= self.max_entries:
                            break
                if not added:
                    break
                depth += 1
            self.entries = sorted(kept, key=lambda x: x.fell_at_sec)

    def sample(self, k: int = 1, seed: int | None = None) -> list[FailureEpisode]:
        if not self.entries or k <= 0:
            return []
        rng = random.Random(seed)
        weights = [1.0 / max(0.25, e.fell_at_sec) for e in self.entries]
        return rng.choices(self.entries, weights=weights, k=k)

    def save(self, path: Path) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps([asdict(e) for e in self.entries], indent=2) + "\n", encoding="utf-8")

    @classmethod
    def load(cls, path: Path, max_entries: int = 256) -> FailureReplayBank:
        bank = cls(max_entries=max_entries)
        if path.is_file():
            data = json.loads(path.read_text(encoding="utf-8"))
            if isinstance(data, list):
                for row in data:
                    if not isinstance(row, dict):
                        continue
                    filtered = {k: v for k, v in row.items() if k in _FAILURE_FIELDS}
                    if {"corner", "creature", "fell_at_sec"}.issubset(filtered.keys()):
                        bank.record(FailureEpisode(**filtered))
        return bank


def predict_convergence(
    train_log_csv: str,
    target_falls_per_min: float = 1.0,
    min_env_steps: int = R41_RELEASE_ENV_STEPS,
) -> dict[str, Any]:
    """Analyze `train_log.csv` to estimate convergence velocity, plateau risk, and remaining iterations (#10)."""
    rows: list[tuple[int, float, float, int | None]] = []
    reader = csv.DictReader(train_log_csv.strip().splitlines())
    for r in reader:
        try:
            it = int(float(r["iter"]))
            ret = float(r["mean_return"])
            falls = float(r["fall_rate"])
            steps_raw = r.get("env_steps")
            env_steps = int(float(steps_raw)) if steps_raw not in (None, "") else None
            if not (math.isfinite(ret) and math.isfinite(falls)):
                continue
            rows.append((it, ret, falls, env_steps))
        except (KeyError, ValueError, TypeError):
            continue

    if len(rows) < 4:
        return {"ok": False, "status": "insufficient_data", "points": len(rows), "recommend_early_stop": False}

    half = len(rows) // 2
    early_ret = sum(r[1] for r in rows[:half]) / half
    late_ret = sum(r[1] for r in rows[half:]) / (len(rows) - half)
    early_falls = sum(r[2] for r in rows[:half]) / half
    late_falls = sum(r[2] for r in rows[half:]) / (len(rows) - half)

    cur_iter, cur_ret, cur_falls, cur_steps = rows[-1]
    span_iters = max(1, rows[-1][0] - rows[0][0])
    fall_slope = (late_falls - early_falls) / max(1.0, span_iters * 0.5)
    ret_gain = late_ret - early_ret
    r41_steps_met = cur_steps is None or cur_steps >= min_env_steps

    # Require the entire late half (not just one noisy tick) to sit below target_falls_per_min,
    # and require R41 release env_steps when logged so early warmup ticks never trigger false early-stop.
    if cur_falls <= target_falls_per_min and late_falls <= target_falls_per_min and ret_gain >= 0 and r41_steps_met:
        status = "converged"
        est_remaining: int | None = 0
    elif fall_slope < -1e-5 or (not r41_steps_met and ret_gain > 0):
        status = "improving"
        needed = max(0.0, cur_falls - target_falls_per_min)
        est_remaining = (
            int(min(50_000, math.ceil(needed / abs(fall_slope)))) if abs(fall_slope) > 1e-5 and needed > 0 else None
        )
    elif ret_gain < -0.5 and late_falls > early_falls + 1.0:
        status = "diverging"
        est_remaining = None
    else:
        status = "plateaued"
        est_remaining = None

    return {
        "ok": True,
        "status": status,
        "current_iter": cur_iter,
        "current_env_steps": cur_steps,
        "r41_steps_met": r41_steps_met,
        "current_return": round(cur_ret, 3),
        "current_falls_per_min": round(cur_falls, 3),
        "return_gain": round(ret_gain, 3),
        "estimated_remaining_iters": est_remaining,
        "recommend_early_stop": status in ("converged", "diverging"),
    }


@dataclass(frozen=True)
class HyperparamArm:
    name: str
    lr: float
    entropy_coef: float
    action_rate_scale: float


DEFAULT_ARMS: tuple[HyperparamArm, ...] = (
    HyperparamArm("balanced_default", 3e-4, 0.005, 1.0),
    HyperparamArm("cautious_r1", 1.5e-4, 0.002, 0.5),
    HyperparamArm("exploratory_loco", 5e-4, 0.010, 0.5),
    HyperparamArm("high_stiffness_refine", 1e-4, 0.001, 1.5),
)


class UcbTuner:
    """Upper-Confidence-Bound (UCB1) bandit selecting PPO & reward-scale presets from run outcomes (#20)."""

    def __init__(self, arms: tuple[HyperparamArm, ...] = DEFAULT_ARMS, explore_c: float = 1.25) -> None:
        if not arms:
            raise ValueError("UcbTuner requires at least one HyperparamArm.")
        names = [a.name for a in arms]
        if len(set(names)) != len(names):
            raise ValueError("UcbTuner arm names must be unique.")
        self.arms = arms
        self.explore_c = explore_c
        self.counts: dict[str, int] = {a.name: 0 for a in arms}
        self.sums: dict[str, float] = {a.name: 0.0 for a in arms}

    def observe(self, arm_name: str, corners_passed: int, total_corners: int = 10, falls_per_min: float = 0.0) -> None:
        if arm_name not in self.counts:
            raise ValueError(f"Unknown arm '{arm_name}'")
        pass_frac = max(0.0, min(1.0, corners_passed / max(1, total_corners)))
        fall_pen = min(0.35, max(0.0, falls_per_min) * 0.04)
        score = max(0.0, pass_frac - fall_pen)
        self.counts[arm_name] += 1
        self.sums[arm_name] += score

    def recommend(self) -> HyperparamArm:
        total = sum(self.counts.values())
        for a in self.arms:
            if self.counts[a.name] == 0:
                return a
        best = self.arms[0]
        best_ucb = -1.0
        for a in self.arms:
            n = self.counts[a.name]
            mean = self.sums[a.name] / n
            bonus = self.explore_c * math.sqrt(math.log(max(2, total)) / n)
            if mean + bonus > best_ucb:
                best_ucb = mean + bonus
                best = a
        return best


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Analyze a UNITE train_log.csv for convergence & early-stop advice.")
    ap.add_argument("train_log", type=Path)
    ap.add_argument("--min-env-steps", type=int, default=R41_RELEASE_ENV_STEPS)
    args = ap.parse_args(argv)
    res = predict_convergence(args.train_log.read_text(encoding="utf-8"), min_env_steps=args.min_env_steps)
    print(json.dumps(res, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
