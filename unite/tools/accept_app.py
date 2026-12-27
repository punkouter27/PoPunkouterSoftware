# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.1.0",
#   "onnx==1.23.2",
#   "numpy==2.5.5",
#   "onnxruntime==1.32.0",
#   "pillow==13.0.0",
# ]
# ///
"""App acceptance check for any UNITE brain, run outside the app's engine: does the app's own copy of the contract
load this brain, and does the brain then do its skill? (owner, 2026-12-05: "prove it works inside the game")

    python accept_app.py --repo ../PoBoxUnreal --brain-dir ../PoBoxUnreal/unite/brains/r1_walk_v1 \
        --runtime-dir ../PoBoxUnreal/Source/PoBoxUnreal/Unite --out accept_runs/PoBoxUnreal/r1_walk_v1

An app's in-engine self-test (PoBoxUnreal's Scripts/accept_brain.ps1) only knows the creatures that app plays. This
check works for every creature, from what the export put in the app repo:

  1. lock     the app's contracts.lock.json lists the brain's creature, with the sidecar's three hashes (R14), and
              the brain is portable (R41): the same test the app's loader runs before it will load the brain.
  2. runtime  every generated runtime for the creature in --runtime-dir (<creature>.gen.*) is what emit_contract.py
              renders today: the app builds the brain's observation from exactly these numbers.
  3. drive    the brain runs in the contract physics on nominal Earth for --seconds, its observation built by the
              generated runtime (the Python rendering of the same contract), and compared with the trainer's own
              observation every control step. Locomotion skills get the middle of the skill's command range; no skill
              may fall.

Writes into --out: clip.gif (the rollout, filmed) and verdict.json. Prints the log lines, then ONE JSON line
(the same shape as accept_brain.ps1's): {"app", "mode": "runtime", "accepted", "refused", "checks": [...], ...}.
Exit code: 0 accepted, 1 refused / failed, 2 bad input.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import sys
import tempfile
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import adopt_creature as AC  # noqa: E402
import emit_contract as EC  # noqa: E402

OBS_TOLERANCE = 1e-4  # float32 rounding between the two builders; a wrong slot or scale is far larger


def _check(name: str, ok: bool, detail: str) -> dict:
    print(f"  [{'OK' if ok else 'FAIL'}] {name}: {detail}")
    return {"name": name, "ok": bool(ok), "detail": detail}


def check_lock(repo: Path, sidecar: dict, *, allow_dev: bool = False) -> dict:
    """The app's loader test (R14, R41, R50): its lock (v1 single-creature or v2 creatures[]) lists the creature with
    the brain's hashes, and the brain is portable or a ready posture brain."""
    creature = sidecar.get("creature", "")
    lock_path = repo / AC.LOCK
    if not lock_path.is_file():
        return _check("lock", False, f"{AC.LOCK} is missing in {repo.name}: the app cannot load any UNITE brain")
    lock = json.loads(lock_path.read_text(encoding="utf-8"))
    if lock.get("creature") == creature:
        entry = lock
    else:
        entry = next((c for c in lock.get("creatures", []) if c.get("id") == creature), None)
    if entry is None:
        return _check("lock", False, f"{repo.name}/{AC.LOCK} does not list '{creature}' (adopt the model first)")
    hashes = entry.get("hashes", {})
    wrong = [k for k in ("interface_sha256", "morphology_sha256", "physics_sha256") if hashes.get(k) != sidecar.get(k)]
    if wrong:
        return _check("lock", False, f"the brain was trained on another '{creature}': {', '.join(wrong)} differ")
    portable = sidecar.get("scope") == "portable" and sidecar.get("ready") is True and sidecar.get("portable") is True
    posture = (
        sidecar.get("scope") == "posture"
        and sidecar.get("ready") is True
        and sidecar.get("posture") in ("gantry", "supine")
    )
    if not (portable or posture) and not allow_dev:
        why = (
            f"its scope is {sidecar.get('scope')!r}, not 'portable' or 'posture'"
            if sidecar.get("scope") not in ("portable", "posture")
            else "it is not ready"
        )
        return _check(
            "lock",
            False,
            f"the brain is not portable/posture-ready (R41/R50, v4 scope/ready: {why}), "
            "so an app other than its trainer refuses it",
        )
    if portable:
        note = "portable"
    elif posture:
        note = f"posture ({sidecar.get('posture')})"
    else:
        note = "dev/sandbox (--allow-dev)"
    return _check("lock", True, f"{repo.name} lists '{creature}' with this brain's three hashes; {note}")


