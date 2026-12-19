# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.1.0",
#   "numpy==2.5.5",
#   "onnxruntime==1.32.0",
#   "pillow==13.0.0",
# ]
# ///
"""Render a UNITE creature, or one of its brains, to an animated GIF plus a reference trajectory.

Two modes:

    # a brain: roll it out on nominal Earth (no randomisation, no noise) and film it
    python render_brain.py --creature unitree_r1_a5 --onnx runs/x/policy.onnx --gif out.gif --ref out.ref.json

    # no brain: a turntable of the creature in its home keyframe (physics paused)
    python render_brain.py --creature unitree_r1_a5 --gif unitree_r1_a5.gif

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
import io
import json
import sys
import tempfile
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pocontract_lib as L  # noqa: E402
import unite_posture as P  # noqa: E402
import unite_train as U  # noqa: E402

REF_VERSION = 1
WEBP_QUALITY = 70  # gallery clips: Pillow's default (80, fast method) doubles the file for no visible gain


def _sha256(p: Path) -> str:
    h = hashlib.sha256()
    with p.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def _camera(mujoco, distance: float, posture: str = P.STANDING):
    cam = mujoco.MjvCamera()
    cam.type = mujoco.mjtCamera.mjCAMERA_TRACKING
    cam.trackbodyid = 1
    if posture == "supine":
        cam.distance = min(distance, 1.85)
        cam.elevation = -28.0
        cam.azimuth = 125.0
    elif posture == "gantry":
        cam.distance = min(distance, 2.2)
        cam.elevation = -10.0
        cam.azimuth = 165.0
    else:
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
    visible_bodies = {int(m.geom_bodyid[g]) for g in range(m.ngeom) if m.geom_group[g] <= 2 and m.geom_rgba[g, 3] > 0}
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
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.suffix.lower() == ".webp":
        # The site's gallery clips. Pillow's WebP defaults make a clip twice the size for no visible gain; these
        # settings match the committed clips (about 240 KB for 6 s at 240x180).
        rgb = [im.convert("RGB") for im in imgs]
        rgb[0].save(
            path,
            save_all=True,
            append_images=rgb[1:],
            duration=int(round(1000 / fps)),
            loop=0,
            quality=WEBP_QUALITY,
            method=6,
        )
        return
    # One shared palette keeps the file small and stops the floor checker from flickering.
    pal = imgs[len(imgs) // 2].quantize(colors=128, method=Image.Quantize.MEDIANCUT)
    q = [im.quantize(palette=pal, dither=Image.Dither.NONE) for im in imgs]
    q[0].save(
        path, save_all=True, append_images=q[1:], duration=int(round(1000 / fps)), loop=0, optimize=True, disposal=1
    )


def _deterministic_reset(env) -> np.ndarray:
    """RealEarthEnv.reset(0.0) adds N(0, 0.03) to every role joint; put them back on the defaults."""
    import mujoco

    env.reset(0.0)
    if getattr(env, "posture", P.STANDING) != P.STANDING and getattr(env, "key_state", None) is not None:
        env.d.qpos[:] = env.key_state["qpos"]
    for ri, qp in env.jm["qpos"].items():
        env.d.qpos[qp] = env.jm["default"][ri]
    env.d.qvel[:] = 0.0
    if getattr(env, "anchor", -1) >= 0:
        P.place_anchor(env.m, env.d, env.anchor)
    mujoco.mj_forward(env.m, env.d)
    env.gait_phase = 0.0
    env.push_timer = 1 << 30  # no pushes on nominal Earth
    return env._obs()


def rollout(
    creature: str,
    onnx: Path | None,
    seconds: float,
    cmd: tuple[float, float, float],
    width: int,
    height: int,
    fps: int,
    distance: float,
    render: bool = True,
    skill: str | None = None,
):
    """Roll the brain out; return (frames, ref dict)."""
    import mujoco

    sk = skill or ("stand" if not any(cmd) else "walk")
    posture = P.posture_of(sk)
    env = U.RealEarthEnv(creature, sk, seed=0)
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
    cam = _camera(mujoco, distance, posture=posture)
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
        "skill": sk,
        "posture": posture,
        "policy_sha256": _sha256(onnx) if onnx is not None else None,
        "interface_sha256": env.c["hashes"]["interface_sha256"],
        "physics_sha256": env.c["hashes"]["physics_sha256"],
        "mujoco_version": mujoco.__version__,
        "control_dt": env.control_dt,
        "decimation": env.decimation,
        "command": list(cmd),
        "steps": steps,
        "fell_at_step": fell_at,
        "reset": f"{posture} keyframe, every role joint at contract default, qvel 0, no noise",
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


FRONT_AZIMUTH = 180.0  # the camera sits on +x looking back down -x: UNITE bodies face +x, so this is their front


def _orbit(m, d, lo: np.ndarray, hi: np.ndarray, width: int, height: int, n: int) -> list[np.ndarray]:
    """n frames of one camera turn around the box lo..hi from its front, backed off so it fits at every angle."""
    import mujoco

    renderer = mujoco.Renderer(m, height, width)
    cam = mujoco.MjvCamera()
    cam.type = mujoco.mjtCamera.mjCAMERA_FREE
    cam.lookat[:] = (lo + hi) / 2
    tan_v = np.tan(np.radians(m.vis.global_.fovy / 2))
    tan_h = tan_v * width / height
    across = float(np.hypot(hi[0] - lo[0], hi[1] - lo[1]))  # the widest the body gets from any side
    cam.distance = 1.1 * max(float(hi[2] - lo[2]) / 2 / tan_v, across / 2 / tan_h) + across / 2
    cam.elevation = -8.0
    frames = []
    for i in range(n):
        cam.azimuth = FRONT_AZIMUTH + 360.0 * i / n
        renderer.update_scene(d, cam)
        frames.append(renderer.render().copy())
    renderer.close()
    return frames


_MESH_STAGE = """<mujoco model="mesh_stage">
  <asset>
    <texture type="2d" name="groundplane" builtin="checker" mark="edge" rgb1="0.25 0.27 0.3" rgb2="0.15 0.16 0.18"
      markrgb="1 1 1" width="300" height="300"/>
    <material name="groundplane" texture="groundplane" texuniform="true" texrepeat="5 5" reflectance="0"/>
  </asset>
  <worldbody>
    <light name="sun" pos="0 0 3" dir="0 0 -1" directional="true" diffuse="0.8 0.8 0.8"/>
    <geom name="floor" type="plane" size="0 0 0.05" material="groundplane"/>
    <body name="skin"/>
  </worldbody>
