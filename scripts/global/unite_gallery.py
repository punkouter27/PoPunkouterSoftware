# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.1.0",
#   "numpy==2.5.5",
#   "onnxruntime==1.32.0",
#   "pillow==13.0.0",
# ]
# ///
"""Bake the UNITE gallery for /global/unite/gallery: animated WebP pictures per creature and per brain, plus what the
live player needs.

For every creature in unite/creatures it writes:

  App_Data/global/unite_gallery/<creature>.webp               turntable of the body (render_brain.py, no brain)
  App_Data/global/unite_gallery/<creature>.mesh.webp          turntable of skin.glb from the front (Step 1 model card)
  App_Data/global/unite_gallery/runtime/<creature>.gen.js    the browser runtime emit_contract.py generates
                                                              (buildObs + the contract constants), for the live player

and for every brain in unite/brains.json:

  App_Data/global/unite_gallery/<creature>/<sha16>.webp       6 s of the brain on nominal Earth
  App_Data/global/unite_gallery/<creature>/<sha16>.ref.json  the trainer-side trajectory the live player must track

then gallery.json, the index the page reads. Brains are fetched from the private store with
`brains.py fetch` into a cache outside the repo (needs `az login`); the .onnx files are never
written into this public repo (UNITE R44). The live player streams them through the owner-only
/api/global/unite/brains/{sha} endpoint instead.

Work is keyed by hash: a brain's folder in the store never changes, so an existing picture for a sha is
kept; a creature's turntable is redone when its morphology hash changes.

Usage:  python scripts/global/unite_gallery.py [--creature unitree_r1_a5] [--force]
        (build_global_data.py runs it as the `gallery` step)
Needs:  a Python with mujoco, onnxruntime, numpy and Pillow. Set UNITE_PYTHON to one if this
        interpreter has none (e.g. a training repo's venv); without one the step says so and stops.
"""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
from datetime import datetime
from pathlib import Path

import station_common as sc

UNITE = sc.REPO / "unite"
TOOLS = UNITE / "tools"
OUT = sc.OUT / "unite_gallery"
CACHE = Path(os.environ.get("LOCALAPPDATA") or Path.home() / ".cache") / "PoPunkouterSoftware" / "brains"
GALLERY_VERSION = 1


def _python() -> str | None:
    """The interpreter that renders: UNITE_PYTHON, else this one, if it can import mujoco and onnxruntime."""
    for cand in (os.environ.get("UNITE_PYTHON"), sys.executable):
        if not cand:
            continue
        try:
            r = subprocess.run([cand, "-c", "import mujoco, onnxruntime, PIL, numpy"], capture_output=True, timeout=120)
        except (OSError, subprocess.SubprocessError):
            continue
        if r.returncode == 0:
            return cand
    return None


def _run(py: str, *args: str) -> subprocess.CompletedProcess:
    return subprocess.run([py, *args], cwd=TOOLS, capture_output=True, text=True, encoding="utf-8", errors="replace")


def _fetch(py: str, brain: dict) -> Path | None:
    """The brain's .onnx in the local cache, fetched from the store on first use (brains.py nests it a level down)."""
    sha = brain["policy_sha256"]
    dest = CACHE / brain["creature"] / sha

    def cached() -> Path | None:
        found = sorted(dest.rglob("*.onnx")) if dest.is_dir() else []
        return found[0] if found else None

    if cached() is None:
        r = _run(py, str(TOOLS / "brains.py"), "fetch", sha[:16], "--out", str(dest))
        if cached() is None:
            print(f"  {brain['name']}: fetch failed ({(r.stderr or r.stdout).strip().splitlines()[-1:]})")
    return cached()


def _corner_summary(corners: dict) -> dict:
    """The certified per-corner result, trimmed to what the gallery strip shows."""
    return {
        name: {
            "pass": bool(r.get("pass")),
            "fallsPerMin": r.get("falls_per_min"),
            "linVelErr": r.get("lin_vel_err_mps"),
            "peakTorqueFrac": r.get("peak_torque_frac"),
            "limitHitsPerMin": r.get("joint_limit_hits_per_min"),
        }
        for name, r in corners.items()
    }


