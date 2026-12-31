# /// script
# requires-python = "==3.12.*"
# dependencies = ["mujoco==4.2.0", "numpy==2.5.5"]
# ///

"""UNITE rocky terrain: the R37 "terrain roughness" as real rocky, lumpy ground (2026-12-02).

Until 2026-12-02 roughness was only a drop of up to 3 cm onto the flat floor. This module gives every UNITE world
(unite_train's CPU env, unite_warp_env's GPU worlds, unite_eval's rough corner) the same piece of real ground:

  * One 32 x 32 m heightfield, generated once from a fixed seed: smooth lumps (wavelengths 2, 1 and 0.5 m) under
    faceted rocks (4-22 cm across, up to the full height) and fine grit. Data is normalised to [0, 1].
  * It sits on a MOCAP body, because CPU MuJoCo collides a world-body geom at its compiled position whatever
    `geom_pos` says at run time (measured, MuJoCo 4.1.0); `mocap_pos` is run-time data on CPU and on MuJoCo Warp.
  * Strength = how far it rises through the floor. The field's top is the envelope's terrain_rough_max_m (3 cm). For
    an episode with roughness r it is sunk so only its highest r metres poke through the floor: gentle episodes meet
    the odd tall rock, the envelope edge (the eval's rough corner) meets the whole lumpy, rocky field.
  * Each episode shifts it up to SHIFT_MAX_M sideways, so the layout under the robot changes; the robot stays at least
    HALF_SIZE_M - SHIFT_MAX_M (8 m) from its edge, more than a 15 s episode of the fastest skill command covers.
  * Off (roughness 0, every nominal episode): parked OFF_Z_M under the floor, where nothing touches it. Nominal physics
    is bit-identical to the model without terrain (`unite_terrain.py --selftest`).
  * Contact: the same contact as the scene's `floor` geom (contype, conaffinity, condim, priority, friction, solref,
    solimp), so a rock is the same material as the floor and R37's friction draw applies to both.

Stays inside the envelope (R37): rocks rise at most terrain_rough_max_m above the floor; there is no global incline
(slope stays the tilted-gravity factor). Changes no contract, interface or hash (UNITE v2.1).

    uv run unite/tools/unite_terrain.py --selftest
    uv run unite/tools/unite_terrain.py --png terrain.png   # top view of the field, for a look
    uv run unite/tools/unite_terrain.py --web src/PoPunkouterSoftware.Client/wwwroot/data/unite
        # the same field for the browser's 3D viewer (unite-sim.js): terrain-v<VERSION>.bin + terrain.json
"""

from __future__ import annotations

import argparse
import functools
import math
import sys
from pathlib import Path

import numpy as np

NAME = "unite_terrain"  # hfield, body and geom name
VERSION = 1  # bump when the field or its placement changes (recorded in the training card)
SEED = 20261202
HALF_SIZE_M = 16.0  # 32 x 32 m field
CELL_M = 0.04  # 4 cm grid: a 4 cm rock spans two cells
BASE_M = 0.05  # heightfield thickness below its lowest point
SHIFT_MAX_M = 8.0  # per-episode sideways shift of the field
OFF_Z_M = -1.0  # parked: 1 m under the floor
ROCKS_PER_M2 = 4.0
ROCK_DIAMETER_M = (0.04, 0.44)
LUMP_SHARE = 0.60  # lumps reach this share of the full height; rocks and grit the rest
GRIT_SHARE = 0.03
RGBA = (0.46, 0.43, 0.39, 1.0)
GROUP = 3  # hidden by default (641k cells are heavy to draw); show geom group 3 to see it