</mujoco>"""


def read_skin(path: Path) -> tuple[np.ndarray, np.ndarray, list[float], np.ndarray | None, bytes | None]:
    """The skin.glb mesh in its bind pose (= home), MuJoCo Z-up: (vertices, triangles, base colour rgba, uv, image).

    UNITE skins (R47) are glTF 2.0 binary, metres, Y-up, vertices stored in the bind pose; every primitive is
    concatenated. POSITION, indices, the material's baseColorFactor and, when every primitive has TEXCOORD_0 and
    one embedded base-colour texture is shared, the UVs and that image's bytes.
    """
    import struct

    raw = path.read_bytes()
    jlen = struct.unpack_from("<I", raw, 12)[0]
    g = json.loads(raw[20 : 20 + jlen])
    off = 20 + jlen
    blen = struct.unpack_from("<I", raw, off)[0]
    binchunk = raw[off + 8 : off + 8 + blen]
    dtypes = {5120: np.int8, 5121: np.uint8, 5122: np.int16, 5123: np.uint16, 5125: np.uint32, 5126: np.float32}
    sizes = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4}

    def accessor(i: int) -> np.ndarray:
        a = g["accessors"][i]
        v = g["bufferViews"][a["bufferView"]]
        dt = np.dtype(dtypes[a["componentType"]])
        k = sizes[a["type"]]
        start = v.get("byteOffset", 0) + a.get("byteOffset", 0)
        stride = v.get("byteStride", 0) or dt.itemsize * k
        rows = (
            [np.frombuffer(binchunk, dt, k, start + r * stride) for r in range(a["count"])]
            if stride != dt.itemsize * k
            else [np.frombuffer(binchunk, dt, a["count"] * k, start)]
        )
        return np.concatenate(rows).reshape(a["count"], k)

    verts, faces, uvs, rgba = [], [], [], [0.72, 0.74, 0.78, 1.0]
    textures: set[int] = set()
    base = 0
    for mesh in g["meshes"]:
        for p in mesh["primitives"]:
            if p.get("mode", 4) != 4:
                continue  # triangles only
            v = accessor(p["attributes"]["POSITION"]).astype(np.float64)
            f = accessor(p["indices"]).reshape(-1, 3) if "indices" in p else np.arange(len(v)).reshape(-1, 3)
            verts.append(v)
            faces.append(f.astype(np.int64) + base)
            uvs.append(
                accessor(p["attributes"]["TEXCOORD_0"]).astype(np.float64) if "TEXCOORD_0" in p["attributes"] else None
            )
            base += len(v)
            if "material" in p:
                pbr = g["materials"][p["material"]].get("pbrMetallicRoughness", {})
                rgba = pbr.get("baseColorFactor", rgba)
                if "baseColorTexture" in pbr:
                    textures.add(int(pbr["baseColorTexture"]["index"]))
    yup = np.concatenate(verts)
    zup = np.stack([yup[:, 0], -yup[:, 2], yup[:, 1]], axis=1)  # glTF Y-up -> MuJoCo Z-up (inverse of build_skin)
    uv, image = None, None
    if len(textures) == 1 and all(u is not None for u in uvs):
        src = g["images"][g["textures"][textures.pop()]["source"]]
        if "bufferView" in src:
            view = g["bufferViews"][src["bufferView"]]
            image = bytes(binchunk[view.get("byteOffset", 0) : view.get("byteOffset", 0) + view["byteLength"]])
            uv = np.concatenate(uvs)
    return zup, np.concatenate(faces), list(rgba), uv, image


def turntable_mesh(creature: str, seconds: float, width: int, height: int, fps: int) -> list[np.ndarray] | None:
    """A turntable of the creature's rig + skinned mesh (skin.glb) in its bind pose (= home), or None without one.

    The camera starts at the front and turns once around the mesh, which is drawn in MuJoCo on the training floor.
    """
    import mujoco

    path = L.CREATURES / creature / "skin.glb"
    if not path.is_file():
        return None
    verts, faces, rgba, uv, image = read_skin(path)
    spec = mujoco.MjSpec.from_string(_MESH_STAGE)
    mesh = spec.add_mesh()
    mesh.name = "skin"
    mesh.uservert = verts.astype(np.float32).ravel().tolist()
    mesh.userface = faces.astype(np.int32).ravel().tolist()
    mesh.inertia = mujoco.mjtMeshInertia.mjMESH_INERTIA_SHELL  # an open surface has no volume
    geom = spec.body("skin").add_geom()
    geom.type = mujoco.mjtGeom.mjGEOM_MESH
    geom.meshname = "skin"
    geom.rgba = rgba
    geom.contype = geom.conaffinity = 0
    if image is not None:
        # the embedded base-colour texture; MuJoCo's texture rows and glTF's UVs share v = 0 at the image top
        from PIL import Image

        rgb = np.asarray(Image.open(io.BytesIO(image)).convert("RGB"), dtype=np.uint8)
        tex = spec.add_texture()
        tex.name = "skin_tex"
        tex.type = mujoco.mjtTexture.mjTEXTURE_2D
        tex.width, tex.height, tex.nchannel = rgb.shape[1], rgb.shape[0], 3
        tex.data = rgb.tobytes()
        mat = spec.add_material()
        mat.name = "skin_mat"
        mat.textures[mujoco.mjtTextureRole.mjTEXROLE_RGB] = "skin_tex"
        mesh.usertexcoord = uv.astype(np.float32).ravel().tolist()
        geom.material = "skin_mat"
        geom.rgba = [1.0, 1.0, 1.0, 1.0]
    m = spec.compile()
    d = mujoco.MjData(m)
    mujoco.mj_forward(m, d)
    return _orbit(m, d, verts.min(axis=0), verts.max(axis=0), width, height, int(round(seconds * fps)))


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
    ap.add_argument("--mesh-gif", type=Path, help="write a turntable of skin.glb, from the front")
    ap.add_argument("--seconds", type=float, default=6.0)
    ap.add_argument("--skill", help="skill name (sets posture physics for UNITE v3.2 gantry/supine skills)")
    ap.add_argument("--cmd", type=float, nargs=3, default=(0.0, 0.0, 0.0), metavar=("VX", "VY", "WZ"))
    ap.add_argument("--width", type=int, default=320)
    ap.add_argument("--height", type=int, default=240)
    ap.add_argument("--fps", type=int, default=25)
    ap.add_argument("--distance", type=float, help="camera distance (default by body kind)")
    a = ap.parse_args()

    if a.selftest:
        return selftest()
    if not a.creature or not (a.gif or a.ref or a.mesh_gif):
        ap.error("--creature and one of --gif/--ref/--mesh-gif are required")
    if not (L.CREATURES / a.creature / "contract.json").is_file():
        print(f"render_brain: no contract for creature '{a.creature}' (R28: report it, do not invent one)")
        return 2
    dist = a.distance or _auto_distance(a.creature)

    if a.mesh_gif:
        frames = turntable_mesh(a.creature, a.seconds, a.width, a.height, a.fps)
        if frames is None:
            print(f"render_brain: {a.creature} has no skin.glb; no mesh turntable")
        else:
            _save_gif(frames, a.mesh_gif, a.fps)
            print(f"WROTE {a.mesh_gif} (mesh turntable, {len(frames)} frames)")
        if not (a.gif or a.ref):
            return 0

    if a.onnx is None:
        if a.ref:
            ap.error("--ref needs --onnx")
        frames = turntable(a.creature, a.seconds, a.width, a.height, a.fps, dist)
        _save_gif(frames, a.gif, a.fps)
        print(f"WROTE {a.gif} (turntable, {len(frames)} frames)")
        return 0

    frames, ref = rollout(
        a.creature,
        a.onnx,
        a.seconds,
        tuple(a.cmd),
        a.width,
        a.height,
        a.fps,
        dist,
        render=a.gif is not None,
        skill=a.skill,
    )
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
        _f, r1 = rollout("unitree_r1_a5", None, 0.2, (0.0, 0.0, 0.0), 64, 48, 10, 3.0, render=False)
        _f, r2 = rollout("unitree_r1_a5", None, 0.2, (0.0, 0.0, 0.0), 64, 48, 10, 3.0, render=False)
        ok &= r1["qpos"] == r2["qpos"]  # the reset is deterministic
    print("render_brain selftest:", "OK" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
