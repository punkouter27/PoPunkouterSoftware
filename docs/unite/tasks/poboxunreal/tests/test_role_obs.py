"""R6/R8/R12: this task's 131 builder (role_obs.py, used by env.py) reproduces UNITE's golden to 1e-5
(an independent implementation agreeing with UNITE's tools/role_obs.py)."""

import numpy as np
import pytest

import golden
from role_obs import RoleObs

pytestmark = pytest.mark.unite
TOLERANCE = 1e-5


def test_reproduces_the_golden(iface):
    b = RoleObs(iface)
    worst = 0.0
    samples = golden.samples()
    assert len(samples) == 100
    for s in samples:
        got = b.build_named(
            s["joint_pos"],
            s["joint_vel"],
            s["pelvis_quat"],
            s["pelvis_angvel"],
            s["prev_action"],
            s["command"],
            s["gait_phase"],
        )
        worst = max(worst, float(np.max(np.abs(got - np.asarray(s["obs"])))))
    assert worst <= TOLERANCE, f"max deviation {worst:.3g} > {TOLERANCE}"


def test_masked_roles_and_constants(iface):
    b = RoleObs(iface)
    o = b.build(np.ones(28), np.ones(28), [1, 0, 0, 0], [0, 0, 0], np.ones(28), [0, 0, 0], 0.3)
    for name in ("joint_pos_rel", "joint_vel", "prev_action"):
        assert np.all(b.slice(o, name)[iface.mask == 0] == 0)
    assert np.allclose(b.slice(o, "role_mask"), iface.mask)
    desc_scale = iface.slots["morphology_desc"][2]
    assert np.allclose(b.slice(o, "morphology_desc"), np.asarray(iface.morphology_desc) * desc_scale, atol=1e-6)
    assert np.allclose(b.slice(o, "projected_gravity"), [0, 0, -1])
    assert np.all(b.slice(o, "gait_phase") == 0)  # |command| < 0.1
    o2 = b.build(np.zeros(28), np.zeros(28), [1, 0, 0, 0], [0, 0, 0], np.zeros(28), [0.5, 0, 0], 0.25)
    assert np.allclose(b.slice(o2, "gait_phase"), [1.0, 0.0], atol=1e-6)