# Item #10: staged perceptive parkour / rough-terrain curricula (opt-in; blind v4/v6 contracts stay untouched)
TERRAIN_TIERS = {
    "flat": {"max_rise_m": 0.0, "slope_deg": 0.0, "hurdle_height_m": 0.0, "hurdle_spacing_m": 0.0},
    "rocky_low": {"max_rise_m": 0.03, "slope_deg": 4.0, "hurdle_height_m": 0.0, "hurdle_spacing_m": 0.0},
    "hillking_slope": {"max_rise_m": 0.06, "slope_deg": 12.0, "hurdle_height_m": 0.08, "hurdle_spacing_m": 2.4},
    "olympic_hurdles": {"max_rise_m": 0.02, "slope_deg": 2.0, "hurdle_height_m": 0.16, "hurdle_spacing_m": 2.0},
}
DEFAULT_SCAN_X = (-0.4, -0.2, 0.0, 0.2, 0.4, 0.6, 0.8)  # 7 forward points in heading frame (m)
DEFAULT_SCAN_Y = (-0.3, -0.15, 0.0, 0.15, 0.3)  # 5 lateral points in heading frame (m) -> 35 height-scan obs


def parkour_heightmap(tier: str = "hillking_slope", seed: int = SEED) -> np.ndarray:
    """Procedural rough-terrain + ledge/hurdle heightmap normalized to [0, 1] for perceptive parkour (#10)."""
    if tier not in TERRAIN_TIERS:
        raise ValueError(f"unknown terrain tier {tier!r}; expected one of {sorted(TERRAIN_TIERS)}")
    spec = TERRAIN_TIERS[tier]
    base = heightmap(seed).copy()
    if spec["hurdle_height_m"] <= 0.0 or spec["hurdle_spacing_m"] <= 0.0:
        return base
    n = base.shape[0]
    xs = np.linspace(-HALF_SIZE_M, HALF_SIZE_M, n, dtype=np.float32)
    spacing = float(spec["hurdle_spacing_m"])
    bar_half_w = 0.08
    # Periodic transverse hurdle bars / rocky ledges starting 1.2 m from origin
    dist_bar = np.abs(((xs - 1.2 + 0.5 * spacing) % spacing) - 0.5 * spacing)
    bar_mask = (np.abs(xs) >= 1.0) & (dist_bar <= bar_half_w)
    denom = max(float(spec["max_rise_m"]), float(spec["hurdle_height_m"]), 1e-6)
    h_norm = min(1.0, float(spec["hurdle_height_m"]) / denom)
    base[:, bar_mask] = np.maximum(base[:, bar_mask], h_norm)
    return np.clip(base, 0.0, 1.0).astype(np.float32)


def sample_height_scan(
    hm: np.ndarray,
    root_xy: np.ndarray,
    yaw_rad: float,
    *,
    top_m: float,
    shift_xy: tuple[float, float] = (0.0, 0.0),
    scan_x: tuple[float, ...] = DEFAULT_SCAN_X,
    scan_y: tuple[float, ...] = DEFAULT_SCAN_Y,
) -> np.ndarray:
    """Heading-aligned local height-scan vector (len(scan_x)*len(scan_y),) in metres for perceptive brains (#10)."""
    n = hm.shape[0]
    gx, gy = np.meshgrid(np.asarray(scan_x, dtype=np.float64), np.asarray(scan_y, dtype=np.float64), indexing="ij")
    c, s = math.cos(float(yaw_rad)), math.sin(float(yaw_rad))
    wx = float(root_xy[0]) + c * gx - s * gy - float(shift_xy[0])
    wy = float(root_xy[1]) + s * gx + c * gy - float(shift_xy[1])
    ix = np.clip(np.round((wx + HALF_SIZE_M) / CELL_M).astype(np.int64), 0, n - 1)
    iy = np.clip(np.round((wy + HALF_SIZE_M) / CELL_M).astype(np.int64), 0, n - 1)
    return (hm[iy, ix].astype(np.float32) * float(top_m)).reshape(-1)


def n_cells(cell_m: float = CELL_M) -> int:
    return int(round(2.0 * HALF_SIZE_M / float(cell_m))) + 1


