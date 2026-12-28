"""AST safety validator and MuJoCo smoke checker for UNITE reward plug-ins.

Used both by unite_train.py before executing any .py reward plug-in and by the site's
LLM skill generator (BehaviourSkillGenerator) to verify generated reward code before
saving it to the dynamic skill store.

    python validate_skill_plugin.py --code path/to/skill.py --json
    python validate_skill_plugin.py --smoke --creature unitree_r1_a5 --skill my_skill --spec path/to/spec.json --json
"""

from __future__ import annotations

import argparse
import ast
import json
import math
import os
import sys
from pathlib import Path

ALLOWED_IMPORTS = {"numpy", "math", "mujoco", "torch"}
FORBIDDEN_NAMES = {
    "__import__",
    "breakpoint",
    "bytearray",
    "compile",
    "delattr",
    "dir",
    "eval",
    "exec",
    "getattr",
    "globals",
    "input",
    "locals",
    "memoryview",
    "object",
    "open",
    "setattr",
    "super",
    "type",
    "vars",
}
MAX_SOURCE_BYTES = 16384
MAX_ABS_TERM = 50.0
MAX_YAW_INVARIANCE_DIFF = 0.15
MAX_LOCO_STILL_REWARD = 1.0
MIN_LOCO_FORWARD_MARGIN = 0.25


def _eval_torch_total(reward_torch, state, torch) -> float:
    terms = reward_torch(state)
    total = 0.0
    for v in (terms or {}).values():
        total += float(v[0].item()) if isinstance(v, torch.Tensor) else float(v)
    return total


