# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.0.0",
#   "numpy==2.5.5",
#   "onnxruntime==1.32.0",
#   "pillow==13.0.0",
# ]
# ///
"""Render a UNITE creature, or one of its brains, to an animated GIF plus a reference trajectory.

Two modes:

    # a brain: roll it out on nominal Earth (no randomisation, no noise) and film it
    python render_brain.py --creature grandma --onnx runs/x/policy.onnx --gif out.gif --ref out.ref.json

    # no brain: a turntable of the creature in its home keyframe (physics paused)
    python render_brain.py --creature grandma --gif grandma.gif

The rollout uses `unite_train.RealEarthEnv` at `dr_scale=0`, so the brain sees exactly the
observation builder, action mapping, control rate and contract physics it was trained with. The
reset is made deterministic (every role joint at its contract default, no reset noise), so two
runs of this tool, and a live player that reimplements the same step, produce the same motion.

`--ref` writes that motion: `qpos` after every control step, the command, and the step at which
the creature fell (R36 termination), if it did. A live player (the PoPunkouterSoftware
`/global/unite` viewer) replays the brain in browser MuJoCo and compares its own qpos with this
file, so drift between the browser and the trainer shows instead of hiding.

Needs: mujoco, numpy, onnxruntime, Pillow. `--selftest` renders the turntable of every creature
and a short zero-action rollout to a temp folder.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
import tempfile
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pocontract_lib as L  # noqa: E402
import unite_train as U  # noqa: E402

REF_VERSION = 1


def _sha256(p: Path) -> str:
    h = hashlib.sha256()
    with p.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def _camera(mujoco, distance: float):
    cam = mujoco.MjvCamera()
    cam.type = mujoco.mjtCamera.mjCAMERA_TRACKING
    cam.trackbodyid = 1
    cam.distance = distance
    cam.elevation = -12.0
    cam.azimuth = 135.0
    return cam


def show_bare_bodies(m) -> int:
    """Draw the collision shapes of bodies that have nothing visible (G1's limbs are group-3 capsules only).

    MuJoCo hides geom groups 3+ by default. A body whose only geoms sit there would render as empty space,
    so those geoms move to group 2 and become opaque. Groups and colours are render-only: the physics is
    unchanged. The live player applies the same rule. Returns how many geoms it changed.
    """
    visible_bodies = {int(m.geom_bodyid[g]) for g in range(m.ngeom)
                      if m.geom_group[g] <= 2 and m.geom_rgba[g, 3] > 0}
    changed = 0
    for g in range(m.ngeom):
        b = int(m.geom_bodyid[g])
        if b > 0 and m.geom_group[g] == 3 and b not in visible_bodies:
            m.geom_group[g] = 2
            m.geom_rgba[g] = [0.62, 0.66, 0.72, 1.0]
            changed += 1
    return changed


def _save_gif(frames: list[np.ndarray], path: Path, fps: int) -> None:
    from PIL import Image

    imgs = [Image.fromarray(f) for f in frames]
    # One shared palette keeps the file small and stops the floor checker from flickering.
    pal = imgs[len(imgs) // 2].quantize(colors=128, method=Image.Quantize.MEDIANCUT)
    q = [im.quantize(palette=pal, dither=Image.Dither.NONE) for im in imgs]
    path.parent.mkdir(parents=True, exist_ok=True)
    q[0].save(path, save_all=True, append_images=q[1:], duration=int(round(1000 / fps)), loop=0,
              optimize=True, disposal=1)


def _deterministic_reset(env) -> np.ndarray:
    """RealEarthEnv.reset(0.0) adds N(0, 0.03) to every role joint; put them back on the defaults."""
    import mujoco

    env.reset(0.0)
    for ri, qp in env.jm["qpos"].items():
        env.d.qpos[qp] = env.jm["default"][ri]
    env.d.qvel[:] = 0.0
    mujoco.mj_forward(env.m, env.d)
    env.push_timer = 1 << 30  # no pushes on nominal Earth
    return env._obs()


def rollout(creature: str, onnx: Path | None, seconds: float, cmd: tuple[float, float, float],
            width: int, height: int, fps: int, distance: float, render: bool = True):
    """Roll the brain out; return (frames, ref dict)."""
    import mujoco

    skill = "stand" if not any(cmd) else "walk"
    env = U.RealEarthEnv(creature, skill, seed=0)
    cmd_arr = np.asarray(cmd, dtype=np.float64)

    def fixed_cmd():
        env.cmd = cmd_arr.copy()
        env.cmd_timer = 1 << 30

    env._sample_cmd = fixed_cmd  # a constant command, so a live player can reproduce it
    obs = _deterministic_reset(env)

    sess = None
    if onnx is not None:
        import onnxruntime as ort

        sess = ort.InferenceSession(str(onnx), providers=["CPUExecutionProvider"])
        in_name = sess.get_inputs()[0].name

    if render:
        show_bare_bodies(env.m)
    renderer = mujoco.Renderer(env.m, height, width) if render else None
    cam = _camera(mujoco, distance)
    steps = int(round(seconds / env.control_dt))
    every = max(1, int(round(1.0 / (fps * env.control_dt))))
    frames: list[np.ndarray] = []
    qpos_log = [np.round(env.d.qpos, 6).tolist()]
    fell_at = None

    for t in range(steps):
        if sess is not None:
            act = sess.run(None, {in_name: obs.reshape(1, -1).astype(np.float32)})[0].reshape(-1)
        else:
            act = np.zeros(len(env.jm["roles"]), dtype=np.float32)
        obs, _r, term, _trunc, _info = env.step(act)
        qpos_log.append(np.round(env.d.qpos, 6).tolist())
        if term and fell_at is None:
            fell_at = t + 1
        if renderer is not None and t % every == 0:
            renderer.update_scene(env.d, cam)
            frames.append(renderer.render().copy())

    if renderer is not None:
        renderer.close()

    ref = {
        "ref_version": REF_VERSION,
        "creature": creature,
        "policy_sha256": _sha256(onnx) if onnx is not None else None,
        "interface_sha256": env.c["hashes"]["interface_sha256"],
        "physics_sha256": env.c["hashes"]["physics_sha256"],
        "mujoco_version": mujoco.__version__,
        "control_dt": env.control_dt,
        "decimation": env.decimation,
        "command": list(cmd),
        "steps": steps,
        "fell_at_step": fell_at,
        "reset": "home keyframe, every role joint at contract default, qvel 0, no noise",
        "qpos": qpos_log,
    }
    return frames, ref


def turntable(creature: str, seconds: float, width: int, height: int, fps: int, distance: float):
    import mujoco

    m, _c = U.E._build_eval_model(creature)
    d = mujoco.MjData(m)
    mujoco.mj_resetData(m, d)
    if m.nkey > 0:
        mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    show_bare_bodies(m)
    renderer = mujoco.Renderer(m, height, width)
    cam = _camera(mujoco, distance)
    n = int(round(seconds * fps))
    frames = []
    for i in range(n):
        cam.azimuth = 135.0 + 360.0 * i / n
        renderer.update_scene(d, cam)
        frames.append(renderer.render().copy())
    renderer.close()
    return frames


def _auto_distance(creature: str) -> float:
    """Frame the body by its standing height: 3.6x the root height in the home keyframe."""
    import mujoco

    m, _c = U.E._build_eval_model(creature)
    d = mujoco.MjData(m)
    if m.nkey > 0:
        mujoco.mj_resetDataKeyframe(m, d, 0)
    mujoco.mj_forward(m, d)
    home_z = float(d.qpos[2]) if m.nq >= 3 else 0.7
    return float(np.clip(3.6 * home_z, 1.0, 4.0))


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--selftest", action="store_true")
    ap.add_argument("--creature")
    ap.add_argument("--onnx", type=Path, help="brain to roll out; omit for a turntable of the body")
    ap.add_argument("--gif", type=Path)
    ap.add_argument("--ref", type=Path, help="write the reference trajectory (brain mode only)")
    ap.add_argument("--seconds", type=float, default=6.0)
    ap.add_argument("--cmd", type=float, nargs=3, default=(0.0, 0.0, 0.0), metavar=("VX", "VY", "WZ"))
    ap.add_argument("--width", type=int, default=320)
    ap.add_argument("--height", type=int, default=240)
    ap.add_argument("--fps", type=int, default=25)
    ap.add_argument("--distance", type=float, help="camera distance (default by body kind)")
    a = ap.parse_args()

    if a.selftest:
        return selftest()
    if not a.creature or not (a.gif or a.ref):
        ap.error("--creature and one of --gif/--ref are required")
    if not (L.CREATURES / a.creature / "contract.json").is_file():
        print(f"render_brain: no contract for creature '{a.creature}' (R28: report it, do not invent one)")
        return 2
    dist = a.distance or _auto_distance(a.creature)

    if a.onnx is None:
        if a.ref:
            ap.error("--ref needs --onnx")
        frames = turntable(a.creature, a.seconds, a.width, a.height, a.fps, dist)
        _save_gif(frames, a.gif, a.fps)
        print(f"WROTE {a.gif} (turntable, {len(frames)} frames)")
        return 0

    frames, ref = rollout(a.creature, a.onnx, a.seconds, tuple(a.cmd), a.width, a.height, a.fps, dist,
                          render=a.gif is not None)
    if a.gif:
        _save_gif(frames, a.gif, a.fps)
        print(f"WROTE {a.gif} ({len(frames)} frames)")
    if a.ref:
        a.ref.parent.mkdir(parents=True, exist_ok=True)
        a.ref.write_text(json.dumps(ref, separators=(",", ":")), encoding="utf-8")
        print(f"WROTE {a.ref} (steps={ref['steps']}, fell_at_step={ref['fell_at_step']})")
    return 0


def selftest() -> int:
    ok = True
    with tempfile.TemporaryDirectory() as tmp:
        t = Path(tmp)
        for cdir in sorted(p for p in L.CREATURES.iterdir() if (p / "contract.json").is_file()):
            frames = turntable(cdir.name, 0.4, 64, 48, 10, _auto_distance(cdir.name))
            _save_gif(frames, t / f"{cdir.name}.gif", 10)
            ok &= (t / f"{cdir.name}.gif").stat().st_size > 0
        _f, r1 = rollout("grandma", None, 0.2, (0.0, 0.0, 0.0), 64, 48, 10, 3.0, render=False)
        _f, r2 = rollout("grandma", None, 0.2, (0.0, 0.0, 0.0), 64, 48, 10, 3.0, render=False)
        ok &= r1["qpos"] == r2["qpos"]  # the reset is deterministic
    print("render_brain selftest:", "OK" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