def warp_safe_cell_m(m, max_prisms: int = 44) -> float:
    """Smallest heightfield cell size (>= CELL_M) whose worst-case AABB overlap for any colliding creature geom
    stays below MuJoCo Warp's fixed 50-prism per-geom-pair hfield collision buffer (OverflowType.HFIELD).
    Small-geom creatures like Unitree R1 stay at CELL_M (0.04 m, bit-identical); wider human capsules (e.g. Kim)
    automatically coarsen the Warp hfield grid while preserving peak rock heights via max-pooling."""
    import mujoco

    max_diam = 0.0
    for gid in range(int(m.ngeom)):
        if int(m.geom_bodyid[gid]) <= 0:
            continue
        if int(m.geom_contype[gid]) == 0 and int(m.geom_conaffinity[gid]) == 0:
            continue
        if int(m.geom_type[gid]) == int(mujoco.mjtGeom.mjGEOM_HFIELD):
            continue
        max_diam = max(max_diam, 2.0 * float(m.geom_rbound[gid]))
    if max_diam <= 0.0:
        return CELL_M
    # A geom of diameter D covers up to (ceil(D / cell_m) + 1) cells per axis, 2 triangles (prisms) per cell.
    max_cells_per_axis = max(2, int(math.floor(math.sqrt(max_prisms / 2.0))) - 1)
    if math.ceil(max_diam / CELL_M) <= max_cells_per_axis:
        return CELL_M
    needed = max_diam / float(max_cells_per_axis)
    return max(CELL_M, round(math.ceil(needed * 100.0) / 100.0, 2))


def downsample_max(hm: np.ndarray, target_n: int) -> np.ndarray:
    """Max-pool heightmap (n, n) -> (target_n, target_n) so peak rock heights survive coarsening."""
    if hm.shape == (target_n, target_n):
        return hm
    n = hm.shape[0]
    edges = np.linspace(0, n, target_n + 1, dtype=np.int64)
    out = np.empty((target_n, target_n), dtype=np.float32)
    for r in range(target_n):
        r0, r1 = int(edges[r]), max(int(edges[r]) + 1, int(edges[r + 1]))
        strip = hm[r0:r1].max(axis=0)
        for c in range(target_n):
            c0, c1 = int(edges[c]), max(int(edges[c]) + 1, int(edges[c + 1]))
            out[r, c] = float(strip[c0:c1].max())
    return out


def _smooth_noise(rng: np.random.Generator, n: int, wavelength_m: float) -> np.ndarray:
    """Value noise on an n x n grid: random values every wavelength, smoothstep-interpolated."""
    g = int(math.ceil(2.0 * HALF_SIZE_M / wavelength_m)) + 2
    coarse = rng.random((g, g))
    u = np.linspace(0.0, 2.0 * HALF_SIZE_M / wavelength_m, n)
    i0 = np.floor(u).astype(np.int64)
    f = u - i0
    s = f * f * (3.0 - 2.0 * f)
    rows = coarse[i0] * (1.0 - s)[:, None] + coarse[i0 + 1] * s[:, None]
    return rows[:, i0] * (1.0 - s)[None, :] + rows[:, i0 + 1] * s[None, :]