def _corner_results(py: str, brain: dict, creature: str, onnx: Path) -> tuple[dict | None, str | None]:
    """The brain's 10-corner eval (R40): its own training card when it has one, else unite_eval run here once."""
    for card in sorted(onnx.parent.glob("*.training.json")):
        corners = json.loads(card.read_text(encoding="utf-8")).get("eval", {}).get("corners")
        if corners:
            return _corner_summary(corners), "card"
    mode = "stand" if brain.get("skill") in (None, "stand") else "walk"
    code = (
        "import json, sys; from pathlib import Path; import unite_eval as E; "
        f"r = E.evaluate_policy(Path(sys.argv[1]), sys.argv[2], episodes=20, command_mode='{mode}'); "
        "print('EVAL ' + json.dumps(r))"
    )
    r = _run(py, "-c", code, str(onnx), creature)
    line = next((ln for ln in (r.stdout or "").splitlines() if ln.startswith("EVAL ")), None)
    if r.returncode != 0 or line is None:
        print(f"  {brain['name']}: eval failed ({(r.stderr or r.stdout).strip()[-200:]})")
        return None, None
    result = json.loads(line[5:])
    corners = result.get("corners", result)  # evaluate_policy returns the corner map itself; a card nests it
    return _corner_summary(corners), "unite_eval"


def posture_default_cmd(command: dict) -> list[float]:
    """The default command of a posture skill, from its `command` block in unite/postures.json: the middle of
    the frequency range (vx), the middle of the amplitude range (vy; half the top for a left/right range), 0 for the
    axis."""
    vx_lo, vx_hi = command["vx"]
    vy_lo, vy_hi = command["vy"]
    vy = vy_hi / 2 if vy_lo < 0 < vy_hi else (vy_lo + vy_hi) / 2
    return [round((vx_lo + vx_hi) / 2, 4), round(vy, 4), 0.0]


def _posture_defaults() -> dict[str, list[str]]:
    """Every posture skill's default command as render_brain.py --cmd strings, so a new posture skill cannot be
    forgotten."""
    skills = json.loads((UNITE / "postures.json").read_text(encoding="utf-8"))["skills"]
    return {name: [f"{v:g}" for v in posture_default_cmd(spec["command"])] for name, spec in skills.items()}


_POSTURE_DEFAULT_CMD = _posture_defaults()


def locomotion_default_cmd(command_ranges: dict, fallback_vx: float = 0.5) -> list[float]:
    """A safe default forward command inside a locomotion skill's trained `command_ranges`."""
    vx = command_ranges.get("vx") or [0.0, 0.0]
    lo, hi = float(vx[0]), float(vx[1])
    if lo == 0.0 and hi == 0.0:
        v = 0.0
    elif lo < 0.0 < hi:
        v = round(min(fallback_vx, hi * 0.75), 4)
    else:
        v = round((lo + hi) / 2.0, 4)
    return [v, 0.0, 0.0]


def _skill_command_ranges() -> dict[str, dict]:
    """Known locomotion command ranges from unite_eval.SKILL_TASKS plus any `command` block in catalog.json."""
    ranges: dict[str, dict] = {
        "stand": {"vx": [0.0, 0.0]},
        "hold_centre": {"vx": [0.0, 0.0]},
        "walk": {"vx": [-0.4, 0.8]},
        "walk_slow": {"vx": [-0.1, 0.3]},
        "crawl": {"vx": [0.08, 0.15]},
        "crawl_patrol": {"vx": [-0.15, 0.15]},
        "footwork": {"vx": [-0.3, 0.3]},
    }
    catalog_path = UNITE / "skills" / "catalog.json"
    if catalog_path.is_file():
        for spec in json.loads(catalog_path.read_text(encoding="utf-8")).get("skills", []):
            if isinstance(spec.get("id"), str) and isinstance(spec.get("command"), dict):
                ranges.setdefault(spec["id"], spec["command"])
    return ranges


_SKILL_COMMAND_RANGES = _skill_command_ranges()


def _default_cmd(skill: str | None, onnx: Path | None = None) -> list[str]:
    if skill in _POSTURE_DEFAULT_CMD:
        return _POSTURE_DEFAULT_CMD[skill]
    if onnx is not None:
        for card_path in sorted(onnx.parent.glob("*.training.json")):
            try:
                card = json.loads(card_path.read_text(encoding="utf-8"))
            except (OSError, ValueError):
                continue
            card_ranges = (card.get("skill") or {}).get("command_ranges")
            if isinstance(card_ranges, dict):
                return [f"{v:g}" for v in locomotion_default_cmd(card_ranges)]
    if skill in _SKILL_COMMAND_RANGES:
        return [f"{v:g}" for v in locomotion_default_cmd(_SKILL_COMMAND_RANGES[skill])]
    return ["0", "0", "0"] if skill in (None, "stand", "hold_centre") else ["0.5", "0", "0"]


