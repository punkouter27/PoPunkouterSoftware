"""UNITE Unitree R1 Hardware Actuator, Thermal & Backlash Biomechanics Model (R43 Pre-Flight).

Models physical hardware realities beyond ideal MuJoCo PD control:
  1. Per-joint contract torque limits (`creatures/unitree_r1_a5/contract.json -> hardware.joints[*].effort`)
     plus motor BEMF torque-speed envelope (motoring torque rolls off linearly to 0 at max_speed),
  2. Gearbox backlash deadband initialized at contract default pose,
  3. Continuous thermal derating accumulator with true zero-torque E-stop fault latch at shutdown_c,
  4. NaN/Inf safety trip (latches zero torque instead of clamping to +peak),
  5. IMU mounting vibration noise proportional to joint acceleration / foot impact.

Note: This is a pre-flight actuator/thermal simulator; full R43 certification still requires
`verify_policy.py --require-robot-ready`, `tier == "robot"`, and `unite_mcap.py` `sim_real_diff_deg < 5 deg`.
"""

from __future__ import annotations

import argparse
import json
import math
import random
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any

UNITE = Path(__file__).resolve().parent.parent
R1_CONTRACT = UNITE / "creatures" / "unitree_r1_a5" / "contract.json"


@dataclass(frozen=True)
class R1ActuatorSpec:
    peak_torque_nm: float = 60.0
    nominal_torque_nm: float = 33.0
    knee_speed_rad_s: float = 6.5
    max_speed_rad_s: float = 16.0
    backlash_rad: float = 0.012
    thermal_rise_c_per_nm2_s: float = 0.0018
    thermal_cool_c_per_s: float = 0.35
    ambient_c: float = 25.0
    derate_start_c: float = 65.0
    shutdown_c: float = 85.0


def load_r1_contract_limits(contract_path: Path = R1_CONTRACT) -> tuple[list[float], list[float]]:
    """Return per-joint (effort_nm, default_rad) from the UNITE R1 contract when present."""
    if not contract_path.is_file():
        return [], []
    contract = json.loads(contract_path.read_text(encoding="utf-8"))
    efforts_by_name: dict[str, float] = {}
    hw_joints = (contract.get("hardware") or {}).get("joints") or {}
    if isinstance(hw_joints, dict):
        for name, hj in hw_joints.items():
            if isinstance(hj, dict) and hj.get("effort") is not None:
                efforts_by_name[str(name)] = float(hj["effort"])
    elif isinstance(hw_joints, list):
        for hj in hw_joints:
            if isinstance(hj, dict) and hj.get("name") and hj.get("effort") is not None:
                efforts_by_name[str(hj["name"])] = float(hj["effort"])

    efforts: list[float] = []
    defaults: list[float] = []
    for j in (contract.get("morphology") or {}).get("joints") or []:
        name = str(j.get("name", ""))
        lim = efforts_by_name.get(name)
        if lim is None:
            lim = float(j.get("effort") or j.get("forcerange_max") or 60.0)
        efforts.append(lim)
        defaults.append(float(j.get("default") or 0.0))
    return efforts, defaults