@functools.lru_cache(maxsize=2)
def heightmap(seed: int = SEED) -> np.ndarray:
    """The field, (n, n) float32 in [0, 1], row = y, column = x. Deterministic for a seed; cached per process."""
    rng = np.random.default_rng(seed)
    n = n_cells()
    lumps = sum(w * _smooth_noise(rng, n, wl) for wl, w in ((2.0, 0.55), (1.0, 0.30), (0.5, 0.15)))
    lumps = (lumps - lumps.min()) / max(1e-9, float(lumps.max() - lumps.min()))
    field = LUMP_SHARE * lumps

    # Rocks: convex polygons (5-7 faces) with a domed top, stamped by max (a rock sits on the ground, it does not add
    # to the lump under it)
    area = (2.0 * HALF_SIZE_M) ** 2
    lo, hi = ROCK_DIAMETER_M
    for _ in range(int(ROCKS_PER_M2 * area)):
        r = 0.5 * math.exp(rng.uniform(math.log(lo), math.log(hi)))
        h = rng.uniform(0.35, 1.0)
        cx, cy = rng.uniform(-HALF_SIZE_M, HALF_SIZE_M, 2)
        k = int(rng.integers(5, 8))
        ang = rng.uniform(0, 2 * math.pi) + np.arange(k) * 2 * math.pi / k + rng.uniform(-0.25, 0.25, k)
        normals = np.stack([np.cos(ang), np.sin(ang)], 1) / (r * rng.uniform(0.75, 1.0, k))[:, None]
        c0 = int(round((cx + HALF_SIZE_M) / CELL_M))
        r0 = int(round((cy + HALF_SIZE_M) / CELL_M))
        w = int(math.ceil(r / CELL_M)) + 1
        ys = np.arange(max(0, r0 - w), min(n, r0 + w + 1))
        xs = np.arange(max(0, c0 - w), min(n, c0 + w + 1))
        if ys.size == 0 or xs.size == 0:
            continue
        px = xs[None, :] * CELL_M - HALF_SIZE_M - cx
        py = ys[:, None] * CELL_M - HALF_SIZE_M - cy
        dist = np.max(px[None] * normals[:, 0, None, None] + py[None] * normals[:, 1, None, None], axis=0)
        z = h * np.clip(1.0 - dist * dist, 0.0, None) ** 0.6
        sub = field[np.ix_(ys, xs)]
        field[np.ix_(ys, xs)] = np.maximum(sub, z)

    field = field + GRIT_SHARE * rng.random((n, n))
    field = (field - field.min()) / max(1e-9, float(field.max() - field.min()))
    return field.astype(np.float32)


def add_to_spec(spec, max_rough_m: float, cell_m: float = CELL_M) -> None:
    """Add the terrain (hfield + mocap body + geom, parked) to an MjSpec whose worldbody has a `floor` geom. The body
    goes last, so every existing body and geom keeps its id (body 1 stays the creature's root)."""
    import mujoco

    floor = spec.geom("floor")
    if floor is None:
        raise SystemExit("unite_terrain: the scene has no geom named 'floor' (INDEX.md: the host supplies one)")
    n = n_cells(cell_m)
    spec.add_hfield(
        name=NAME, size=[HALF_SIZE_M, HALF_SIZE_M, float(max_rough_m), BASE_M], nrow=n, ncol=n, userdata=[0.0] * (n * n)
    )  # filled in fill() after compile (MjSpec needs data or a file)
    body = spec.worldbody.add_body(name=NAME, mocap=True, pos=[0.0, 0.0, OFF_Z_M])
    g = body.add_geom(name=NAME, type=mujoco.mjtGeom.mjGEOM_HFIELD)
    g.hfieldname = NAME
    g.mass = 0.0
    for attr in ("contype", "conaffinity", "condim", "priority", "friction", "solref", "solimp", "margin", "gap"):
        setattr(g, attr, getattr(floor, attr))
    g.group = GROUP
    g.rgba = list(RGBA)


def fill(m) -> None:
    """Write the field into a compiled model's hfield data (max-pooled automatically when nrow < default)."""
    import mujoco

    hid = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_HFIELD, NAME)
    nrow, ncol = int(m.hfield_nrow[hid]), int(m.hfield_ncol[hid])
    adr, n = int(m.hfield_adr[hid]), nrow * ncol
    hm = heightmap()
    if nrow != hm.shape[0] or ncol != hm.shape[1]:
        hm = downsample_max(hm, nrow)
    m.hfield_data[adr : adr + n] = hm.ravel()


def mocap_id(m) -> int:
    """Index into d.mocap_pos of the terrain body."""
    import mujoco

    return int(m.body_mocapid[mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_BODY, NAME)])


def max_rough_m(m) -> float:
    import mujoco

    return float(m.hfield_size[mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_HFIELD, NAME), 2])


def placement(rough_m: float, top_m: float, u: tuple[float, float]) -> tuple[float, float, float]:
    """mocap_pos for an episode with roughness rough_m (0 = parked). u = two uniforms in [0, 1) for the shift, drawn
    by the caller from its own generator (numpy on CPU, torch on the GPU), so each backend keeps its own stream."""
    if rough_m <= 0.0:
        return (0.0, 0.0, OFF_Z_M)
    s = min(1.0, float(rough_m) / top_m)
    return ((2.0 * u[0] - 1.0) * SHIFT_MAX_M, (2.0 * u[1] - 1.0) * SHIFT_MAX_M, -(1.0 - s) * top_m)