def check_runtime(runtime_dir: Path | None, creature: str, repo: Path | None = None) -> tuple[dict, Path | None]:
    """Every generated runtime for the creature is current; returns (check, the .py runtime to drive with or None).
    When runtime_dir is None and repo is given, verifies the deployed native contract copy under unite/models/."""
    if runtime_dir is None and repo is not None:
        deployed = repo / "unite" / "models" / creature / "contract.json"
        if not deployed.is_file():
            return _check(
                "runtime",
                False,
                f"no {deployed.relative_to(repo)} and no --runtime-dir: deploy the model into the app",
            ), None
        want = EC.load_contract(creature)["hashes"]
        got = json.loads(deployed.read_text(encoding="utf-8")).get("hashes", {})
        wrong = [k for k in ("interface_sha256", "morphology_sha256", "physics_sha256") if got.get(k) != want.get(k)]
        if wrong:
            return _check(
                "runtime",
                False,
                f"unite/models/{creature}/contract.json differs from the contract ({', '.join(wrong)})",
            ), None
        return _check(
            "runtime", True, f"unite/models/{creature}/contract.json matches the contract (native runtime)"
        ), None
    if runtime_dir is None or not runtime_dir.is_dir():
        return _check("runtime", False, f"no runtime folder ({runtime_dir}): adopt the model into the app"), None
    contract = EC.load_contract(creature)
    found, stale = [], []
    for lang, render in AC.RENDER.items():
        path = runtime_dir / AC._runtime_name(creature, lang)
        if path.is_file():
            found.append(path.name)
            if path.read_text(encoding="utf-8") != render(contract):
                stale.append(path.name)
    if not found:
        missing = f"no {creature}.gen.* in {runtime_dir.name}: adopt the model into the app"
        return _check("runtime", False, missing), None
    if stale:
        return _check("runtime", False, f"{', '.join(stale)} differ from the contract: re-run adopt_creature.py"), None
    py = runtime_dir / AC._runtime_name(creature, "py")
    verb = "matches" if len(found) == 1 else "match"
    return _check("runtime", True, f"{', '.join(found)} {verb} the contract"), py if py.is_file() else None