def _check_locomotion_rewards(env, fn, reward_torch, skill: str) -> str | None:
    """Catch world-frame velocity bugs and static-pose reward hacks on locomotion skills."""
    import mujoco
    import numpy as np
    import unite_eval as E

    task = E.skill_task(skill)
    is_loco = task.get("kind") == "locomotion" or task.get("base") in ("walk", "footwork")
    if not is_loco or float(task.get("still_prob", 0.0)) >= 0.5:
        return None

    vx_rng = task.get("vx") or [0.0, 0.0]
    vy_rng = task.get("vy") or [0.0, 0.0]
    max_lin = max(abs(float(vx_rng[0])), abs(float(vx_rng[1])), abs(float(vy_rng[0])), abs(float(vy_rng[1])))
    if max_lin <= 0.1:
        return None

    cmd_vx = max(0.5, 0.5 * (float(vx_rng[0]) + float(vx_rng[1]))) if float(vx_rng[1]) > 0.1 else 0.0
    cmd_vy = (
        max(0.3, 0.5 * (float(vy_rng[0]) + float(vy_rng[1])))
        if cmd_vx == 0.0 and float(vy_rng[1]) > 0.1
        else 0.0
    )
    if cmd_vx == 0.0 and cmd_vy == 0.0:
        cmd_vx = -max(0.5, 0.5 * (abs(float(vx_rng[0])) + abs(float(vx_rng[1]))))

    qpos_saved = env.d.qpos.copy()
    qvel_saved = env.d.qvel.copy()
    cmd_saved = env.cmd.copy()
    phase_saved = float(env.gait_phase)

    def _set_state(qpos_arr, qvel_arr):
        env.d.qpos[:] = qpos_arr
        env.d.qvel[:] = qvel_arr
        mujoco.mj_forward(env.m, env.d)

    def _make_torch_state(torch, qpos_arr, qvel_arr):
        return {
            "qpos": torch.as_tensor(qpos_arr, dtype=torch.float32).unsqueeze(0).repeat(4, 1),
            "qvel": torch.as_tensor(qvel_arr, dtype=torch.float32).unsqueeze(0).repeat(4, 1),
            "cmd": torch.as_tensor(env.cmd, dtype=torch.float32).unsqueeze(0).repeat(4, 1),
            "gait_phase": torch.full((4,), float(env.gait_phase), dtype=torch.float32),
            "home_z": float(env.home_z),
            "jm": env.jm,
            "torch": torch,
        }

    try:
        env.cmd[:] = np.array([cmd_vx, cmd_vy, 0.0], dtype=np.float64)
        env.gait_phase = 0.0

        base_qpos = env.m.qpos0.copy()
        if base_qpos.shape[0] > 6:
            base_qpos[2] = float(env.home_z)
            base_qpos[3:7] = [1.0, 0.0, 0.0, 0.0]

        vel0 = np.zeros_like(env.d.qvel)
        vel0[0] = cmd_vx
        vel0[1] = cmd_vy
        _set_state(base_qpos, vel0)
        r0 = sum(float(v) for v in (fn(env) or {}).values())

        # Rotate root quaternion and world velocity by +90 deg yaw: heading-frame velocity is unchanged.
        qpos90 = base_qpos.copy()
        s45 = math.sqrt(0.5)
        if qpos90.shape[0] > 6:
            qpos90[3:7] = [s45, 0.0, 0.0, s45]
        vel90 = np.zeros_like(env.d.qvel)
        vel90[0] = -cmd_vy
        vel90[1] = cmd_vx
        _set_state(qpos90, vel90)
        r90 = sum(float(v) for v in (fn(env) or {}).values())

        if abs(r0 - r90) > MAX_YAW_INVARIANCE_DIFF:
            return (
                f"Locomotion reward(env) is not heading-frame yaw-invariant "
                f"(yaw=0: {r0:.3f}, yaw=90°: {r90:.3f}, diff={abs(r0 - r90):.3f} > {MAX_YAW_INVARIANCE_DIFF:.2f}). "
                "Rotate world-frame qvel[0:2] into the robot's heading frame using root yaw from qpos[3:7]."
            )

        speed = math.hypot(cmd_vx, cmd_vy)
        crouch_qpos = base_qpos.copy()
        roles = env.jm["roles"]
        qmap = env.jm["qpos"]
        for i, role in enumerate(roles):
            if role.endswith(("_thigh", "_hip_pitch")) and i in qmap:
                idx = qmap[i]
                lo = float(env.m.jnt_range[env.m.dof_jntid[env.jm["qvel"][i]], 0]) if i in env.jm["qvel"] else -3.0
                hi = float(env.m.jnt_range[env.m.dof_jntid[env.jm["qvel"][i]], 1]) if i in env.jm["qvel"] else 3.0
                crouch_qpos[idx] = float(np.clip(crouch_qpos[idx] + 0.35, lo, hi))
        vel_still = np.zeros_like(env.d.qvel)

        r_still = None
        if speed >= 0.25:
            _set_state(base_qpos, vel_still)
            r_still_neutral = sum(float(v) for v in (fn(env) or {}).values())
            _set_state(crouch_qpos, vel_still)
            r_still_crouch = sum(float(v) for v in (fn(env) or {}).values())
            r_still = max(r_still_neutral, r_still_crouch)
            if r_still > MAX_LOCO_STILL_REWARD:
                return (
                    f"Locomotion reward(env) gives too much reward while stationary "
                    f"(r_still={r_still:.3f} > {MAX_LOCO_STILL_REWARD:.2f}/step; "
                    f"neutral={r_still_neutral:.3f}, crouch={r_still_crouch:.3f}). "
                    "Gate gait/style/level bonuses by forward speed so standing or crouching still cannot hack the reward."
                )
            if r0 - r_still < MIN_LOCO_FORWARD_MARGIN:
                return (
                    f"Locomotion reward(env) lacks forward-progress margin over standing/crouching still "
                    f"(r_moving={r0:.3f}, r_still={r_still:.3f}, margin={r0 - r_still:.3f} < {MIN_LOCO_FORWARD_MARGIN:.2f}/step). "
                    "Add heading-frame velocity/progress shaping and gate static bonuses by forward speed."
                )

        if callable(reward_torch):
            try:
                import torch
            except ImportError:
                torch = None
            if torch is not None:
                rt0 = _eval_torch_total(reward_torch, _make_torch_state(torch, base_qpos, vel0), torch)
                rt90 = _eval_torch_total(reward_torch, _make_torch_state(torch, qpos90, vel90), torch)
                if abs(rt0 - rt90) > MAX_YAW_INVARIANCE_DIFF:
                    return (
                        f"Locomotion reward_torch(state) is not heading-frame yaw-invariant "
                        f"(yaw=0: {rt0:.3f}, yaw=90°: {rt90:.3f}, diff={abs(rt0 - rt90):.3f} > {MAX_YAW_INVARIANCE_DIFF:.2f}). "
                        "Rotate world-frame qvel[:, 0:2] into the robot's heading frame using root yaw from qpos[:, 3:7]."
                    )
                if speed >= 0.25:
                    rt_still_n = _eval_torch_total(
                        reward_torch, _make_torch_state(torch, base_qpos, vel_still), torch
                    )
                    rt_still_c = _eval_torch_total(
                        reward_torch, _make_torch_state(torch, crouch_qpos, vel_still), torch
                    )
                    rt_still = max(rt_still_n, rt_still_c)
                    if rt_still > MAX_LOCO_STILL_REWARD:
                        return (
                            f"Locomotion reward_torch(state) gives too much reward while stationary "
                            f"(r_still={rt_still:.3f} > {MAX_LOCO_STILL_REWARD:.2f}/step; "
                            f"neutral={rt_still_n:.3f}, crouch={rt_still_c:.3f}). "
                            "Gate gait/style/level bonuses by forward speed so standing or crouching still cannot hack the reward."
                        )
                    if rt0 - rt_still < MIN_LOCO_FORWARD_MARGIN:
                        return (
                            f"Locomotion reward_torch(state) lacks forward-progress margin over standing/crouching still "
                            f"(r_moving={rt0:.3f}, r_still={rt_still:.3f}, margin={rt0 - rt_still:.3f} < {MIN_LOCO_FORWARD_MARGIN:.2f}/step). "
                            "Add heading-frame velocity/progress shaping and gate static bonuses by forward speed."
                        )
    finally:
        env.d.qpos[:] = qpos_saved
        env.d.qvel[:] = qvel_saved
        env.cmd[:] = cmd_saved
        env.gait_phase = phase_saved
        mujoco.mj_forward(env.m, env.d)

    return None


