# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.1.0",
#   "numpy==2.5.5",
# ]
# ///
"""UNITE eyes v1 (RULES.md R48, docs/EYES.md): the reference ray-cast vision for the app-level (Tier 2) policy.

A fan of 27 rays (3 elevations x 9 azimuths, eyes.json) leaves the creature's eye point in its heading frame (yaw
only, gravity-aligned). Each ray reports its hit distance divided by the creature's range (1 when nothing is hit
within it) and a one-hot class of what it hit: none, ground, static, agent, object (162 floats). The creature's own
geoms are see-through. This is the definition every app's implementation (MuJoCo or Unreal line traces) must match:
eyes_golden/<id>.json holds the reference answer in a fixed test scene.

It is never an input of the Tier 1 motor brain: the v3 interface (131/28 humanoid, 67/12 worm and quadruped) is
unchanged, so every v3 brain still loads (a compatible minor, v3.1).

Classes, read from the scene (a MuJoCo app names its props this way; an Unreal app tags its actors, docs/EYES.md):
  ground  a plane or height field, or a geom named floor / terrain*
  agent   a geom whose root body is another creature: in `agents`, or named agent*
  object  a geom whose root body is named object*, or moves freely (a free joint) and is not an agent
  static  anything else (walls, props, the world's own boxes)

Usage:
    uv run docs/unite/tools/unite_eyes.py --check            # every creature against its golden (exit 1 on drift)
    uv run docs/unite/tools/unite_eyes.py --golden [ids...]  # (re)write eyes_golden/<id>.json
    uv run docs/unite/tools/unite_eyes.py --show unitree_r1_a5
"""

from __future__ import annotations

import argparse
import json
import math
import sys
from pathlib import Path

import mujoco
import numpy as np

UNITE = Path(__file__).resolve().parent.parent
CREATURES = UNITE / "creatures"
SPEC = UNITE / "eyes.json"
GOLDEN = UNITE / "eyes_golden"
CLASSES = ("none", "ground", "static", "agent", "object")
SELF_SKIPS = 32  # most own geoms one ray may pass through before it gives up
DIST_TOL = 1e-4  # normalised distance (1e-4 x range: 1 mm at 10 m)


def load_spec() -> dict:
    return json.loads(SPEC.read_text(encoding="utf-8"))


def ray_dirs(spec: dict) -> list[tuple[float, float]]:
    """(elevation, azimuth) in degrees, in the order of the output: elevation ascending, then azimuth ascending."""
    fan = spec["fan"]
    return [(el, az) for el in fan["elevations_deg"] for az in fan["azimuths_deg"]]


def root_of(m: mujoco.MjModel, body: int) -> int:
    return int(m.body_rootid[body])