def _load_runtime(creature: str, py: Path | None, tmp: Path):
    """The generated Python runtime: the app's own when it has one, else the same contract rendered fresh."""
    if py is None:
        py = tmp / AC._runtime_name(creature, "py")
        py.write_text(EC.render_py(EC.load_contract(creature)), encoding="utf-8")
    spec = importlib.util.spec_from_file_location(f"unite_runtime_{creature}", py)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def drive(
    brain_dir: Path,
    sidecar: dict,
    card: dict,
    runtime,
    seconds: float,
    out: Path,
    width: int = 480,
    height: int = 300,
    fps: float = 12.5,
    *,
    allow_dev: bool = False,
) -> tuple[list[dict], dict]:
    """Roll the brain out with the runtime's observation; (checks, numbers)."""
    import mujoco
    import onnxruntime as ort
    import render_brain as RB
    import unite_eval as E
    import unite_posture as P
    import unite_train as U

    creature = sidecar["creature"]
    skill = str((card.get("skill") or {}).get("name") or sidecar.get("skill") or "stand")
    task = E.skill_task(skill)
    posture = P.posture_of(skill)
    if posture != P.STANDING:
        sd = P.skill_def(skill) or {}
        scmd = sd.get("command") or {}
        cmd = np.array(
            [0.5 * (float(scmd[k][0]) + float(scmd[k][1])) if k in scmd else 0.0 for k in ("vx", "vy", "wz")],
            dtype=np.float64,
        )
    else:
        mid = [0.5 * (task[k][0] + task[k][1]) for k in ("vx", "vy", "wz")]
        cmd = np.array(mid if task.get("kind") == "locomotion" else [0.0, 0.0, 0.0])

    env = U.RealEarthEnv(creature, skill, seed=0)

    def fixed_cmd(latch: bool = False):
        env.cmd = cmd.copy()
        env.cmd_timer = 1 << 30

    env._sample_cmd = fixed_cmd
    obs = RB._deterministic_reset(env)  # also yaw 0: the creature starts facing +x

    sess = ort.InferenceSession(str(brain_dir / "policy.onnx"), providers=["CPUExecutionProvider"])
    in_name = sess.get_inputs()[0].name
    jm = env.jm
    names = {ri: jn for ri, jn in jm["jnt"].items()}

    RB.show_bare_bodies(env.m)
    renderer = mujoco.Renderer(env.m, height, width)
    cam = RB._camera(mujoco, RB._auto_distance(creature), posture=posture)
    every = max(1, int(round(1.0 / (fps * env.control_dt))))
    frames = []

    steps = int(round(seconds / env.control_dt))
    worst_obs = 0.0
    worst_ctrl = 0.0
    fell_at = None
    start = env.d.qpos[0:2].copy()
    prev_act = None
    for t in range(steps):
        d = env.d
        app_obs = np.asarray(
            runtime.build_obs(
                joint_pos={jn: float(d.qpos[jm["qpos"][ri]]) for ri, jn in names.items()},
                joint_vel={jn: float(d.qvel[jm["qvel"][ri]]) for ri, jn in names.items()},
                pelvis_quat=d.qpos[3:7] if env.m.nq >= 7 else (1.0, 0.0, 0.0, 0.0),
                pelvis_angvel=d.qvel[3:6] if env.m.nv >= 6 else (0.0, 0.0, 0.0),
                prev_action=prev_act,
                command=env.cmd,
                gait_phase=env.gait_phase,
            ),
            dtype=np.float32,
        )
        worst_obs = max(worst_obs, float(np.max(np.abs(app_obs - obs))))
        act = sess.run(None, {in_name: app_obs.reshape(1, -1)})[0].reshape(-1).astype(np.float32)
        targets = runtime.map_action(act.tolist())
        q_before = env.d.qpos[env._act_qadr].copy()
        last_before = env.guard_last.copy() if env.guard_last is not None else q_before.copy()
        obs, _r, term, _trunc, _info = env.step(act)
        exp_ctrl = np.array(
            [
                targets.get(names[int(ri)], float(env.d.ctrl[ai]))
                for ri, ai in zip(env._act_ri, env._act_ai, strict=True)
            ],
            dtype=np.float64,
        )
        if env.guard is not None:
            exp_ctrl = env.guard.apply(exp_ctrl, last_before, q_before)
        worst_ctrl = max(worst_ctrl, float(np.max(np.abs(env.d.ctrl[env._act_ai] - exp_ctrl))))
        prev_act = act
        if term and fell_at is None:
            fell_at = round((t + 1) * env.control_dt, 2)
        if t % every == 0:
            renderer.update_scene(env.d, cam)
            frames.append(renderer.render().copy())
    renderer.close()
    RB._save_gif(frames, out / "clip.gif", int(round(1.0 / (every * env.control_dt))))

    moved = float(np.linalg.norm(env.d.qpos[0:2] - start))
    checks = [
        _check(
            "observation",
            worst_obs <= OBS_TOLERANCE,
            f"the app's runtime builds the observation the brain trained on (largest difference {worst_obs:.1e})",
        ),
        _check(
            "actions",
            worst_ctrl <= OBS_TOLERANCE,
            f"the app's runtime turns the brain's outputs into the trainer's joint targets ({worst_ctrl:.1e})",
        ),
        _check(
            "stays up",
            fell_at is None,
            "no fall in " + f"{seconds:g} s" if fell_at is None else f"fell after {fell_at} s",
        ),
    ]
    numbers = {
        "skill": skill,
        "command": [round(float(v), 3) for v in cmd],
        "seconds": seconds,
        "moved_m": round(moved, 3),
        "fell_at_s": fell_at,
        "obs_max_diff": worst_obs,
        "ctrl_max_diff": worst_ctrl,
    }
    return checks, numbers


def accept(
    repo: Path, brain_dir: Path, runtime_dir: Path | None, out: Path, seconds: float, *, allow_dev: bool = False
) -> dict:
    sidecar = json.loads((brain_dir / "policy.json").read_text(encoding="utf-8"))
    card_path = brain_dir / str(sidecar.get("training_card") or "policy.training.json")
    card = json.loads(card_path.read_text(encoding="utf-8")) if card_path.is_file() else {}
    creature = str(sidecar.get("creature", ""))
    out.mkdir(parents=True, exist_ok=True)
    print(f"Acceptance check of {brain_dir.name} ({creature}) for {repo.name}, outside the app's engine:")

    checks = [check_lock(repo, sidecar, allow_dev=allow_dev)]
    runtime_check, py = check_runtime(runtime_dir, creature, repo=repo)
    checks.append(runtime_check)
    numbers: dict = {}
    refused = next((c["detail"] for c in checks if not c["ok"]), None)
    if refused is None:  # the app would load it: now does it do its job
        with tempfile.TemporaryDirectory() as tmp:
            runtime = _load_runtime(creature, py, Path(tmp))
            more, numbers = drive(brain_dir, sidecar, card, runtime, seconds, out, allow_dev=allow_dev)
        checks += more
    accepted = refused is None and all(c["ok"] for c in checks)
    verdict = {
        "app": repo.name,
        "mode": "runtime",
        "brain": brain_dir.name,
        "creature": creature,
        "accepted": accepted,
        "refused": refused,
        "checks": checks,
        **numbers,
        "clip": "clip.gif" if (out / "clip.gif").is_file() else None,
    }
    (out / "verdict.json").write_text(json.dumps(verdict, indent=2) + "\n", encoding="utf-8")
    return verdict


