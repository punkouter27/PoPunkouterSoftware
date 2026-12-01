"""R36-R38 in the training env: randomisation contains the envelope, the reward has the ten core terms with fixed
signs, the action rule clips as R7 says, the two R1s never see each other, and stripping drawing-only meshes for
training changes no physical number."""

import mujoco
import numpy as np
import pytest

import contract
import env as E

pytestmark = pytest.mark.unite


def test_randomisation_contains_the_envelope(envelope):
    R = E.ranges(envelope)
    for k, need in envelope["randomisation_min"].items():
        if k.startswith("_"):
            continue
        assert k in R, f"randomisation {k} missing"
        assert R[k][0] <= need[0] and R[k][1] >= need[1], f"{k} {R[k]} does not contain {need}"
    noise = E.obs_noise_std(envelope)
    for k, need in envelope["obs_noise_min_std"].items():
        if not k.startswith("_"):
            assert noise[k] >= need


def test_reset_and_episode_inside_limits(envelope):
    E.check_reset_limits(envelope)
    assert envelope["env"]["termination"]["timeout_is_truncation"] is True


def test_core_reward_terms_and_signs(envelope):
    core = envelope["reward"]["core_terms"]
    assert set(E.CORE_TERMS) == set(core) and len(E.CORE_TERMS) == 10
    a = E.Arena(E.EnvConfig(seed=0))
    for name, sign in core.items():
        w = a.w[name]
        assert (w > 0) if sign == "+" else (w < 0), f"{name} weight {w} has the wrong sign"
    for _o, r, terms, *_ in a.step(np.zeros((2, 28))):
        assert set(terms) == set(core)
        assert r == pytest.approx(sum(terms.values()))


def test_action_rule(iface):
    a = E.Arena(E.EnvConfig(seed=0))
    t = a.targets(np.full(28, 100.0))
    mapped = iface.mask > 0
    expect = np.clip(iface.default + iface.action_clip[1] * iface.action_scale, iface.soft_lo, iface.soft_hi)
    assert np.allclose(t[mapped], expect[mapped])
    assert np.all(t <= iface.soft_hi + 1e-12) and np.all(t >= iface.soft_lo - 1e-12)
    assert np.allclose(a.targets(np.zeros(28)), iface.default)
    assert np.allclose(t[~mapped], iface.default[~mapped])  # masked roles held at default


def test_two_robots_and_no_opponent_in_obs():
    a = E.Arena(E.EnvConfig(seed=1, randomise=False, obs_noise=False))
    red, blue = a.robots
    assert a.m.nq == 66 and red.q0 == 0 and blue.q0 == 33
    before = a.observe(red)
    a.d.qpos[blue.q0 : blue.q0 + 3] += [1.0, -1.0, 0.0]  # move the opponent
    a.d.qpos[blue.q0 + 7 : blue.q0 + blue.nq] += 0.2
    mujoco.mj_forward(a.m, a.d)
    assert np.array_equal(before, a.observe(red))


def test_latency_is_a_delay_line():
    a = E.Arena(E.EnvConfig(seed=2, randomise=False, obs_noise=False, overrides={"action_latency_ms": 25.0}))
    r = a.robots[0]
    assert r.latency_substeps == 5 and len(r.delay) == 5


def test_stripping_drawing_meshes_is_physics_neutral():
    full = mujoco.MjModel.from_xml_path(str(contract.creature_xml().resolve()))
    lean = E.creature_spec(contract.CREATURE).compile()
    for f in (
        "body_mass",
        "body_inertia",
        "body_ipos",
        "body_iquat",
        "body_pos",
        "body_quat",
        "jnt_range",
        "jnt_axis",
        "dof_damping",
        "dof_armature",
        "dof_frictionloss",
        "actuator_gainprm",
        "actuator_biasprm",
        "actuator_forcerange",
        "actuator_ctrlrange",
    ):
        assert np.array_equal(getattr(full, f), getattr(lean, f)), f
    cf = [g for g in range(full.ngeom) if full.geom_contype[g] or full.geom_conaffinity[g]]
    cl = [g for g in range(lean.ngeom) if lean.geom_contype[g] or lean.geom_conaffinity[g]]
    for f in ("geom_type", "geom_size", "geom_pos", "geom_quat", "geom_friction", "geom_priority", "geom_condim"):
        assert np.array_equal(getattr(full, f)[cf], getattr(lean, f)[cl]), f


def test_arena_option_is_the_contract(iface):
    m = E.build_arena_spec(iface).compile()
    o = iface.option
    for k in ("timestep", "integrator", "cone", "solver", "jacobian", "iterations", "ls_iterations"):
        assert getattr(m.opt, k) == o[k], k
    assert list(m.opt.gravity) == o["gravity"]
    fl = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_GEOM, "floor")
    assert m.geom_priority[fl] == 2 and m.geom_condim[fl] == 3


@pytest.mark.slow
def test_randomised_rollout_is_finite():
    a = E.Arena(E.EnvConfig(seed=3))
    rng = np.random.default_rng(0)
    for _ in range(100):
        res = a.step(rng.normal(0, 0.5, (2, 28)))
        assert all(np.all(np.isfinite(o)) for o, *_ in res)
        done = [x[3] or x[4] for x in res]
        if any(done):
            a.done_reset(done)