class Eyes:
    """The eyes of one creature in a compiled scene: where they are and how they read the world."""

    def __init__(self, m: mujoco.MjModel, creature: str, spec: dict | None = None, root_body: str | None = None,
                 agents: tuple[str, ...] = ()):
        self.m = m
        self.spec = spec or load_spec()
        cfg = self.spec["creatures"][creature]
        self.range = float(cfg["range_m"])
        self.dirs = ray_dirs(self.spec)
        self.site = -1
        self.body = -1
        if "site" in cfg:
            self.site = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_SITE, cfg["site"])
            if self.site < 0:
                raise SystemExit(f"{creature}: no site {cfg['site']!r} for the eyes")
            self.body = int(m.site_bodyid[self.site])
        else:
            self.body = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_BODY, cfg["body"])
            if self.body < 0:
                raise SystemExit(f"{creature}: no body {cfg['body']!r} for the eyes")
        self.local = self._eye_point(cfg)
        self.root = root_of(m, mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_BODY, root_body) if root_body else self.body)
        ids = (mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_BODY, a) for a in agents)
        self.agent_roots = {root_of(m, b) for b in ids if b >= 0}

    def _eye_point(self, cfg: dict) -> np.ndarray:
        """The eye point in the eye body's frame (the site's own position for a site)."""
        m = self.m
        if self.site >= 0:
            return np.array(m.site_pos[self.site], dtype=float)
        geoms = [g for g in range(m.ngeom) if m.geom_bodyid[g] == self.body]
        eyes = [g for g in geoms if (mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_GEOM, g) or "").startswith("eye")]
        if eyes:
            return np.mean([m.geom_pos[g] for g in eyes], axis=0)
        if not geoms:
            return np.zeros(3)
        lo = np.min([m.geom_pos[g] - m.geom_rbound[g] for g in geoms], axis=0)
        hi = np.max([m.geom_pos[g] + m.geom_rbound[g] for g in geoms], axis=0)
        point = (lo + hi) / 2
        if cfg.get("at") == "front":
            point[0] = max(m.geom_pos[g][0] + _half_x(m, g) for g in geoms)
        return point

    def origin(self, d: mujoco.MjData) -> np.ndarray:
        if self.site >= 0:
            return np.array(d.site_xpos[self.site], dtype=float)
        return d.xpos[self.body] + d.xmat[self.body].reshape(3, 3) @ self.local

    def heading(self, d: mujoco.MjData) -> float:
        """The yaw of the creature's root body: its x axis projected on the ground."""
        x = d.xmat[self.root].reshape(3, 3)[:, 0]
        return math.atan2(x[1], x[0])

    def classify(self, geom: int) -> str:
        m = self.m
        name = mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_GEOM, geom) or ""
        if m.geom_type[geom] in (mujoco.mjtGeom.mjGEOM_PLANE, mujoco.mjtGeom.mjGEOM_HFIELD) or name == "floor" \
                or name.startswith("terrain"):
            return "ground"
        root = root_of(m, int(m.geom_bodyid[geom]))
        root_name = mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_BODY, root) or ""
        if root in self.agent_roots or root_name.startswith("agent"):
            return "agent"
        free = any(m.jnt_type[j] == mujoco.mjtJoint.mjJNT_FREE for j in range(m.njnt) if m.jnt_bodyid[j] == root)
        if root_name.startswith("object") or (free and root != 0):
            return "object"
        return "static"

    def cast(self, d: mujoco.MjData, origin: np.ndarray, direction: np.ndarray) -> tuple[float, int]:
        """Metres to the first geom that is not the creature's own (inf, -1 when none within range)."""
        start = origin.copy()
        travelled = 0.0
        hit = np.zeros(1, dtype=np.int32)
        for _ in range(SELF_SKIPS):
            dist = mujoco.mj_ray(self.m, d, start, direction, None, 1, -1, hit)
            if dist < 0 or travelled + dist > self.range:
                return math.inf, -1
            geom = int(hit[0])
            if root_of(self.m, int(self.m.geom_bodyid[geom])) != self.root:
                return travelled + dist, geom
            step = dist + 1e-6
            start = start + direction * step
            travelled += step
        return math.inf, -1

    def read(self, d: mujoco.MjData) -> tuple[np.ndarray, list[dict]]:
        """The 162 floats in order, plus each ray's detail (for goldens and debugging)."""
        origin = self.origin(d)
        yaw = self.heading(d)
        out, rays = [], []
        for el, az in self.dirs:
            direction = _unit(el, az + math.degrees(yaw))
            dist, geom = self.cast(d, origin, direction)
            cls = "none" if geom < 0 else self.classify(geom)
            norm = 1.0 if geom < 0 else dist / self.range
            out += [norm, *(1.0 if c == cls else 0.0 for c in CLASSES)]
            rays.append({"elevation": el, "azimuth": az, "distance": round(norm, 6), "class": cls,
                         "geom": None if geom < 0 else mujoco.mj_id2name(self.m, mujoco.mjtObj.mjOBJ_GEOM, geom)})
        return np.array(out), rays


def _half_x(m: mujoco.MjModel, g: int) -> float:
    """A geom's half extent along its body's x axis (its bounding radius when it is turned)."""
    return float(m.geom_rbound[g]) if m.geom_type[g] != mujoco.mjtGeom.mjGEOM_BOX else float(m.geom_size[g][0])


# --------------------------------------------------------------------------- the golden test scene

def golden_scene(creature: str, rng: float) -> tuple[mujoco.MjModel, mujoco.MjData]:
    """The creature at its home pose on the floor, facing +x, with a wall straight ahead (0.6R), a ball (object) on
    the ray at elevation +10 deg, azimuth +45 deg (0.35R out) and another creature's stand-in (agent) on the ray at
    elevation +10 deg, azimuth -30 deg (0.4R out), each sized by the eyes' range R."""
    spec = mujoco.MjSpec.from_file(str(CREATURES / creature / "scene.xml"))
    base = spec.compile()
    home = np.array(base.key_qpos[0]) if base.nkey else np.array(base.qpos0)
    for key in list(spec.keys):
        spec.delete(key)
    eye = _eye_at_home(creature, base, home)
    world = spec.worldbody
    wall = world.add_body(name="wall", pos=[eye[0] + 0.6 * rng, eye[1], eye[2]])
    wall.add_geom(name="wall", type=mujoco.mjtGeom.mjGEOM_BOX, size=[0.02 * rng, 0.2 * rng, eye[2] + 0.1 * rng])
    ball = world.add_body(name="object_ball", pos=list(eye + 0.35 * rng * _unit(10, 45)), mocap=True)
    ball.add_geom(name="ball", type=mujoco.mjtGeom.mjGEOM_SPHERE, size=[0.04 * rng, 0, 0], contype=0, conaffinity=0)
    agent = world.add_body(name="agent_other", pos=list(eye + 0.4 * rng * _unit(10, -30)), mocap=True)
    agent.add_geom(name="agent_other", type=mujoco.mjtGeom.mjGEOM_BOX, size=[0.04 * rng] * 3, contype=0, conaffinity=0)
    m = spec.compile()
    d = mujoco.MjData(m)
    d.qpos[:home.size] = home
    mujoco.mj_forward(m, d)
    return m, d


