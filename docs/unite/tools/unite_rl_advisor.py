"""UNITE ML Training Advisor: Failure Replay Bank (#16), Convergence Predictor (#10), & UCB Tuner (#20).

Zero-dependency Python utilities that enhance UNITE training and workshop workflows without touching
UNITE contract hashes or plain-MLP ONNX exports:
  - FailureReplayBank: persists failed eval-corner initial states/disturbances for prioritized replay resets.
  - predict_convergence: analyzes `train_log.csv` return & fall-rate curves to predict remaining iters / early stop.
  - UcbTuner: Upper-Confidence-Bound bandit recommending PPO learning rate, entropy coef, and reward presets.
"""

from __future__ import annotations

import argparse
import csv
import json
import math
import random
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any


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


class FailureReplayBank:
    """Bounded prioritized episodic bank of hard eval failures (#16) sampled during training resets."""

    def __init__(self, max_entries: int = 256) -> None:
        self.max_entries = max(1, max_entries)
        self.entries: list[FailureEpisode] = []

    def record(self, ep: FailureEpisode) -> None:
        self.entries.append(ep)
        # Keep the earliest-falling (hardest) episodes if capacity is exceeded
        if len(self.entries) > self.max_entries:
            self.entries.sort(key=lambda e: e.fell_at_sec)
            self.entries = self.entries[: self.max_entries]

    def sample(self, k: int = 1, seed: int | None = None) -> list[FailureEpisode]:
        if not self.entries or k <= 0:
            return []
        rng = random.Random(seed)
        # Weight inversely by survival time so early catastrophic failures replay more often
        weights = [1.0 / max(0.25, e.fell_at_sec) for e in self.entries]
        return rng.choices(self.entries, weights=weights, k=k)

    def save(self, path: Path) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps([asdict(e) for e in self.entries], indent=2) + "\n", encoding="utf-8")

    @classmethod
    def load(cls, path: Path, max_entries: int = 256) -> FailureReplayBank:
        bank = cls(max_entries=max_entries)
        if path.is_file():
            for row in json.loads(path.read_text(encoding="utf-8")):
                bank.record(FailureEpisode(**row))
        return bank


def predict_convergence(train_log_csv: str, target_falls_per_min: float = 1.0) -> dict[str, Any]:
    """Analyze `train_log.csv` to estimate convergence velocity, plateau risk, and remaining iterations (#10)."""
    rows: list[tuple[int, float, float]] = []
    reader = csv.DictReader(train_log_csv.strip().splitlines())
    for r in reader:
        try:
            it = int(float(r["iter"]))
            ret = float(r["mean_return"])
            falls = float(r["fall_rate"])
            rows.append((it, ret, falls))
        except (KeyError, ValueError, TypeError):
            continue

    if len(rows) < 4:
        return {"ok": False, "status": "insufficient_data", "points": len(rows)}

    half = len(rows) // 2
    early_ret = sum(r[1] for r in rows[:half]) / half
    late_ret = sum(r[1] for r in rows[half:]) / (len(rows) - half)
    early_falls = sum(r[2] for r in rows[:half]) / half
    late_falls = sum(r[2] for r in rows[half:]) / (len(rows) - half)

    cur_iter, cur_ret, cur_falls = rows[-1]
    span_iters = max(1, rows[-1][0] - rows[0][0])
    fall_slope = (late_falls - early_falls) / max(1.0, span_iters * 0.5)
    ret_gain = late_ret - early_ret

    if cur_falls <= target_falls_per_min and ret_gain >= 0:
        status = "converged"
        est_remaining = 0
    elif fall_slope < -1e-5:
        status = "improving"
        needed = max(0.0, cur_falls - target_falls_per_min)
        est_remaining = int(min(50_000, math.ceil(needed / abs(fall_slope))))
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
    action_smooth_weight: float


DEFAULT_ARMS: tuple[HyperparamArm, ...] = (
    HyperparamArm("balanced_default", 3e-4, 0.005, 0.02),
    HyperparamArm("cautious_r1", 1.5e-4, 0.003, 0.06),
    HyperparamArm("exploratory_loco", 5e-4, 0.012, 0.015),
    HyperparamArm("high_stiffness_refine", 1e-4, 0.001, 0.08),
)


class UcbTuner:
    """Upper-Confidence-Bound (UCB1) bandit selecting PPO & reward-smoothing presets from run outcomes (#20)."""

    def __init__(self, arms: tuple[HyperparamArm, ...] = DEFAULT_ARMS, explore_c: float = 1.25) -> None:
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
    args = ap.parse_args(argv)
    print(json.dumps(predict_convergence(args.train_log.read_text(encoding="utf-8")), indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
