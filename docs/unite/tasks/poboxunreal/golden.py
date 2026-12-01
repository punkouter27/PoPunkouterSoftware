"""UNITE's golden_role_obs.npz for the R1, as plain samples, for this task's builder tests.

The golden is read in place from ``docs/unite/creatures/unitree_r1_a5/golden_role_obs.npz`` (``contract.unite_dir()``).
PoBoxUnreal's own ``tools/golden_export.py`` turns the same file into JSON for its C++ parity test.
"""

from __future__ import annotations

import json
from pathlib import Path

import numpy as np

import contract


def golden_path() -> Path:
    return contract.unite_dir() / "creatures" / contract.CREATURE / "golden_role_obs.npz"


def samples() -> list[dict]:
    z = np.load(golden_path())
    return [
        {
            "joint_pos": json.loads(str(z["joint_pos_json"][i])),
            "joint_vel": json.loads(str(z["joint_vel_json"][i])),
            "pelvis_quat": [float(v) for v in z["pelvis_quat"][i]],
            "pelvis_angvel": [float(v) for v in z["pelvis_angvel"][i]],
            "prev_action": [float(v) for v in z["prev_action"][i]],
            "command": [float(v) for v in z["command"][i]],
            "gait_phase": float(z["gait_phase"][i]),
            "obs": [float(v) for v in z["obs"][i]],
        }
        for i in range(z["obs"].shape[0])
    ]
