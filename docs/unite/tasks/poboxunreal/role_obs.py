"""This repo's own n_obs-float observation builder (R6, R8), written from the contract's slot rules.

Every number (slot starts, sizes, scales, role order, mask, defaults, morphology id) comes from ``contract.Interface``.
It must reproduce UNITE's ``golden_role_obs.npz`` to 1e-5 (tests/test_role_obs.py): two independent builders agreeing
is the evidence, so nothing here is imported from UNITE.

Slot rules (contract.observation.slots[*].rule):
  joint_pos_rel      q - default, role order, 0 for masked roles
  joint_vel          qd * scale, role order, 0 for masked roles
  prev_action        raw policy output, role order, 0 for masked roles (and 0 after reset)
  base_ang_vel       free-joint angular velocity (already body frame) * scale
  projected_gravity  (0, 0, -1) rotated into the pelvis frame
  velocity_commands  vx, vy, wz
  gait_phase         [sin 2*pi*p, cos 2*pi*p]; both 0 while |command| < 0.1
  role_mask          1 where the creature has the role
  morphology_desc    contract.roles.morphology_desc (UNITE v3: 8 descriptors, replaced the v2 one-hot) * scale
"""

from __future__ import annotations

import numpy as np

from contract import Interface

GAIT_MIN_COMMAND = 0.1  # the gait_phase slot rule's threshold


def projected_gravity(quat_wxyz) -> np.ndarray:
    """R^T (0, 0, -1) for a (w, x, y, z) quaternion, with no normalisation assumption beyond MuJoCo's own."""
    w, x, y, z = (float(v) for v in quat_wxyz)
    n = w * w + x * x + y * y + z * z
    if n < 1e-12:
        return np.array([0.0, 0.0, -1.0])
    s = 2.0 / n
    # third row of R (R[2, :]) negated is R^T @ (0,0,-1)
    return -np.array([s * (x * z - y * w), s * (y * z + x * w), 1.0 - s * (x * x + y * y)])


class RoleObs:
    """Builds the 131 floats for one creature. Arrays are role-ordered (length n_roles)."""

    def __init__(self, iface: Interface):
        self.i = iface
        self.s = iface.slots
        self.mask = iface.mask.astype(np.float64)
        self.morphology_desc = np.asarray(iface.morphology_desc, dtype=np.float64)
        self.const = np.zeros(iface.n_obs, dtype=np.float32)
        self._put(self.const, "role_mask", self.mask)
        self._put(self.const, "morphology_desc", self.morphology_desc * self.s["morphology_desc"][2])

    def _put(self, out, name, values):
        start, size, _ = self.s[name]
        values = np.asarray(values, dtype=np.float64).reshape(-1)
        if values.shape[0] != size:
            raise ValueError(f"slot {name}: {values.shape[0]} values, contract says {size}")
        out[start : start + size] = values

    @staticmethod
    def gait(command, phase: float) -> np.ndarray:
        if float(np.linalg.norm(np.asarray(command, dtype=np.float64))) < GAIT_MIN_COMMAND:
            return np.zeros(2)
        return np.array([np.sin(2 * np.pi * phase), np.cos(2 * np.pi * phase)])

    def build(self, q_role, dq_role, pelvis_quat, pelvis_angvel, prev_action, command, gait_phase) -> np.ndarray:
        """q_role / dq_role: raw joint position / velocity per role (masked entries ignored)."""
        out = self.const.copy()
        m = self.mask
        self._put(
            out,
            "joint_pos_rel",
            (np.asarray(q_role, dtype=np.float64) - self.i.default) * m * self.s["joint_pos_rel"][2],
        )
        self._put(out, "joint_vel", np.asarray(dq_role, dtype=np.float64) * m * self.s["joint_vel"][2])
        self._put(out, "prev_action", np.asarray(prev_action, dtype=np.float64) * m * self.s["prev_action"][2])
        self._put(out, "base_ang_vel", np.asarray(pelvis_angvel, dtype=np.float64) * self.s["base_ang_vel"][2])
        self._put(out, "projected_gravity", projected_gravity(pelvis_quat) * self.s["projected_gravity"][2])
        self._put(out, "velocity_commands", np.asarray(command, dtype=np.float64) * self.s["velocity_commands"][2])
        self._put(out, "gait_phase", self.gait(command, gait_phase) * self.s["gait_phase"][2])
        return out

    def build_named(
        self, joint_pos: dict, joint_vel: dict, pelvis_quat, pelvis_angvel, prev_action, command, gait_phase
    ):
        """The same, from {joint_name: value} maps (the golden's form)."""
        q = np.array([float(joint_pos.get(j, 0.0)) if j else 0.0 for j in self.i.joint])
        dq = np.array([float(joint_vel.get(j, 0.0)) if j else 0.0 for j in self.i.joint])
        return self.build(q, dq, pelvis_quat, pelvis_angvel, prev_action, command, gait_phase)

    def slice(self, obs, name):
        start, size, _ = self.s[name]
        return np.asarray(obs)[start : start + size]
