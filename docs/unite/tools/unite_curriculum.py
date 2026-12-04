"""UNITE GPU/Warp Adaptive Domain-Randomization Curriculum Module.

Provides a deterministic per-environment difficulty scheduler that ramps real-Earth v2 envelope disturbances
(floor friction, payload mass, push velocity, slope angle, terrain roughness, action latency, sensor noise)
from 0.0 -> 1.0 as survival rate crosses configurable promotion thresholds.

When NVIDIA `warp` is installed (local GPU Warp trainer), exposes a compiled `@wp.kernel` tensor updater
to keep curriculum updates 100% resident in VRAM without CPU-GPU synchronization stalls.
"""

from __future__ import annotations

import json
from dataclasses import asdict, dataclass
from typing import Any


@dataclass
class CurriculumConfig:
    initial_scale: float = 0.15
    min_scale: float = 0.0
    max_scale: float = 1.0
    promote_survival: float = 0.80
    demote_survival: float = 0.35
    step_up: float = 0.08
    step_down: float = 0.05
    ema_alpha: float = 0.15


class AdaptiveCurriculum:
    """Tracks per-env survival EMA and maps difficulty scale -> concrete real-Earth v2 envelope bounds."""

    def __init__(self, num_envs: int, config: CurriculumConfig | None = None) -> None:
        if num_envs < 1:
            raise ValueError("num_envs must be >= 1")
        self.num_envs = num_envs
        self.cfg = config or CurriculumConfig()
        self.scales: list[float] = [self.cfg.initial_scale] * num_envs
        self.survival_ema: list[float] = [0.5] * num_envs
        self.updates: int = 0

    def update(self, survived_flags: list[bool] | list[float]) -> dict[str, float]:
        """Update per-environment difficulty scales after a rollout batch."""
        if len(survived_flags) != self.num_envs:
            raise ValueError(f"Expected {self.num_envs} survival flags, got {len(survived_flags)}")
        a = self.cfg.ema_alpha
        promoted = 0
        demoted = 0
        for i, flag in enumerate(survived_flags):
            s_val = 1.0 if float(flag) >= 0.5 else 0.0
            ema = (1.0 - a) * self.survival_ema[i] + a * s_val
            self.survival_ema[i] = ema
            cur = self.scales[i]
            if ema >= self.cfg.promote_survival:
                cur = min(self.cfg.max_scale, cur + self.cfg.step_up)
                promoted += 1
            elif ema <= self.cfg.demote_survival:
                cur = max(self.cfg.min_scale, cur - self.cfg.step_down)
                demoted += 1
            self.scales[i] = cur
        self.updates += 1
        return {
            "mean_scale": self.mean_scale,
            "min_scale": min(self.scales),
            "max_scale": max(self.scales),
            "promoted_frac": promoted / self.num_envs,
            "demoted_frac": demoted / self.num_envs,
        }

    @property
    def mean_scale(self) -> float:
        return sum(self.scales) / self.num_envs

    def envelope_for_scale(self, scale: float) -> dict[str, Any]:
        """Interpolate real-Earth v2 envelope disturbance ranges for a difficulty scalar in [0, 1]."""
        s = max(0.0, min(1.0, float(scale)))
        return {
            "dr_scale": round(s, 4),
            "floor_friction": [round(1.0 - 0.7 * s, 3), round(1.0 + 0.5 * s, 3)],
            "payload_kg": [round(-1.0 * s, 3), round(3.0 * s, 3)],
            "push_max_mps": round(0.8 * s, 3),
            "slope_max_deg": round(8.0 * s, 2),
            "rough_max_m": round(0.03 * s, 4),
            "action_latency_ms": round(25.0 * s, 2),
            "sensor_noise_scale": round(s, 3),
        }

    def summary(self) -> dict[str, Any]:
        return {
            "config": asdict(self.cfg),
            "num_envs": self.num_envs,
            "updates": self.updates,
            "mean_scale": round(self.mean_scale, 4),
            "active_envelope": self.envelope_for_scale(self.mean_scale),
        }