class R1HardwareModel:
    """Stateful per-joint actuator & thermal simulator for Unitree R1 hardware bring-up."""

    def __init__(
        self,
        num_joints: int = 26,
        spec: R1ActuatorSpec | None = None,
        seed: int = 43,
        joint_peak_torques_nm: list[float] | None = None,
        default_pos: list[float] | None = None,
    ) -> None:
        if num_joints < 1:
            raise ValueError("num_joints must be >= 1")
        self.num_joints = num_joints
        self.spec = spec or R1ActuatorSpec()
        self.rng = random.Random(seed)

        contract_efforts, contract_defaults = load_r1_contract_limits()
        if joint_peak_torques_nm is not None:
            if len(joint_peak_torques_nm) != num_joints:
                raise ValueError(
                    f"joint_peak_torques_nm length {len(joint_peak_torques_nm)} != num_joints {num_joints}"
                )
            self.joint_peak_torques_nm = [float(x) for x in joint_peak_torques_nm]
        elif spec is None and len(contract_efforts) == num_joints:
            self.joint_peak_torques_nm = contract_efforts
        else:
            self.joint_peak_torques_nm = [self.spec.peak_torque_nm] * num_joints

        if default_pos is not None:
            if len(default_pos) != num_joints:
                raise ValueError(f"default_pos length {len(default_pos)} != num_joints {num_joints}")
            self._default_pos = [float(x) for x in default_pos]
        elif spec is None and len(contract_defaults) == num_joints:
            self._default_pos = contract_defaults
        else:
            self._default_pos = [0.0] * num_joints

        self.reset()

    def reset(self) -> None:
        self.temps_c: list[float] = [self.spec.ambient_c] * self.num_joints
        self.peak_temp_c: float = self.spec.ambient_c
        self.gear_pos: list[float] = list(self._default_pos)
        self.faulted: list[bool] = [False] * self.num_joints
        self.saturation_events: int = 0
        self.thermal_events: int = 0
        self.fault_events: int = 0

    def apply_backlash(self, commanded_pos: list[float]) -> list[float]:
        """Apply symmetric gearbox backlash deadband of +/- backlash_rad/2 around each joint."""
        if len(commanded_pos) < self.num_joints:
            raise ValueError(f"Expected at least {self.num_joints} joint positions, got {len(commanded_pos)}")
        half = 0.5 * self.spec.backlash_rad
        out: list[float] = []
        for i in range(self.num_joints):
            q = float(commanded_pos[i])
            if not math.isfinite(q):
                self.faulted[i] = True
                self.fault_events += 1
                out.append(self.gear_pos[i])
                continue
            delta = q - self.gear_pos[i]
            if delta > half:
                self.gear_pos[i] = q - half
            elif delta < -half:
                self.gear_pos[i] = q + half
            out.append(self.gear_pos[i])
        return out

    def clamp_torques(self, requested_nm: list[float], joint_vel_rad_s: list[float], dt: float = 0.02) -> list[float]:
        """Enforce per-joint peak limits, motoring BEMF curve, NaN E-stop, and thermal shutdown."""
        s = self.spec
        dt_safe = max(0.0, float(dt)) if math.isfinite(dt) else 0.0
        out: list[float] = []
        for i in range(min(self.num_joints, len(requested_nm))):
            req = float(requested_nm[i])
            raw_vel = float(joint_vel_rad_s[i]) if i < len(joint_vel_rad_s) else 0.0
            if not math.isfinite(req) or not math.isfinite(raw_vel):
                self.faulted[i] = True
                self.fault_events += 1
                self.saturation_events += 1
                out.append(0.0)
                continue

            peak_nm = self.joint_peak_torques_nm[i]
            temp = self.temps_c[i]

            if self.faulted[i] or temp >= s.shutdown_c:
                self.faulted[i] = True
                if temp >= s.shutdown_c:
                    self.thermal_events += 1
                if abs(req) > 0.0:
                    self.saturation_events += 1
                actual = 0.0
            else:
                # 1. BEMF torque-speed limit applies when motoring (req * raw_vel > 0);
                # braking / opposing velocity keeps full peak_nm.
                vel = abs(raw_vel)
                if req * raw_vel > 0.0 and vel > s.knee_speed_rad_s:
                    if vel >= s.max_speed_rad_s:
                        speed_limit = 0.0
                    else:
                        frac = (vel - s.knee_speed_rad_s) / max(1e-6, s.max_speed_rad_s - s.knee_speed_rad_s)
                        speed_limit = peak_nm * (1.0 - frac)
                else:
                    speed_limit = peak_nm

                # 2. Thermal derating multiplier (linear down to 0 at shutdown_c)
                if temp <= s.derate_start_c:
                    thermal_mult = 1.0
                else:
                    frac = (temp - s.derate_start_c) / max(1e-6, s.shutdown_c - s.derate_start_c)
                    thermal_mult = max(0.0, 1.0 - frac)
                    self.thermal_events += 1

                avail = speed_limit * thermal_mult
                if abs(req) > avail:
                    self.saturation_events += 1
                actual = max(-avail, min(avail, req))

            out.append(actual)

            # 3. I^2R winding heating (normalized to nominal_torque_nm so small joints scale properly) minus cooling
            scale_ratio = peak_nm / max(1e-3, s.peak_torque_nm)
            eff_rise = s.thermal_rise_c_per_nm2_s / max(1e-4, scale_ratio * scale_ratio)
            heat = (actual * actual) * eff_rise * dt_safe
            cool = (temp - s.ambient_c) * s.thermal_cool_c_per_s * dt_safe
            next_temp = max(s.ambient_c, temp + heat - cool)
            self.temps_c[i] = next_temp
            if next_temp > self.peak_temp_c:
                self.peak_temp_c = next_temp
        return out

    def perturb_imu_gyro(
        self,
        gyro_rad_s: tuple[float, float, float],
        impact_g: float = 0.0,
    ) -> tuple[float, float, float]:
        """Inject structural vibration noise into IMU angular velocity proportional to impact load."""
        sigma = 0.015 + 0.04 * max(0.0, float(impact_g))
        return (
            gyro_rad_s[0] + self.rng.gauss(0.0, sigma),
            gyro_rad_s[1] + self.rng.gauss(0.0, sigma),
            gyro_rad_s[2] + self.rng.gauss(0.0, sigma),
        )

    def report(self) -> dict[str, Any]:
        final_max = max(self.temps_c) if self.temps_c else self.spec.ambient_c
        return {
            "spec": asdict(self.spec),
            "joint_peak_torques_nm": self.joint_peak_torques_nm,
            "max_temp_c": round(self.peak_temp_c, 2),
            "final_max_temp_c": round(final_max, 2),
            "saturation_events": self.saturation_events,
            "thermal_events": self.thermal_events,
            "fault_events": self.fault_events,
            "faulted_joints": [i for i, f in enumerate(self.faulted) if f],
            "r43_thermal_ok": (
                self.peak_temp_c < self.spec.derate_start_c
                and self.thermal_events == 0
                and not any(self.faulted)
            ),
        }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Run a Unitree R1 hardware biomechanics sanity sweep.")
    ap.add_argument("--steps", type=int, default=250)
    ap.add_argument("--load-frac", type=float, default=0.5, help="Fraction of each joint's contract effort limit")
    args = ap.parse_args(argv)
    model = R1HardwareModel()
    for step in range(args.steps):
        torques = [
            model.joint_peak_torques_nm[j] * args.load_frac * math.sin(step * 0.1 + j * 0.2)
            for j in range(model.num_joints)
        ]
        vels = [3.0 + 2.0 * abs(math.cos(step * 0.07)) for _ in range(model.num_joints)]
        model.clamp_torques(torques, vels)
    rep = model.report()
    print(json.dumps(rep, indent=2))
    return 0 if rep["r43_thermal_ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