def describe(top_m: float) -> dict:
    """The training card's env.terrain block."""
    return {
        "kind": "rocky_heightfield",
        "version": VERSION,
        "seed": SEED,
        "size_m": 2 * HALF_SIZE_M,
        "cell_m": CELL_M,
        "max_rise_m": top_m,
        "shift_max_m": SHIFT_MAX_M,
        "strength": "rises terrain_rough_max_m x strength through the floor; off = parked under it",
    }


# ---------------------------------------------------------------------------------------------------------- checks
def selftest() -> int:
    import mujoco

    sys.path.insert(0, str(Path(__file__).resolve().parent))
    import unite_eval as E  # noqa: PLC0415

    hm = heightmap()
    assert hm.shape == (n_cells(), n_cells()) and hm.dtype == np.float32
    assert float(hm.min()) == 0.0 and abs(float(hm.max()) - 1.0) < 1e-6
    assert np.array_equal(hm, heightmap.__wrapped__(SEED)), "heightmap is not deterministic"
    rocky = float(np.mean(hm > 0.5))  # share in the top half (what pokes through at half strength): rocks
    lumpy = float(np.mean(hm > 0.25))  # share in the top three quarters: the lumps come through too
    assert 0.02 < rocky < 0.3, f"rock cover {rocky:.3f} out of range"
    assert lumpy > 0.4, f"lump cover {lumpy:.3f} too low: not lumpy"

    failures = 0
    for creature in ("unitree_r1_a5",):
        m, c = E._build_eval_model(creature)
        top = max_rough_m(m)
        mid = mocap_id(m)
        # 1. Nominal is bit-identical to the model without terrain: same rollout under a fixed control sequence
        m0 = E._build_eval_model(creature, terrain=False)[0]
        trajs = []
        for mm in (m, m0):
            d = mujoco.MjData(mm)
            mujoco.mj_resetDataKeyframe(mm, d, 0)
            rng = np.random.default_rng(0)
            for _ in range(200):
                d.ctrl[:] = d.ctrl + rng.normal(0.0, 0.02, mm.nu)
                mujoco.mj_step(mm, d)
            trajs.append(d.qpos.copy())
        same = np.array_equal(trajs[0], trajs[1])
        # 2. Parked: never touched. 3. Full strength: the creature, dropped from top_m, stands on rocks
        d = mujoco.MjData(m)
        mujoco.mj_resetDataKeyframe(m, d, 0)
        gid = mujoco.mj_name2id(m, mujoco.mjtObj.mjOBJ_GEOM, NAME)
        parked_hits = 0
        for _ in range(100):
            mujoco.mj_step(m, d)
            parked_hits += sum(1 for i in range(d.ncon) if gid in (d.contact[i].geom1, d.contact[i].geom2))
        mujoco.mj_resetDataKeyframe(m, d, 0)
        d.mocap_pos[mid] = placement(top, top, (0.37, 0.71))
        d.qpos[2] += top
        hits, max_con = 0, 0
        for _ in range(200):
            mujoco.mj_step(m, d)
            k = sum(1 for i in range(d.ncon) if gid in (d.contact[i].geom1, d.contact[i].geom2))
            hits += k
            max_con = max(max_con, d.ncon)
        ok = same and parked_hits == 0 and hits > 0 and np.isfinite(d.qpos).all()
        failures += not ok
        print(
            f"  {creature:14s} nominal bit-identical={same}  parked contacts={parked_hits}  "
            f"rocky contacts={hits} (max {max_con} contacts in one step)  {'OK' if ok else 'FAIL'}"
        )
    assert placement(0.0, 0.03, (0.5, 0.5)) == (0.0, 0.0, OFF_Z_M)
    x, y, z = placement(0.03, 0.03, (0.0, 1.0))
    assert (x, y, z) == (-SHIFT_MAX_M, SHIFT_MAX_M, 0.0)
    assert abs(placement(0.015, 0.03, (0.5, 0.5))[2] + 0.015) < 1e-12
    # Item #10: perceptive parkour heightmap + heading-aligned height scan
    phm = parkour_heightmap("olympic_hurdles")
    scan = sample_height_scan(phm, np.array([0.0, 0.0]), 0.0, top_m=0.16)
    assert scan.shape == (len(DEFAULT_SCAN_X) * len(DEFAULT_SCAN_Y),) and np.isfinite(scan).all()
    assert float(scan.max()) <= 0.16 + 1e-5 and float(scan.min()) >= 0.0
    if failures:
        print("UNITE_TERRAIN SELFTEST FAIL")
        return 1
    print(f"UNITE_TERRAIN SELFTEST OK (field {n_cells()}x{n_cells()}, rock cover {rocky:.1%}, scan_dim={scan.size})")
    return 0