@dataclass(frozen=True)
class CurriculumStage:
    index: int
    name: str
    dr_scale: float
    r1_hardware_fidelity: bool
    promote_survival: float
    min_iters: int
    description: str


STAGES: tuple[CurriculumStage, ...] = (
    CurriculumStage(0, "nominal_stand", 0.0, False, 0.90, 50, "Nominal Earth stand & posture regularization"),
    CurriculumStage(1, "flat_commands", 0.25, False, 0.85, 100, "Velocity command tracking & gait symmetry"),
    CurriculumStage(2, "dynamic_disturbances", 0.65, False, 0.82, 150, "Pushes, payload mass, motor scale & latency"),
    CurriculumStage(3, "real_earth_v2", 1.0, False, 0.80, 200, "Full R37 real-Earth v2 envelope (all 10 corners)"),
    CurriculumStage(4, "r43_hardware_polish", 1.0, True, 0.85, 150, "Additive Unitree R1 BEMF, backlash & thermal"),
)


class StagedCurriculum:
    """5-stage gated UNITE curriculum engine (#19). Stage 3 always matches the full unmodified R37 envelope."""

    def __init__(self, start_stage: int = 0, include_r43_stage: bool = True) -> None:
        max_stage = 4 if include_r43_stage else 3
        self.max_stage = max_stage
        self.stage_index = max(0, min(max_stage, start_stage))
        self.iters_in_stage = 0
        self.history: list[dict[str, Any]] = []

    @property
    def stage(self) -> CurriculumStage:
        return STAGES[self.stage_index]

    def step(self, survival_rate: float, falls_per_min: float = 0.0) -> dict[str, Any]:
        """Advance iteration counter and promote to next stage once stability & min_iters gates pass."""
        self.iters_in_stage += 1
        st = self.stage
        promoted = False
        if (
            self.stage_index < self.max_stage
            and self.iters_in_stage >= st.min_iters
            and survival_rate >= st.promote_survival
            and falls_per_min <= 2.0
        ):
            self.history.append({"completed_stage": st.name, "iters": self.iters_in_stage, "survival": survival_rate})
            self.stage_index += 1
            self.iters_in_stage = 0
            promoted = True
        cur = self.stage
        return {
            "promoted": promoted,
            "stage_index": cur.index,
            "stage_name": cur.name,
            "dr_scale": cur.dr_scale,
            "r1_hardware_fidelity": cur.r1_hardware_fidelity,
            "iters_in_stage": self.iters_in_stage,
        }


def warp_available() -> bool:
    try:
        import warp  # noqa: F401

        return True
    except Exception:
        return False


def build_warp_curriculum_kernel() -> Any:
    """Return a compiled NVIDIA Warp `@wp.kernel` for in-VRAM curriculum stepping (or None if Warp absent)."""
    if not warp_available():
        return None
    import warp as wp

    @wp.kernel
    def step_curriculum_kernel(
        survived: wp.array(dtype=wp.float32),
        ema: wp.array(dtype=wp.float32),
        scale: wp.array(dtype=wp.float32),
        alpha: float,
        promote_th: float,
        demote_th: float,
        step_up: float,
        step_down: float,
    ):
        tid = wp.tid()
        e = (1.0 - alpha) * ema[tid] + alpha * survived[tid]
        ema[tid] = e
        s = scale[tid]
        if e >= promote_th:
            s = wp.min(1.0, s + step_up)
        elif e <= demote_th:
            s = wp.max(0.0, s - step_down)
        scale[tid] = s

    return step_curriculum_kernel


if __name__ == "__main__":
    cur = AdaptiveCurriculum(num_envs=8)
    for _ in range(5):
        cur.update([True] * 8)
    print(json.dumps({**cur.summary(), "warp_available": warp_available()}, indent=2))