def selftest() -> int:
    """A zero-action brain for the R1: lock + runtime pass, a lock without it refuses."""
    import unite_eval as E

    creature = "unitree_r1_a5"
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        repo, brain = root / "App", root / "App" / "data" / "models" / "zero"
        brain.mkdir(parents=True)
        E._zero_policy(creature, brain / "policy.onnx")
        c = EC.load_contract(creature)
        sidecar = {
            "creature": creature,
            "scope": "portable",
            "ready": True,
            "portable": True,
            **{k: c["hashes"][k] for k in ("interface_sha256", "morphology_sha256", "physics_sha256")},
        }
        (brain / "policy.json").write_text(json.dumps(sidecar), encoding="utf-8")
        (brain / "policy.training.json").write_text(json.dumps({"skill": {"name": "stand"}}), encoding="utf-8")

        v = accept(repo, brain, repo / "unite", root / "out", 1.0)  # no lock yet: refused before driving
        assert not v["accepted"] and "contracts.lock.json is missing" in v["refused"], v
        assert AC.adopt(repo, [creature], ["py", "cpp"], repo / "unite", check=False) == 0
        v = accept(repo, brain, repo / "unite", root / "out", 1.0)
        assert [ch["name"] for ch in v["checks"]][:4] == ["lock", "runtime", "observation", "actions"], v
        assert all(ch["ok"] for ch in v["checks"][:4]), v
        assert (root / "out" / "clip.gif").is_file() and (root / "out" / "verdict.json").is_file()
        (repo / "unite" / AC._runtime_name(creature, "cpp")).write_text("// edited\n", encoding="utf-8")
        v = accept(repo, brain, repo / "unite", root / "out", 1.0)
        assert not v["accepted"] and "differ from the contract" in v["refused"], v
        sidecar["portable"], sidecar["ready"] = False, False
        (brain / "policy.json").write_text(json.dumps(sidecar), encoding="utf-8")
        v = accept(repo, brain, repo / "unite", root / "out", 1.0)
        assert not v["accepted"] and "not portable" in v["refused"], v

        # v1 single-creature lock + native deployed contract.json (no --runtime-dir)
        v1_repo = root / "NativeApp"
        model_dir = v1_repo / "unite" / "models" / creature
        model_dir.mkdir(parents=True)
        (v1_repo / AC.LOCK).write_text(json.dumps({"creature": creature, "hashes": c["hashes"]}), encoding="utf-8")
        (model_dir / "contract.json").write_text(json.dumps({"hashes": c["hashes"]}), encoding="utf-8")
        posture_sc = dict(sidecar, scope="posture", posture="gantry", ready=True, portable=False)
        assert check_lock(v1_repo, posture_sc)["ok"], posture_sc
        rt_chk, rt_py = check_runtime(None, creature, repo=v1_repo)
        assert rt_chk["ok"] and rt_py is None, rt_chk
        assert not check_lock(v1_repo, dict(posture_sc, ready=False))["ok"]
    print("accept_app selftest: OK")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--repo", type=Path, help="the app repo (holds contracts.lock.json)")
    ap.add_argument("--brain-dir", type=Path, help="the exported brain folder (policy.onnx, policy.json, card)")
    ap.add_argument("--runtime-dir", type=Path, help="where the app's generated runtimes are (<creature>.gen.*)")
    ap.add_argument("--out", type=Path, help="where clip.gif and verdict.json go")
    ap.add_argument("--seconds", type=float, default=8.0)
    ap.add_argument("--allow-dev", action="store_true", help="allow dev/sandbox brains (non-portable) for E2E checks")
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args()
    if a.selftest:
        return selftest()
    if not (a.repo and a.brain_dir and a.out):
        ap.error("--repo, --brain-dir and --out are required")
    if not (a.brain_dir / "policy.json").is_file() or not (a.brain_dir / "policy.onnx").is_file():
        print(
            json.dumps(
                {
                    "app": a.repo.name,
                    "mode": "runtime",
                    "accepted": False,
                    "refused": f"no policy.onnx + policy.json in {a.brain_dir}",
                }
            )
        )
        return 2
    v = accept(
        a.repo.resolve(),
        a.brain_dir.resolve(),
        a.runtime_dir.resolve() if a.runtime_dir else None,
        a.out.resolve(),
        a.seconds,
        allow_dev=a.allow_dev,
    )
    print(json.dumps(v, separators=(",", ":")))
    return 0 if v["accepted"] else 1


if __name__ == "__main__":
    sys.exit(main())