def validate_source(code: str) -> list[str]:
    """Return a list of safety/contract errors for a reward plug-in source string (empty = valid)."""
    errors: list[str] = []
    if not code or not code.strip():
        return ["Reward source is empty."]
    if len(code.encode("utf-8")) > MAX_SOURCE_BYTES:
        return [f"Reward source exceeds {MAX_SOURCE_BYTES} bytes."]
    try:
        tree = ast.parse(code)
    except SyntaxError as ex:
        return [f"Syntax error on line {ex.lineno}: {ex.msg}"]

    has_reward = False
    for node in tree.body:
        if isinstance(node, ast.FunctionDef):
            if node.name == "reward":
                has_reward = True
                if len(node.args.args) < 1:
                    errors.append("reward(env) must accept at least one argument (env).")
            elif node.name == "reward_torch" and len(node.args.args) < 1:
                errors.append("reward_torch(state) must accept at least one argument (state).")
        elif isinstance(node, ast.Import | ast.ImportFrom):
            continue
        elif isinstance(node, ast.Assign | ast.AnnAssign):
            # Allow simple constant assignments at module level, but no calls that could cause side effects.
            if any(isinstance(sub, ast.Call) for sub in ast.walk(node)):
                errors.append(f"Line {node.lineno}: top-level calls are not allowed; keep logic inside reward(env).")
        elif isinstance(node, ast.Expr) and isinstance(node.value, ast.Constant) and isinstance(node.value.value, str):
            continue  # module docstring
        else:
            errors.append(
                f"Line {node.lineno}: top-level {type(node).__name__} is not allowed; put code inside def reward(env)."
            )

    if not has_reward:
        errors.append("Missing top-level 'def reward(env) -> dict[str, float]:' function.")

    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            for alias in node.names:
                root = alias.name.split(".", 1)[0]
                if root not in ALLOWED_IMPORTS:
                    errors.append(
                        f"Line {node.lineno}: import '{alias.name}' is not allowed (only numpy, math, mujoco, torch)."
                    )
        elif isinstance(node, ast.ImportFrom):
            mod = node.module or ""
            root = mod.split(".", 1)[0]
            if mod == "__future__":
                if any(a.name != "annotations" for a in node.names):
                    errors.append(f"Line {node.lineno}: only 'from __future__ import annotations' is allowed.")
            elif root not in ALLOWED_IMPORTS or node.level:
                errors.append(
                    f"Line {node.lineno}: import from '{mod}' is not allowed (only numpy, math, mujoco, torch)."
                )
        elif isinstance(node, ast.Name) and node.id in FORBIDDEN_NAMES:
            errors.append(f"Line {node.lineno}: '{node.id}' is not allowed in a reward plug-in.")
        elif isinstance(node, ast.Attribute) and node.attr.startswith("__"):
            errors.append(f"Line {node.lineno}: dunder attribute '.{node.attr}' is not allowed.")
        elif isinstance(node, ast.Global | ast.Nonlocal):
            errors.append(f"Line {node.lineno}: mutable module globals are not allowed.")

    return errors