def ref_is_stale(ref_path: Path, contract: dict) -> bool:
    """A reference trajectory is stale when it was recorded against another contract: the live player compares it
    with the current one, so a re-certified brain (same ONNX, new interface hash) needs its reference re-recorded."""
    try:
        ref = json.loads(ref_path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return True
    hashes = contract["hashes"]
    return (
        ref.get("interface_sha256") != hashes["interface_sha256"]
        or ref.get("physics_sha256") != hashes["physics_sha256"]
    )


def _contract(creature: str) -> dict:
    return json.loads((UNITE / "creatures" / creature / "contract.json").read_text(encoding="utf-8"))


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--creature", help="only this creature")
    ap.add_argument("--force", action="store_true", help="re-render even when the output exists")
    a = ap.parse_args()

    py = _python()
    if py is None:
        print("unite_gallery: no Python with mujoco + onnxruntime + Pillow; set UNITE_PYTHON. Skipped.")
        return 0

    OUT.mkdir(parents=True, exist_ok=True)
    old = sc.load_json(OUT / "gallery.json", {})
    old_creatures = {c["id"]: c for c in old.get("creatures", [])}
    index = json.loads((UNITE / "brains.json").read_text(encoding="utf-8"))
    envelope = json.loads((UNITE / "training-envelope.json").read_text(encoding="utf-8"))
    brains = index.get("brains", [])

    creatures = []
    for cdir in sorted(p for p in (UNITE / "creatures").iterdir() if (p / "contract.json").is_file()):
        cid = cdir.name
        if a.creature and cid != a.creature:
            if cid in old_creatures:
                creatures.append(old_creatures[cid])
            continue
        c = _contract(cid)
        morph16 = c["hashes"]["morphology_sha256"][:16]
        print(f"{cid}:")

        gif = OUT / f"{cid}.webp"
        if a.force or not gif.is_file() or old_creatures.get(cid, {}).get("morphology16") != morph16:
            r = _run(
                py,
                "render_brain.py",
                "--creature",
                cid,
                "--gif",
                str(gif),
                "--seconds",
                "4",
                "--fps",
                "12",
                "--width",
                "240",
                "--height",
                "180",
            )
            print("  turntable:", (r.stdout or r.stderr).strip().splitlines()[-1:])

        mesh_gif = OUT / f"{cid}.mesh.webp"
        skin = cdir / "skin.glb"
        if not skin.is_file():
            mesh_gif.unlink(missing_ok=True)
        elif a.force or not mesh_gif.is_file() or old_creatures.get(cid, {}).get("morphology16") != morph16:
            r = _run(
                py,
                "render_brain.py",
                "--creature",
                cid,
                "--mesh-gif",
                str(mesh_gif),
                "--seconds",
                "4",
                "--fps",
                "12",
                "--width",
                "320",
                "--height",
                "240",
            )
            print("  mesh turntable:", (r.stdout or r.stderr).strip().splitlines()[-1:])
        for old_still in (OUT / f"{cid}.front.png", OUT / f"{cid}.mesh.png"):  # replaced by the mesh turntable
            old_still.unlink(missing_ok=True)

        runtime = OUT / "runtime" / f"{cid}.gen.js"
        runtime.parent.mkdir(parents=True, exist_ok=True)
        r = _run(py, "emit_contract.py", "--creature", cid, "--emit-js", str(runtime))
        if r.returncode != 0:
            print("  runtime: emit failed:", (r.stderr or r.stdout).strip()[-300:])

        entries = []
        for b in brains:
            if b.get("creature") != cid:
                continue
            sha = b["policy_sha256"]
            sha16 = sha[:16]
            bgif = OUT / cid / f"{sha16}.webp"
            bref = OUT / cid / f"{sha16}.ref.json"
            entry = {
                "name": b["name"],
                "app": b.get("app"),
                "skill": b.get("skill"),
                "status": b.get("status"),
                "portable": bool(b.get("portable")),
                "scope": b.get("scope"),
                "ready": b.get("ready"),
                "published": b.get("published"),
                "policySha256": sha,
                "gif": None,
                "ref": None,
                "fellAtSeconds": None,
                "problem": None,
                "corners": None,
                "cornersSource": None,
                # where the owner-only /api/global/unite/brains/{sha} endpoint streams the brain from
                "blob": b.get("blob"),
                "onnxFile": next((f for f in b.get("files", []) if f.endswith(".onnx")), None),
                "sidecarFile": next((f for f in b.get("files", []) if f.endswith(".json")), None),
            }
            if b.get("interface_sha256_16") != c["hashes"]["interface_sha256"][:16]:
                entry["problem"] = "interface hash does not match the contract; not rendered"
            elif b.get("morphology_sha256_16") not in (None, c["hashes"]["morphology_sha256"][:16]):
                # trained on an earlier version of this body: loaders refuse it (R14), so it is not filmed on this one
                entry["problem"] = "trained on an earlier version of this body; kept as evidence, not rendered"
            elif a.force or not (bgif.is_file() and bref.is_file()) or ref_is_stale(bref, c):
                onnx = _fetch(py, b)
                if onnx is None:
                    entry["problem"] = "could not fetch from the brain store (az login?)"
                else:
                    sk = b.get("skill")
                    cmd = _default_cmd(sk, onnx)
                    extra = ["--skill", sk] if sk else []
                    r = _run(
                        py,
                        "render_brain.py",
                        "--creature",
                        cid,
                        "--onnx",
                        str(onnx),
                        "--gif",
                        str(bgif),
                        "--ref",
                        str(bref),
                        "--seconds",
                        "6",
                        "--fps",
                        "15",
                        "--width",
                        "240",
                        "--height",
                        "180",
                        "--cmd",
                        *cmd,
                        *extra,
                    )
                    if r.returncode != 0:
                        entry["problem"] = "render failed: " + (r.stderr or r.stdout).strip()[-200:]
                    print(f"  {b['name']}:", (r.stdout or r.stderr).strip().splitlines()[-1:])
            # the certified 10-corner eval, kept by hash: a stored brain never changes
            old_entry = next(
                (
                    e
                    for e in old_creatures.get(cid, {}).get("brains", [])
                    if e.get("policySha256") == sha and e.get("corners")
                ),
                None,
            )
            if old_entry and not a.force:
                entry["corners"], entry["cornersSource"] = old_entry["corners"], old_entry.get("cornersSource")
            elif entry["problem"] is None and (onnx := _fetch(py, b)) is not None:
                entry["corners"], entry["cornersSource"] = _corner_results(py, b, cid, onnx)
            if entry["problem"] is not None:
                for stale in (bgif, bref):  # a brain that no longer fits its body keeps no picture or reference
                    stale.unlink(missing_ok=True)
            if bgif.is_file() and bref.is_file():
                ref = json.loads(bref.read_text(encoding="utf-8"))
                entry["gif"] = f"{cid}/{sha16}.webp"
                entry["ref"] = f"{cid}/{sha16}.ref.json"
                if ref.get("fell_at_step") is not None:
                    entry["fellAtSeconds"] = round(ref["fell_at_step"] * ref["control_dt"], 2)
            entries.append(entry)

        meshes = (
            sorted(
                str(p.relative_to(cdir / "meshes")).replace("\\", "/")
                for p in (cdir / "meshes").rglob("*")
                if p.is_file()
            )
            if (cdir / "meshes").is_dir()
            else []
        )
        if str(TOOLS) not in sys.path:
            sys.path.insert(0, str(TOOLS))
        import pocontract_lib as L  # noqa: E402

        cterm = L.resolve_locomotion(c, envelope)["termination"]
        creatures.append(
            {
                "id": cid,
                "kind": c.get("kind"),
                "morphology16": morph16,
                "interface16": c["hashes"]["interface_sha256"][:16],
                "mujocoVersion": c["physics"].get("mujoco"),
                "gif": f"{cid}.webp" if gif.is_file() else None,
                # the Step 1 model card picture: a turntable of skin.glb (bind pose = home), starting at the front
                "meshGif": f"{cid}.mesh.webp" if mesh_gif.is_file() else None,
                "runtime": f"runtime/{cid}.gen.js" if runtime.is_file() else None,
                "controlDt": c["physics"]["control_dt"],
                "termination": {
                    "fallHeightFrac": cterm["fall_height_frac"],
                    "fallUprightMin": cterm["fall_upright_min"],
                },
                "files": ["scene.xml", "creature.xml", "contract.json", *[f"meshes/{m}" for m in meshes]],
                # the rigged skinned mesh (UNITE R47) the live player draws over the physics; not a MuJoCo file
                "skin": "skin.glb" if (cdir / "skin.glb").is_file() else None,
                "brains": entries,
            }
        )

    generated = datetime.now().astimezone().isoformat(timespec="seconds")
    corners = envelope["eval"]["corners"]
    noise = {k: v for k, v in envelope["obs_noise_min_std"].items() if not k.startswith("_")}
    noise["gyro_bias"] = corners.get("sensor_noise", {}).get("imu_gyro_bias_rad_s", 0.02)
    payload = {
        "galleryVersion": GALLERY_VERSION,
        "generated": generated,
        "creatures": creatures,
        # the live player's condition presets: the 10 eval corners and the sensor-noise levels (envelope v2)
        "corners": corners,
        "noiseStd": noise,
    }
    sc.write_json(OUT / "gallery.json", payload)
    print(f"unite_gallery: {len(creatures)} creature(s) -> {OUT / 'gallery.json'}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
