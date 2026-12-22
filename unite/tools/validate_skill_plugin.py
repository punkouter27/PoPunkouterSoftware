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