def smoke_test(creature: str, skill: str, spec_path: Path, steps: int = 20) -> dict:
    """Validate AST, load the skill spec into RealEarthEnv, and step MuJoCo to prove finite bounded terms."""
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    import numpy as np
    import unite_eval as E
    import unite_train as UT

    os.environ[E.SKILL_SPEC_ENV] = str(spec_path.resolve())
    E.register_skill_spec(spec_path)
    reward_spec = E.plugin_reward_spec(skill)
    if not reward_spec:
        return {"ok": False, "error": f"Skill spec '{spec_path}' did not register a reward for '{skill}'."}

    py_path = Path(reward_spec.rsplit(":", 1)[0])
    errs = validate_source(py_path.read_text(encoding="utf-8"))
    if errs:
        return {"ok": False, "error": "; ".join(errs)}

    fn = UT._load_task_reward(reward_spec)
    env = UT.RealEarthEnv(creature, skill, seed=0, task_reward_fn=fn)
    env.reset()
    rng = np.random.default_rng(0)
    last_terms: dict[str, float] = {}
    n_act = len(env.jm["roles"])
    for step in range(steps):
        if step < steps // 2:
            act = np.zeros(n_act, dtype=np.float32)
        else:
            act = rng.uniform(-0.3, 0.3, size=n_act).astype(np.float32)
        _, reward, term, trunc, info = env.step(act)
        if not math.isfinite(float(reward)):
            return {"ok": False, "error": f"Non-finite total reward ({reward}) at step {step}."}
        extra = {k: float(v) for k, v in info["terms"].items() if k.startswith("task_")}
        if not extra:
            return {"ok": False, "error": "reward(env) returned no terms (must return a non-empty dict)."}
        for k, v in extra.items():
            if not math.isfinite(v):
                return {"ok": False, "error": f"Non-finite term '{k}' ({v}) at step {step}."}
            if abs(v) > MAX_ABS_TERM:
                return {"ok": False, "error": f"Term '{k}' ({v:.2f}) exceeds per-step bound ±{MAX_ABS_TERM:g}."}
        last_terms = {k: round(v, 5) for k, v in extra.items()}
        if term or trunc:
            env.reset()

    reward_torch = fn.__globals__.get("reward_torch")
    if callable(reward_torch):
        try:
            import torch
        except ImportError:
            torch = None
        if torch is not None:
            try:
                state = {
                    "qpos": torch.as_tensor(env.d.qpos, dtype=torch.float32).unsqueeze(0).repeat(4, 1),
                    "qvel": torch.as_tensor(env.d.qvel, dtype=torch.float32).unsqueeze(0).repeat(4, 1),
                    "cmd": torch.as_tensor(env.cmd, dtype=torch.float32).unsqueeze(0).repeat(4, 1),
                    "gait_phase": torch.full((4,), float(env.gait_phase), dtype=torch.float32),
                    "home_z": float(env.home_z),
                    "jm": env.jm,
                    "torch": torch,
                }
                gpu_terms = reward_torch(state)
                if not isinstance(gpu_terms, dict) or not gpu_terms:
                    return {
                        "ok": False,
                        "error": (
                            "reward_torch(state) GPU smoke check failed: must return a non-empty dict of (N,) tensors."
                        ),
                    }
                for k, v in gpu_terms.items():
                    if not isinstance(v, torch.Tensor) or tuple(v.shape) != (4,):
                        return {
                            "ok": False,
                            "error": (
                                "reward_torch(state) GPU smoke check failed: "
                                f"term '{k}' must be a torch.Tensor of shape (4,)."
                            ),
                        }
                    if not bool(torch.isfinite(v).all()):
                        return {
                            "ok": False,
                            "error": f"reward_torch(state) GPU smoke check failed: non-finite values in term '{k}'.",
                        }
                    if float(v.abs().max()) > MAX_ABS_TERM:
                        return {
                            "ok": False,
                            "error": (
                                f"reward_torch(state) GPU smoke check failed: term '{k}' exceeds ±{MAX_ABS_TERM:g}."
                            ),
                        }
            except Exception as ex:  # noqa: BLE001 - report exact GPU reward error back to caller
                return {
                    "ok": False,
                    "error": f"reward_torch(state) GPU smoke check failed: {type(ex).__name__}: {ex}",
                }

    loco_err = _check_locomotion_rewards(env, fn, reward_torch, skill)
    if loco_err:
        return {"ok": False, "error": loco_err}

    return {"ok": True, "terms": sorted(last_terms), "sample": last_terms}


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Validate a UNITE reward plug-in (AST and optional MuJoCo smoke test).")
    ap.add_argument("--code", type=Path, help="Python file to AST-validate")
    ap.add_argument("--smoke", action="store_true", help="Run a 20-step MuJoCo smoke check using --spec")
    ap.add_argument("--creature", help="Creature id for --smoke")
    ap.add_argument("--skill", help="Skill id for --smoke")
    ap.add_argument("--spec", type=Path, help="Dynamic skill spec JSON for --smoke")
    ap.add_argument("--json", action="store_true", help="Print machine-readable JSON output")
    args = ap.parse_args(argv)

    if args.smoke:
        if not args.creature or not args.skill or not args.spec:
            out = {"ok": False, "error": "--smoke requires --creature, --skill and --spec."}
        else:
            try:
                out = smoke_test(args.creature, args.skill, args.spec)
            except Exception as ex:  # noqa: BLE001 - report exact error back to caller for LLM repair
                out = {"ok": False, "error": f"{type(ex).__name__}: {ex}"}
        if args.json:
            print(json.dumps(out))
        else:
            print(out if out["ok"] else f"FAILED: {out['error']}")
        return 0 if out["ok"] else 1

    if not args.code:
        ap.error("Specify --code <file.py> or --smoke.")
    errs = validate_source(args.code.read_text(encoding="utf-8"))
    out = {"ok": len(errs) == 0, "errors": errs}
    if args.json:
        print(json.dumps(out))
    elif errs:
        for e in errs:
            print(f"ERROR: {e}")
    else:
        print("OK")
    return 0 if out["ok"] else 1


if __name__ == "__main__":
    sys.exit(main())
