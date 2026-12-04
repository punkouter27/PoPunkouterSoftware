"""UNITE Unitree R1 Hardware Actuator, Thermal & Backlash Biomechanics Model (R43 Pre-Flight).

Models physical hardware realities beyond ideal MuJoCo PD control:
  1. Motor BEMF torque-speed envelope (peak torque rolls off linearly above knee angular velocity),
  2. Gearbox backlash deadband (small direction reversals produce zero output motion),
  3. Continuous thermal derating accumulator (sustained high current throttles available torque),
  4. IMU mounting vibration noise proportional to joint acceleration / foot impact.

Designed as a pure-Python/NumPy plug-in callable from `unite_eval.py` or standalone R43 verification.
"""

from __future__ import annotations

import argparse
import json
import math
import random
from dataclasses import asdict, dataclass
from typing import Any


@dataclass(frozen=True)
class R1ActuatorSpec:
    peak_torque_nm: float = 88.0
    nominal_torque_nm: float = 38.0
    knee_speed_rad_s: float = 6.5
    max_speed_rad_s: float = 16.0
    backlash_rad: float = 0.012
    thermal_rise_c_per_nm2_s: float = 0.0018
    thermal_cool_c_per_s: float = 0.35
    ambient_c: float = 25.0
    derate_start_c: float = 65.0
    shutdown_c: float = 85.0


class R1HardwareModel:
    """Stateful per-joint actuator & thermal simulator for Unitree R1 hardware bring-up."""

    def __init__(self, num_joints: int = 26, spec: R1ActuatorSpec | None = None, seed: int = 43) -> None:
        self.num_joints = num_joints
        self.spec = spec or R1ActuatorSpec()
        self.rng = random.Random(seed)
        self.temps_c: list[float] = [self.spec.ambient_c] * num_joints
        self.gear_pos: list[float] = [0.0] * num_joints
        self.saturation_events: int = 0
        self.thermal_events: int = 0

    def reset(self) -> None:
        self.temps_c = [self.spec.ambient_c] * self.num_joints
        self.gear_pos = [0.0] * self.num_joints
        self.saturation_events = 0
        self.thermal_events = 0

    def apply_backlash(self, commanded_pos: list[float]) -> list[float]:
        """Apply symmetric gearbox backlash deadband of +/- backlash_rad/2 around each joint."""
        half = 0.5 * self.spec.backlash_rad
        out: list[float] = []
        for i, q in enumerate(commanded_pos[: self.num_joints]):
            delta = q - self.gear_pos[i]
            if delta > half:
                self.gear_pos[i] = q - half
            elif delta < -half:
                self.gear_pos[i] = q + half
            out.append(self.gear_pos[i])
        return out

    def clamp_torques(self, requested_nm: list[float], joint_vel_rad_s: list[float], dt: float = 0.02) -> list[float]:
        """Enforce BEMF speed-torque envelope and thermal derating; update winding temperatures."""
        s = self.spec
        out: list[float] = []
        for i in range(min(self.num_joints, len(requested_nm))):
            req = float(requested_nm[i])
            vel = abs(float(joint_vel_rad_s[i])) if i < len(joint_vel_rad_s) else 0.0

            # 1. BEMF torque-speed limit
            if vel <= s.knee_speed_rad_s:
                speed_limit = s.peak_torque_nm
            elif vel >= s.max_speed_rad_s:
                speed_limit = 0.15 * s.peak_torque_nm
            else:
                frac = (vel - s.knee_speed_rad_s) / max(1e-6, s.max_speed_rad_s - s.knee_speed_rad_s)
                speed_limit = s.peak_torque_nm * (1.0 - 0.85 * frac)

            # 2. Thermal derating multiplier
            temp = self.temps_c[i]
            if temp <= s.derate_start_c:
                thermal_mult = 1.0
            elif temp >= s.shutdown_c:
                thermal_mult = 0.25
                self.thermal_events += 1
            else:
                frac = (temp - s.derate_start_c) / max(1e-6, s.shutdown_c - s.derate_start_c)
                thermal_mult = 1.0 - 0.75 * frac
                self.thermal_events += 1

            avail = speed_limit * thermal_mult
            if abs(req) > avail:
                self.saturation_events += 1
            actual = max(-avail, min(avail, req))
            out.append(actual)

            # 3. I^2R winding heating minus convective cooling
            heat = (actual * actual) * s.thermal_rise_c_per_nm2_s * dt
            cool = (temp - s.ambient_c) * s.thermal_cool_c_per_s * dt
            self.temps_c[i] = max(s.ambient_c, temp + heat - cool)
        return out

    def perturb_imu_gyro(
        self,
        gyro_rad_s: tuple[float, float, float],
        impact_g: float = 0.0,
    ) -> tuple[float, float, float]:
        """Inject structural vibration noise into IMU angular velocity proportional to impact load."""
        sigma = 0.015 + 0.04 * max(0.0, impact_g)
        return (
            gyro_rad_s[0] + self.rng.gauss(0.0, sigma),
            gyro_rad_s[1] + self.rng.gauss(0.0, sigma),
            gyro_rad_s[2] + self.rng.gauss(0.0, sigma),
        )

    def report(self) -> dict[str, Any]:
        max_temp = max(self.temps_c) if self.temps_c else self.spec.ambient_c
        return {
            "spec": asdict(self.spec),
            "max_temp_c": round(max_temp, 2),
            "saturation_events": self.saturation_events,
            "thermal_events": self.thermal_events,
            "r43_thermal_ok": max_temp < self.spec.derate_start_c,
        }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Run a Unitree R1 hardware biomechanics sanity sweep.")
    ap.add_argument("--steps", type=int, default=250)
    ap.add_argument("--load-nm", type=float, default=32.0)
    args = ap.parse_args(argv)
    model = R1HardwareModel()
    for step in range(args.steps):
        torques = [args.load_nm * math.sin(step * 0.1 + j * 0.2) for j in range(model.num_joints)]
        vels = [3.0 + 2.0 * abs(math.cos(step * 0.07)) for _ in range(model.num_joints)]
        model.clamp_torques(torques, vels)
    print(json.dumps(model.report(), indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
