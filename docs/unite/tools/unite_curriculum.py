"""UNITE GPU/Warp Adaptive Domain-Randomization Curriculum Module (UNITE v3.2).

Provides a deterministic per-environment difficulty scheduler that ramps real-Earth v3 envelope disturbances
(`docs/unite/training-envelope.json`) from 0.0 -> 1.0 as survival rate crosses configurable promotion thresholds.

When NVIDIA `warp` is installed (local GPU Warp trainer), exposes a compiled `@wp.kernel` tensor updater
to keep curriculum updates 100% resident in VRAM without CPU-GPU synchronization stalls.
"""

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

    def __post_init__(self) -> None:
        if not (0.0 <= self.min_scale <= self.initial_scale <= self.max_scale <= 1.0):
            raise ValueError("Require 0 <= min_scale <= initial_scale <= max_scale <= 1")
        if not (0.0 <= self.demote_survival < self.promote_survival <= 1.0):
            raise ValueError("Require 0 <= demote_survival < promote_survival <= 1")
        if not (0.0 < self.ema_alpha <= 1.0):
            raise ValueError("Require 0 < ema_alpha <= 1")
        if self.step_up <= 0.0 or self.step_down <= 0.0:
            raise ValueError("step_up and step_down must be > 0")


class AdaptiveCurriculum:
    """Tracks per-env survival EMA and maps difficulty scale -> concrete real-Earth v3 envelope bounds."""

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
        """Interpolate UNITE real-Earth v3 (`training-envelope.json`) disturbance ranges for a scalar in [0, 1]."""
        s = max(0.0, min(1.0, float(scale)))
        return {
            "envelope_version": 3,
            "dr_scale": round(s, 4),
            "floor_friction": [round(0.8 - 0.5 * s, 3), round(0.8 + 0.7 * s, 3)],
            "body_mass_scale": [round(1.0 - 0.15 * s, 3), round(1.0 + 0.15 * s, 3)],
            "base_payload_mass_frac": [round(-0.05 * s, 4), round(0.15 * s, 4)],
            "com_offset_m": [round(-0.04 * s, 4), round(0.04 * s, 4)],
            "motor_strength_scale": [round(1.0 - 0.15 * s, 3), round(1.0 + 0.15 * s, 3)],
            "kp_scale": [round(1.0 - 0.15 * s, 3), round(1.0 + 0.15 * s, 3)],
            "kd_scale": [round(1.0 - 0.15 * s, 3), round(1.0 + 0.15 * s, 3)],
            "joint_friction_scale": [round(1.0 - 0.5 * s, 3), round(1.0 + 0.5 * s, 3)],
            "armature_scale": [round(1.0 - 0.2 * s, 3), round(1.0 + 0.2 * s, 3)],
            "joint_offset_rad": [round(-0.02 * s, 4), round(0.02 * s, 4)],
            "action_latency_ms": [0.0, round(25.0 * s, 2)],
            "push_max_mps": [0.0, round(0.8 * s, 3)],
            "terrain_slope_max_deg": [0.0, round(8.0 * s, 2)],
            "terrain_rough_max_m": [0.0, round(0.03 * s, 4)],
            "imu_gyro_bias_rad_s": [0.0, round(0.05 * s, 4)],
            "obs_noise_scale": round(s, 3),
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
    CurriculumStage(2, "dynamic_disturbances", 0.65, False, 0.82, 150, "Pushes, payload frac, motor scale & latency"),
    CurriculumStage(3, "real_earth_v3", 1.0, False, 0.80, 200, "Full R37 real-Earth v3 envelope (all 10 corners)"),
    CurriculumStage(4, "r43_hardware_polish", 1.0, True, 0.85, 150, "Additive hardware BEMF, backlash & thermal"),
)


class StagedCurriculum:
    """5-stage gated UNITE curriculum engine. Stage 3 matches full R37; Stage 4 is hardware-only (R21/R43)."""

    def __init__(
        self,
        start_stage: int = 0,
        include_r43_stage: bool = False,
        demote_survival: float = 0.35,
    ) -> None:
        max_stage = 4 if include_r43_stage else 3
        self.max_stage = max_stage
        self.stage_index = max(0, min(max_stage, start_stage))
        self.demote_survival = demote_survival
        self.iters_in_stage = 0
        self.history: list[dict[str, Any]] = []

    @property
    def stage(self) -> CurriculumStage:
        return STAGES[self.stage_index]

    def step(self, survival_rate: float, falls_per_min: float = 0.0) -> dict[str, Any]:
        """Advance iteration counter and promote/demote stage based on stability & min_iters gates."""
        self.iters_in_stage += 1
        st = self.stage
        promoted = False
        demoted = False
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
        elif self.stage_index > 0 and self.iters_in_stage >= 20 and survival_rate < self.demote_survival:
            self.history.append({"demoted_from": st.name, "iters": self.iters_in_stage, "survival": survival_rate})
            self.stage_index -= 1
            self.iters_in_stage = 0
            demoted = True
        cur = self.stage
        return {
            "promoted": promoted,
            "demoted": demoted,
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

    # Ensure `wp` is visible in module globals for Warp's AST/annotation resolver.
    globals()["wp"] = wp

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
        min_scale: float,
        max_scale: float,
    ):
        tid = wp.tid()
        s_val = wp.where(survived[tid] >= 0.5, 1.0, 0.0)
        e = (1.0 - alpha) * ema[tid] + alpha * s_val
        ema[tid] = e
        s = scale[tid]
        if e >= promote_th:
            s = wp.min(max_scale, s + step_up)
        elif e <= demote_th:
            s = wp.max(min_scale, s - step_down)
        scale[tid] = s

    return step_curriculum_kernel


if __name__ == "__main__":
    cur = AdaptiveCurriculum(num_envs=8)
    for _ in range(5):
        cur.update([True] * 8)
    print(json.dumps({**cur.summary(), "warp_available": warp_available()}, indent=2))