def save_png(path: Path) -> None:
    """Top view of the centre 8 x 8 m, shaded, as an 8-bit greyscale PNG (no imaging dependency)."""
    import struct
    import zlib

    hm = heightmap()
    n = hm.shape[0]
    w = int(round(4.0 / CELL_M))
    crop = hm[n // 2 - w : n // 2 + w, n // 2 - w : n // 2 + w]
    gy, gx = np.gradient(crop.astype(np.float64))
    shade = np.clip(0.55 + 0.45 * crop - 6.0 * (gx + gy), 0.0, 1.0)
    img = (shade * 255).astype(np.uint8)
    raw = b"".join(b"\x00" + row.tobytes() for row in img[::-1])

    def chunk(t, b):
        return struct.pack(">I", len(b)) + t + b + struct.pack(">I", zlib.crc32(t + b) & 0xFFFFFFFF)

    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", img.shape[1], img.shape[0], 8, 0, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")
    path.write_bytes(png)
    print(f"wrote {path} (centre 8 x 8 m, {img.shape[1]}x{img.shape[0]} px)")


def save_web(folder: Path, top_m: float) -> None:
    """The field for the browser's live viewer (wwwroot/js/unite/unite-sim.js adds it to the model as unite_eval does):
    terrain-v<VERSION>.bin = the [0, 1] heights as little-endian uint16 (0..65535; at the 3 cm top a step is 0.5 um),
    row = y, column = x, as fill() writes them; terrain.json = how big it is and how to place it."""
    import json

    folder.mkdir(parents=True, exist_ok=True)
    hm = heightmap()
    data = np.round(hm.astype(np.float64) * 65535.0).astype("<u2")
    name = f"terrain-v{VERSION}.bin"
    (folder / name).write_bytes(data.tobytes())
    meta = {
        "name": NAME,
        "version": VERSION,
        "seed": SEED,
        "file": name,
        "n": int(hm.shape[0]),
        "half_size_m": HALF_SIZE_M,
        "cell_m": CELL_M,
        "base_m": BASE_M,
        "top_m": float(top_m),
        "shift_max_m": SHIFT_MAX_M,
        "off_z_m": OFF_Z_M,
        "group": GROUP,
        "rgba": list(RGBA),
    }
    (folder / "terrain.json").write_text(json.dumps(meta, indent=2) + "\n", encoding="utf-8")
    print(f"wrote {folder / name} ({data.nbytes / 1e6:.1f} MB) and terrain.json")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--selftest", action="store_true")
    ap.add_argument("--png", type=Path, help="write a shaded top view of the field's centre")
    ap.add_argument("--web", type=Path, help="write the field for the browser viewer into this folder")
    a = ap.parse_args()
    if a.web:
        sys.path.insert(0, str(Path(__file__).resolve().parent))
        import check_training as T  # noqa: PLC0415

        save_web(a.web, float(T.load_envelope()["randomisation_min"]["terrain_rough_max_m"][1]))
    if a.png:
        save_png(a.png)
    if a.selftest:
        return selftest()
    if not (a.png or a.web):
        ap.print_help()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