def _unit(elevation_deg: float, azimuth_deg: float) -> np.ndarray:
    e, a = math.radians(elevation_deg), math.radians(azimuth_deg)
    return np.array([math.cos(e) * math.cos(a), math.cos(e) * math.sin(a), math.sin(e)])


def _eye_at_home(creature: str, m: mujoco.MjModel, home: np.ndarray) -> np.ndarray:
    d = mujoco.MjData(m)
    d.qpos[:] = home
    mujoco.mj_forward(m, d)
    return Eyes(m, creature).origin(d)


def golden(creature: str, spec: dict) -> dict:
    rng = float(spec["creatures"][creature]["range_m"])
    m, d = golden_scene(creature, rng)
    eyes = Eyes(m, creature, spec)
    obs, rays = eyes.read(d)
    cfg = spec["creatures"][creature]
    return {
        "version": spec["version"],
        "creature": creature,
        "eye": {**({"site": cfg["site"]} if "site" in cfg else {"body": cfg["body"]}),
                "pos_in_body": [round(float(v), 6) for v in eyes.local],
                "world_at_home": [round(float(v), 6) for v in eyes.origin(d)]},
        "range_m": rng,
        "scene": "creature at home facing +x on the floor; wall 0.6R straight ahead of the eye; "
                 "object_ball 0.35R out on "
                 "the ray el +10 az +45; agent_other 0.4R out on the ray el +10 az -30 (R = range_m)",
        "props": _props(m, d),
        "rays": rays,
        "obs": [round(float(v), 6) for v in obs],
    }


def _props(m: mujoco.MjModel, d: mujoco.MjData) -> list[dict]:
    """The test scene's props, world-placed, so an app can rebuild the scene (sizes are MuJoCo half sizes, metres)."""
    out = []
    for name in ("wall", "ball", "agent_other"):
        g = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_GEOM, name)
        kind = "box" if m.geom_type[g] == mujoco.mjtGeom.mjGEOM_BOX else "sphere"
        size = m.geom_size[g] if kind == "box" else m.geom_size[g][:1]
        body = mujoco.mj_id2name(m, mujoco.mjtObj.mjOBJ_BODY, int(m.geom_bodyid[g]))
        out.append({"name": body, "shape": kind, "class": "static" if name == "wall" else
                    "object" if name == "ball" else "agent",
                    "pos": [round(float(v), 6) for v in d.geom_xpos[g]],
                    "half_size": [round(float(v), 6) for v in size]})
    return out


def compare(want: dict, got: dict) -> list[str]:
    problems = []
    if len(want["obs"]) != len(got["obs"]):
        return [f"{len(got['obs'])} floats, golden has {len(want['obs'])}"]
    for i, (w, g) in enumerate(zip(want["rays"], got["rays"], strict=True)):
        if w["class"] != g["class"] or abs(w["distance"] - g["distance"]) > DIST_TOL:
            problems.append(f"ray {i} (el {w['elevation']}, az {w['azimuth']}): golden {w['class']} {w['distance']}, "
                            f"now {g['class']} {g['distance']}")
    return problems


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("ids", nargs="*", help="creatures (default: every creature in eyes.json)")
    mode = ap.add_mutually_exclusive_group(required=True)
    mode.add_argument("--check", action="store_true", help="compare with eyes_golden/<id>.json (exit 1 on drift)")
    mode.add_argument("--golden", action="store_true", help="write eyes_golden/<id>.json")
    mode.add_argument("--show", action="store_true", help="print each ray of the golden scene")
    a = ap.parse_args(argv)
    spec = load_spec()
    ids = a.ids or list(spec["creatures"])
    failed = 0
    for cid in ids:
        if cid not in spec["creatures"]:
            print(f"{cid}: not in eyes.json", file=sys.stderr)
            failed += 1
            continue
        got = golden(cid, spec)
        path = GOLDEN / f"{cid}.json"
        if a.golden:
            GOLDEN.mkdir(exist_ok=True)
            path.write_text(json.dumps(got, indent=1) + "\n", encoding="utf-8", newline="\n")
            hits = {c: sum(r["class"] == c for r in got["rays"]) for c in CLASSES}
            print(f"{cid}: wrote {path.relative_to(UNITE)}  eye at {got['eye']['world_at_home']}  {hits}")
        elif a.show:
            print(f"{cid}: eye {got['eye']}")
            for r in got["rays"]:
                print(f"  el {r['elevation']:>4} az {r['azimuth']:>4}  {r['class']:7s} {r['distance']:.4f}  "
                      f"{r['geom'] or ''}")
        else:
            if not path.exists():
                print(f"{cid}: FAIL no golden (run --golden {cid})")
                failed += 1
                continue
            problems = compare(json.loads(path.read_text(encoding="utf-8")), got)
            print(f"{cid}: {'OK' if not problems else 'FAIL'}")
            for p in problems[:8]:
                print(f"  {p}")
            failed += bool(problems)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
