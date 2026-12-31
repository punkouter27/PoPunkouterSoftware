"""UNITE tools service: the Python half of Step 1 when the site runs in Azure (owner, 2026-12-09).

The site (F1 App Service) cannot run Python, MuJoCo or the GIF renderer, so this small HTTP service runs them in an
Azure Container App that scales to zero. It wraps the same repo tools the PC uses (unite/tools) and saves every
finished model to the blob store, never to git:

    stpobrains/creatures/<id>/files/<path>        the creature package (contract.json, creature.xml, scene.xml, ...)
    stpobrains/creatures/<id>/gallery/<id>.gif    its turntable, and gallery/runtime/<id>.gen.js (the browser runtime)
    stpobrains/creatures/<id>/unite.json          its catalogue entry (the shape build_global_data.py writes)
    stpobrains/creatures/<id>/gallery.json        its gallery entry (the shape unite_gallery.py writes)

The two entries are written last: a model is listed only once all its files are stored.

Endpoints (all but /health need the X-Unite-Key header):
    GET    /health
    POST   /preview/preset   {kind, segments, legs, armrests, doors, passive}
    POST   /preview/mjcf     {mjcf, kind, category}
    POST   /skills/smoke     {creature, skill, code, spec}   AI reward plug-in check: AST rules + 20 MuJoCo steps
    POST   /brains/publish   {name, sha, creature, files, token, before, parent, note}  Mark Complete -> 202 {id}
    POST   /models           {mode: "preset"|"custom"|"upload", id, force, ...}   -> 202 {id}
    GET    /models/jobs/<id>
    DELETE /models/<id>

Run locally:  python scripts/unite-tools-service/server.py   (UNITE_TOOLS_KEY, UNITE_BLOB_URL, UNITE_BLOB_CONTAINER)
"""

from __future__ import annotations

import collections
import hmac
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import uuid
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = Path(os.environ.get("UNITE_REPO") or HERE.parents[1])
UNITE = REPO / "unite"
TOOLS = UNITE / "tools"
CREATURES = UNITE / "creatures"
GLOBAL_SCRIPTS = REPO / "scripts" / "global"
GALLERY_OUT = REPO / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global" / "unite_gallery"

KEY = os.environ.get("UNITE_TOOLS_KEY", "")
BLOB_URL = os.environ.get("UNITE_BLOB_URL", "https://stpobrains.blob.core.windows.net")
BLOB_CONTAINER = os.environ.get("UNITE_BLOB_CONTAINER", "creatures")
PORT = int(os.environ.get("PORT", "8080"))

# The live player serves /creatures/<id>/ for [a-z0-9_] only, so a cloud model id has no "-".
ID_RE = re.compile(r"^[a-z][a-z0-9_]{1,31}$")
PRESETS = ("worm", "spider", "chair", "cabinet")
CONTRACT_KINDS = ("free", "worm", "arachnid", "quadruped", "wheeled", "humanoid")
CATEGORIES = ("auto", "creature", "object")
MAX_BODY = 512 * 1024
PREVIEW_TIMEOUT_S = 45
SMOKE_TIMEOUT_S = 45
SKILL_RE = re.compile(r"^[a-z][a-z0-9_-]{0,63}$")
# A rigged mesh uploaded on the site (phase 5): staged in the site's own blob store and linked here for an hour.
UPLOAD_PREFIX = os.environ.get("UNITE_UPLOAD_PREFIX", "https://stpopunkoutersoftware2.blob.core.windows.net/uploads/")
MAX_UPLOAD = 200 * 1024 * 1024
UPLOAD_STEPS = ("upload", "convert", "physics", "skin", "checks", "catalogue")
CUSTOM_SKINNED_STEPS = ("physics", "skin", "checks", "catalogue")
REFINE_MESH_STEPS = ("skin", "checks", "catalogue")
DEFAULT_MODEL_STEPS = ("physics", "checks", "catalogue")
CONVENTIONS = ("auto", "mixamo", "ue5", "generic")
FORWARDS = ("auto", "+x", "-x", "+y", "-y", "+z", "-z")
STEP_TIMEOUT_S = 20 * 60
LOG_LINES = 60
# Files that stay on the PC: big, private or only used by checks that already ran here.
SKIP_SUFFIXES = (".md",)
SKIP_NAMES = ("hardware.json",)
# Hardware robots that ship official manufacturer CAD meshes: never run procedural Blender skin refinement on them.
OFFICIAL_MESH_MODELS = frozenset({"unitree_r1_a5"})
VISUAL_OVERLAY_FILES = ("skin.glb", "source.blend", "skin_meta.json", "mesh_spec.json")

_jobs: dict[str, dict] = {}
_jobs_lock = threading.Lock()
_build_lock = threading.Lock()


# ─── blob store ──────────────────────────────────────────────────────────────

_service = None


def blob_service():
    """The stpobrains account, signed in with the app's managed identity (or az login on a PC)."""
    global _service
    if _service is None:
        from azure.identity import DefaultAzureCredential
        from azure.storage.blob import BlobServiceClient

        credential = DefaultAzureCredential(exclude_interactive_browser_credential=True)
        _service = BlobServiceClient(BLOB_URL, credential=credential)
    return _service


def container():
    """The creatures container (the model store)."""
    return blob_service().get_container_client(BLOB_CONTAINER)


def built_in(cid: str) -> bool:
    """A model shipped in the repo (the R1, worm3, ...): never replaced or deleted from the cloud."""
    return (CREATURES / cid / "contract.json").is_file() and not (CREATURES / cid / ".cloud").is_file()


def sync_down() -> list[str]:
    """Copies every cloud model into creatures/ so morphology slots and cross-model checks see all of them."""
    ids: dict[str, list] = collections.defaultdict(list)
    for blob in container().list_blobs():
        parts = blob.name.split("/", 2)
        if len(parts) == 3 and parts[1] == "files" and ID_RE.match(parts[0]):
            ids[parts[0]].append(blob.name)
    for cid, names in ids.items():
        if built_in(cid):
            continue
        cdir = CREATURES / cid
        if cdir.is_dir():
            shutil.rmtree(cdir)
        for name in names:
            rel = name.split("/", 2)[2]
            if ".." in rel.split("/"):
                continue
            target = cdir / rel
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(container().download_blob(name).readall())
        (cdir / ".cloud").write_text("from the blob store\n", encoding="utf-8")
    return sorted(ids)


def sync_one(cid: str) -> bool:
    """Copies one cloud model into creatures/ (fresh); False when the store has no files for it."""
    prefix = f"{cid}/files/"
    names = [b.name for b in container().list_blobs(name_starts_with=prefix)]
    if not names:
        return False
    cdir = CREATURES / cid
    if cdir.is_dir():
        shutil.rmtree(cdir)
    for name in names:
        rel = name[len(prefix) :]
        if not rel or ".." in rel.split("/"):
            continue
        target = cdir / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(container().download_blob(name).readall())
    (cdir / ".cloud").write_text("from the blob store\n", encoding="utf-8")
    return True


def delete_prefix(cid: str) -> int:
    names = [b.name for b in container().list_blobs(name_starts_with=f"{cid}/")]
    # the entries first, so a half-deleted model is never listed
    names.sort(key=lambda n: 0 if n.endswith(("/unite.json", "/gallery.json")) else 1)
    for name in names:
        container().delete_blob(name)
    return len(names)


def upload(name: str, data: bytes, content_type: str) -> None:
    from azure.storage.blob import ContentSettings

    container().upload_blob(name, data, overwrite=True, content_settings=ContentSettings(content_type=content_type))


def content_type(path: str) -> str:
    return {
        ".json": "application/json",
        ".xml": "application/xml",
        ".gif": "image/gif",
        ".webp": "image/webp",
        ".js": "text/javascript",
        ".glb": "model/gltf-binary",
        ".blend": "application/octet-stream",
        ".stl": "model/stl",
        ".png": "image/png",
    }.get(Path(path).suffix.lower(), "application/octet-stream")


def gallery_rel_paths(cid: str) -> tuple[str, ...]:
    return (f"{cid}.gif", f"{cid}.mesh.gif", f"{cid}.webp", f"{cid}.mesh.webp", f"runtime/{cid}.gen.js")


# ─── running the repo tools ─────────────────────────────────────────────────


def tool_env() -> dict:
    env = dict(os.environ)
    env["PYTHONUTF8"] = "1"
    env.setdefault("MUJOCO_GL", "osmesa")
    env["UNITE_PYTHON"] = sys.executable
    return env


def last_json(text: str) -> dict | None:
    for line in reversed(text.splitlines()):
        line = line.strip()
        if line.startswith("{") and line.endswith("}"):
            try:
                return json.loads(line)
            except ValueError:
                return None
    return None


def run_preview(args: list[str]) -> tuple[int, dict]:
    try:
        r = subprocess.run(
            [sys.executable, "unite_primitive.py", *args, "--json"],
            cwd=TOOLS,
            env=tool_env(),
            capture_output=True,
            text=True,
            timeout=PREVIEW_TIMEOUT_S,
        )
    except subprocess.TimeoutExpired:
        return 200, {"ok": False, "error": f"MuJoCo preview timed out after {PREVIEW_TIMEOUT_S} s."}
    dto = last_json(r.stdout)
    if dto is not None:
        return 200, dto
    tail = (r.stderr or r.stdout).strip()[-400:]
    return 200, {"ok": False, "error": f"MuJoCo preview failed (exit {r.returncode}): {tail}"}


def preset_args(body: dict) -> list[str]:
    kind = body.get("kind")
    if kind not in PRESETS:
        raise ValueError("kind must be worm, spider, chair or cabinet")
    args = [kind]
    if kind == "worm":
        args += ["--segments", str(int(body.get("segments", 3)))]
    elif kind == "spider":
        args += ["--legs", str(int(body.get("legs", 8)))]
    elif kind == "chair":
        if body.get("armrests"):
            args.append("--armrests")
        if body.get("passive"):
            args.append("--passive")
    elif kind == "cabinet":
        args += ["--doors", str(int(body.get("doors", 2)))]
        if body.get("passive"):
            args.append("--passive")
    return args


def upload_problem(body: dict) -> str | None:
    """Why an upload request is refused, or None. The link must be the site's staging container, over https."""
    url = body.get("url")
    if not isinstance(url, str) or not url.startswith(UPLOAD_PREFIX) or ".." in url or "#" in url:
        return "url must be a link into the site's uploads container"
    if body.get("ext") not in (".glb", ".fbx"):
        return "ext must be .glb or .fbx"
    if body.get("convention", "auto") not in CONVENTIONS:
        return "convention must be auto, mixamo, ue5 or generic"
    if body.get("forward", "auto") not in FORWARDS:
        return "forward must be auto, +x, -x, +y, -y, +z or -z"
    for key in ("heightM", "massKg"):
        value = body.get(key)
        number = isinstance(value, (int, float)) and not isinstance(value, bool)
        if value is not None and (not number or not 0 < value < 1000):
            return f"{key} must be a positive number"
    return None


def fetch_upload(url: str, target: Path) -> None:
    """The staged mesh, through its signed link; refuses more than MAX_UPLOAD and a file without its format's header."""
    import urllib.request

    with urllib.request.urlopen(url, timeout=600) as resp, target.open("wb") as out:  # noqa: S310 - checked prefix
        total = 0
        while chunk := resp.read(1 << 20):
            total += len(chunk)
            if total > MAX_UPLOAD:
                raise RuntimeError(f"The upload is larger than {MAX_UPLOAD >> 20} MB.")
            out.write(chunk)
    head = target.read_bytes()[:24]
    ok = (
        head[:4] == b"glTF"
        if target.suffix == ".glb"
        else (head.startswith(b"Kaydara FBX Binary") or head.lstrip().startswith(b";"))
    )
    if not ok:
        raise RuntimeError(f"The uploaded file does not have a valid {target.suffix} header.")


def import_args(body: dict, cid: str, path: Path) -> list[str]:
    """unite_import.py's arguments, as ModelImporter passes them on the PC."""
    args = [
        "unite_import.py",
        str(path),
        "--id",
        cid,
        "--convention",
        body.get("convention", "auto"),
        "--forward",
        body.get("forward", "auto"),
        "--keep-textures",
    ]
    if body.get("heightM") is not None:
        args += ["--height-m", repr(float(body["heightM"]))]
    if body.get("massKg") is not None:
        args += ["--mass-kg", repr(float(body["massKg"]))]
    if body.get("neutralPose"):
        args.append("--neutral-pose")
    return args


def model_steps(body: dict) -> tuple[str, ...]:
    if body.get("mode") == "upload":
        return UPLOAD_STEPS
    if body.get("mode") == "refine":
        return REFINE_MESH_STEPS
    if body.get("mode") == "custom" and body.get("generateMesh") is True:
        return CUSTOM_SKINNED_STEPS
    return DEFAULT_MODEL_STEPS


def safe_kind(value) -> str:
    return value if value in CONTRACT_KINDS else "free"


def safe_category(value) -> str:
    return value if value in CATEGORIES else "auto"


# ─── build jobs ──────────────────────────────────────────────────────────────


class Job:
    def __init__(self, model_id: str, steps: tuple[str, ...] = ("physics", "checks", "catalogue")):
        self.id = uuid.uuid4().hex[:12]
        self.model_id = model_id
        self.state = "running"
        self.steps = {s: "pending" for s in steps}
        self.log: collections.deque[str] = collections.deque(maxlen=LOG_LINES)
        self.result: dict | None = None
        self.error: str | None = None
        self.started = time.time()
        self.lock = threading.Lock()

    def begin(self, step: str) -> None:
        with self.lock:
            if step not in self.steps:
                return
            for s in self.steps:
                if s == step:
                    break
                if self.steps[s] in ("pending", "running"):
                    self.steps[s] = "done"
            self.steps[step] = "running"

    def finish(self, step: str) -> None:
        with self.lock:
            self.steps[step] = "done"

    def fail(self, error: str) -> None:
        with self.lock:
            for s, v in self.steps.items():
                if v == "running":
                    self.steps[s] = "failed"
            self.state, self.error = "failed", error

    def add(self, line: str) -> None:
        line = line.rstrip()
        if line:
            with self.lock:
                self.log.append(line if len(line) <= 400 else line[:400] + "…")

    def snapshot(self) -> dict:
        with self.lock:
            return {
                "id": self.id,
                "modelId": self.model_id,
                "state": self.state,
                "steps": [{"name": k, "state": v} for k, v in self.steps.items()],
                "log": list(self.log),
                "result": self.result,
                "error": self.error,
            }


def run_step(job: Job, args: list[str], cwd: Path, env: dict | None = None) -> tuple[int, dict | None]:
    """One tool run; every output line goes to the job log, STEP: lines move the job on."""
    proc = subprocess.Popen(
        [sys.executable, *args],
        cwd=cwd,
        env={**tool_env(), **(env or {})},
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    found = None
    deadline = time.time() + STEP_TIMEOUT_S
    assert proc.stdout is not None
    for line in proc.stdout:
        t = line.strip()
        if t.startswith("{") and t.endswith("}"):
            try:
                found = json.loads(t)
            except ValueError:
                pass
        elif t.startswith("STEP:"):
            job.begin(t[5:].strip())
        job.add(t)
        if time.time() > deadline:
            proc.kill()
            job.add("Stopped: took longer than 20 minutes.")
            return 124, found
    return proc.wait(), found


def build(job: Job, body: dict) -> None:
    cid = job.model_id
    tmp = None
    try:
        with _build_lock:
            job.add("Fetching the cloud models so this one gets its own morphology slot...")
            sync_down()
            if built_in(cid):
                raise RuntimeError(f"'{cid}' is a built-in model; pick another id.")
            exists = (CREATURES / cid).is_dir()
            if exists and not body.get("force"):
                raise RuntimeError(f"A model called '{cid}' already exists. Pick another id or tick Replace.")

            if body.get("mode") == "upload":
                job.begin("upload")
                tmp = Path(tempfile.mkdtemp(prefix="unite-upload-"))
                mesh = tmp / f"{cid}{body['ext']}"
                fetch_upload(body["url"], mesh)
                job.add(f"Fetched the upload ({mesh.stat().st_size >> 10} KB).")
                job.finish("upload")
                job.begin("convert")
                args = import_args(body, cid, mesh)
            elif body.get("mode") == "custom":
                job.begin("physics")
                tmp = Path(tempfile.mkdtemp(prefix="unite-custom-"))
                xml = tmp / f"{cid}.xml"
                xml.write_text(str(body.get("mjcf") or ""), encoding="utf-8")
                args = [
                    "unite_primitive.py",
                    "custom",
                    "--id",
                    cid,
                    "--mjcf",
                    str(xml),
                    "--contract-kind",
                    safe_kind(body.get("kind")),
                    "--category",
                    safe_category(body.get("category")),
                ]
                if body.get("description"):
                    args += ["--description", str(body["description"])[:2000]]
                if body.get("aiModel"):
                    args += ["--ai-model", str(body["aiModel"])[:100]]
            else:
                job.begin("physics")
                args = ["unite_primitive.py", *preset_args(body), "--id", cid]
            if exists:
                args.append("--force")
            code, result = run_step(job, [*args, "--json"], TOOLS)
            job.result = result
            if code != 0 or not (result or {}).get("ok"):
                raise RuntimeError((result or {}).get("error") or f"The generator stopped (exit {code}). See the log.")
            (CREATURES / cid / ".cloud").write_text("made by the UNITE tools service\n", encoding="utf-8")
            if body.get("mode") == "upload":
                for step in ("convert", "physics", "skin"):
                    job.finish(step)
                skin = CREATURES / cid / "skin.glb"
                if skin.is_file() and run_step(job, ["unite_asset_opt.py", str(skin), "--no-cli"], TOOLS)[0] != 0:
                    job.add("note: skin.glb optimization skipped; the model itself is ready.")
            elif body.get("mode") == "custom" and body.get("generateMesh") is True:
                job.finish("physics")
                job.begin("skin")
                skin_code, skin_result = run_step(job, ["unite_blender_skin.py", cid, "--json"], TOOLS)
                if skin_code != 0:
                    err = (skin_result or {}).get("error")
                    raise RuntimeError(err or f"Blender skin generation failed (exit {skin_code}). See the log.")
                skin = CREATURES / cid / "skin.glb"
                if (
                    skin.is_file()
                    and (TOOLS / "unite_asset_opt.py").is_file()
                    and run_step(job, ["unite_asset_opt.py", str(skin), "--no-cli"], TOOLS)[0] != 0
                ):
                    job.add("note: skin.glb optimization skipped; the model itself is ready.")
                job.finish("skin")
            else:
                job.finish("physics")

            job.begin("checks")
            for check in (["check_creatures.py", cid], ["build_skin.py", "--check", cid]):
                if run_step(job, check, TOOLS)[0] != 0:
                    raise RuntimeError("The new model did not pass the UNITE checks. See the log.")
            job.finish("checks")

            job.begin("catalogue")
            code, _ = run_step(job, [str(GLOBAL_SCRIPTS / "unite_gallery.py"), "--creature", cid], GLOBAL_SCRIPTS)
            if code != 0:
                job.add(f"note: preview turntable skipped (unite_gallery.py exited {code}); the model itself is ready.")
            store(job, cid)
            job.finish("catalogue")
            with job.lock:
                job.state = "done"
    except Exception as ex:  # noqa: BLE001 - every failure is reported on the job
        job.fail(str(ex))
    finally:
        if tmp is not None:
            shutil.rmtree(tmp, ignore_errors=True)


def sync_visual_overlay(cid: str) -> int:
    """Overlays any cloud-refined visual mesh files onto a built-in model without touching its physics/contract."""
    cdir = CREATURES / cid
    if not cdir.is_dir():
        return 0
    count = 0
    for rel in VISUAL_OVERLAY_FILES:
        blob_name = f"{cid}/files/{rel}"
        try:
            data = container().download_blob(blob_name).readall()
        except Exception:  # noqa: BLE001 - missing optional overlay file (404)
            continue
        (cdir / rel).write_bytes(data)
        count += 1
    return count


def store_mesh_overlay(job: Job, cid: str) -> None:
    """Uploads refined visual assets + catalogue/gallery overlay for a built-in model without deleting repo files."""
    cdir = CREATURES / cid
    job.add("Saving refined visual mesh overlay to the blob store...")
    count = 0
    for rel in VISUAL_OVERLAY_FILES:
        path = cdir / rel
        if path.is_file():
            upload(f"{cid}/files/{rel}", path.read_bytes(), content_type(rel))
            count += 1
    gallery = gallery_entry(cid)
    for rel in gallery_rel_paths(cid):
        path = GALLERY_OUT / rel
        if path.is_file():
            upload(f"{cid}/gallery/{rel}", path.read_bytes(), content_type(rel))
            count += 1
    if gallery is not None:
        upload(f"{cid}/gallery.json", json.dumps(gallery).encode("utf-8"), "application/json")
    entry = catalogue_entry(cid)
    entry["savedAt"] = datetime.now(timezone.utc).isoformat(timespec="seconds")
    upload(f"{cid}/unite.json", json.dumps(entry).encode("utf-8"), "application/json")
    job.add(f"Saved {count} visual overlay file(s) to {BLOB_CONTAINER}/{cid}/.")


def refine_mesh(job: Job, body: dict) -> None:
    cid = job.model_id
    try:
        with _build_lock:
            if cid in OFFICIAL_MESH_MODELS:
                raise RuntimeError(
                    f"Unitree R1 uses its official Unitree CAD meshes; Blender mesh refinement is disabled for {cid}."
                )
            is_builtin = built_in(cid)
            if is_builtin:
                pulled = sync_visual_overlay(cid)
                if pulled:
                    job.add(f"Loaded {pulled} existing cloud mesh overlay file(s) for built-in model '{cid}'.")
            else:
                job.add(f"Fetching cloud model '{cid}' from the blob store...")
                if not sync_one(cid):
                    raise RuntimeError(f"Model '{cid}' was not found in the cloud model store.")

            job.begin("skin")
            code, result = run_step(job, ["unite_blender_skin.py", cid, "--refine", "--json"], TOOLS)
            job.result = result
            if code != 0 or not (result or {}).get("ok"):
                err = (result or {}).get("error")
                raise RuntimeError(err or f"Blender mesh refinement stopped (exit {code}). See the log.")
            skin = CREATURES / cid / "skin.glb"
            if (
                skin.is_file()
                and (TOOLS / "unite_asset_opt.py").is_file()
                and run_step(job, ["unite_asset_opt.py", str(skin), "--no-cli"], TOOLS)[0] != 0
            ):
                job.add("note: skin.glb optimization skipped; the model itself is ready.")
            job.finish("skin")

            job.begin("checks")
            for check in (["check_creatures.py", cid], ["build_skin.py", "--check", cid]):
                if run_step(job, check, TOOLS)[0] != 0:
                    raise RuntimeError("The refined mesh did not pass the UNITE checks. See the log.")
            job.finish("checks")

            job.begin("catalogue")
            code, _ = run_step(job, [str(GLOBAL_SCRIPTS / "unite_gallery.py"), "--creature", cid], GLOBAL_SCRIPTS)
            if code != 0:
                job.add(f"note: preview turntable skipped (unite_gallery.py exited {code}); the model itself is ready.")
            if is_builtin:
                store_mesh_overlay(job, cid)
            else:
                store(job, cid)
            job.finish("catalogue")
            with job.lock:
                job.state = "done"
    except Exception as ex:  # noqa: BLE001 - every failure is reported on the job
        job.fail(str(ex))


def catalogue_entry(cid: str) -> dict:
    if str(GLOBAL_SCRIPTS) not in sys.path:
        sys.path.insert(0, str(GLOBAL_SCRIPTS))
    import build_global_data  # noqa: E402

    entry = build_global_data._creature(CREATURES / cid)
    entry["files"] = {k: v for k, v in entry["files"].items() if not k.startswith(".")}
    entry["cloud"] = True
    return entry


def gallery_entry(cid: str) -> dict | None:
    try:
        gallery = json.loads((GALLERY_OUT / "gallery.json").read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    entry = next((c for c in gallery.get("creatures", []) if c.get("id") == cid), None)
    if entry is not None:
        entry["cloud"] = True
    return entry


def store(job: Job, cid: str) -> None:
    cdir = CREATURES / cid
    job.add("Saving the model to the blob store...")
    delete_prefix(cid)
    count = 0
    for path in sorted(p for p in cdir.rglob("*") if p.is_file()):
        rel = path.relative_to(cdir).as_posix()
        if rel.startswith(".") or path.suffix.lower() in SKIP_SUFFIXES or path.name in SKIP_NAMES:
            continue
        upload(f"{cid}/files/{rel}", path.read_bytes(), content_type(rel))
        count += 1
    gallery = gallery_entry(cid)
    for rel in gallery_rel_paths(cid):
        path = GALLERY_OUT / rel
        if path.is_file():
            upload(f"{cid}/gallery/{rel}", path.read_bytes(), content_type(rel))
            count += 1
    if gallery is not None:
        upload(f"{cid}/gallery.json", json.dumps(gallery).encode("utf-8"), "application/json")
    entry = catalogue_entry(cid)
    entry["savedAt"] = datetime.now(timezone.utc).isoformat(timespec="seconds")
    upload(f"{cid}/unite.json", json.dumps(entry).encode("utf-8"), "application/json")
    job.add(f"Saved {count} file(s) to {BLOB_CONTAINER}/{cid}/.")


def delete_model(cid: str) -> tuple[int, dict]:
    if built_in(cid):
        return 409, {"error": f"'{cid}' is a built-in model; it is removed in the repo, not here."}
    with _build_lock:
        removed = delete_prefix(cid)
        shutil.rmtree(CREATURES / cid, ignore_errors=True)
        for rel in gallery_rel_paths(cid):
            (GALLERY_OUT / rel).unlink(missing_ok=True)
    if removed == 0:
        return 404, {"error": f"There is no cloud model '{cid}'."}
    return 200, {"id": cid, "blobs": removed}


# ─── Mark Complete: publish a finished cloud run (phase 3, owner 2026-12-10) ─

BRAINS_CONTAINER = os.environ.get("UNITE_BRAINS_CONTAINER", "brains")
CLOUD_INDEX = "_index/brains.json"  # the one index of published brains; brains.py writes it (ETag-checked)
REPORTS = "_reports"  # run reports (run_report.py) of those brains, and their index.json
SITE_RUNS = REPO / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global" / "reports" / "runs"
RUN_FILES = ("policy.onnx", "policy.json", "policy.training.json", "train_log.csv", "eval.json", "latest.pt")
NEEDED_FILES = ("policy.onnx", "policy.json", "policy.training.json")
GCS = "https://storage.googleapis.com/"
AZURE_RUNS = "https://stpopunkoutersoftware2.blob.core.windows.net/unite-runs/"
SHA_RE = re.compile(r"^[0-9a-f]{64}$")
BRAIN_RE = re.compile(r"^[a-z][a-z0-9_-]{0,79}_v[0-9]{1,4}$")
MAX_RUN_FILE = 512 * 1024 * 1024


def brains_container():
    """The shared brain store's container (stpobrains/brains), with the same sign-in as the model store."""
    return blob_service().get_container_client(BRAINS_CONTAINER)


def read_blob(c, name: str) -> bytes | None:
    from azure.core.exceptions import ResourceNotFoundError

    try:
        return c.download_blob(name).readall()
    except ResourceNotFoundError:
        return None


def _allowed_run_url(url: str) -> bool:
    return url.startswith(GCS) or url.startswith(AZURE_RUNS)


def fetch_gcs(url: str, token: str, target: Path) -> bool:
    """One run file from GCS (with bearer token) or Azure Blob SAS link; False when it is not there."""
    import urllib.error
    import urllib.request

    headers = {"Authorization": f"Bearer {token}"} if url.startswith(GCS) else {}
    req = urllib.request.Request(url, headers=headers)
    try:
        with urllib.request.urlopen(req, timeout=300) as resp, target.open("wb") as out:  # noqa: S310 - https GCS/Azure only
            total = 0
            while chunk := resp.read(1 << 20):
                total += len(chunk)
                if total > MAX_RUN_FILE:
                    raise RuntimeError(f"{target.name} is larger than {MAX_RUN_FILE >> 20} MB")
                out.write(chunk)
        return True
    except urllib.error.HTTPError as ex:
        target.unlink(missing_ok=True)
        if ex.code == 404:
            return False
        raise RuntimeError(f"the bucket refused {target.name} ({ex.code})") from ex


def publish_problem(body: dict) -> str | None:
    files = body.get("files")
    if not isinstance(files, dict) or not all(isinstance(k, str) and isinstance(v, str) for k, v in files.items()):
        return "files must map run file names to bucket links"
    if any(k not in RUN_FILES or not _allowed_run_url(v) for k, v in files.items()):
        return "files may only name run files, linked from storage.googleapis.com or unite-runs Azure Blob Storage"
    if any(k not in files for k in NEEDED_FILES):
        return "files must include policy.onnx, policy.json and policy.training.json"
    before = body.get("before")
    if before is not None and (not isinstance(before, str) or not _allowed_run_url(before)):
        return "before must be a storage.googleapis.com or unite-runs Azure Blob Storage link"
    needs_gcs_token = any(v.startswith(GCS) for v in files.values()) or (
        isinstance(before, str) and before.startswith(GCS)
    )
    if needs_gcs_token and (not isinstance(body.get("token"), str) or not body["token"]):
        return "token is required"
    if not SHA_RE.match(str(body.get("sha") or "")):
        return "sha must be the brain's sha256"
    if not BRAIN_RE.match(str(body.get("name") or "")):
        return "name must look like <behaviour>_v<n>"
    parent = body.get("parent")
    if parent is not None and not SHA_RE.match(str(parent)):
        return "parent must be a sha256"
    if not re.fullmatch(r"[a-z][a-z0-9_-]{1,63}", str(body.get("creature") or "")):
        return "creature is not a model id"
    return None


def publish_brain(job: Job, body: dict) -> None:
    """Mark Complete for a cloud run, as BehaviourPublisher does on the PC: brains.py publish + run_report.py."""
    tmp = Path(tempfile.mkdtemp(prefix="unite-publish-"))
    try:
        with _build_lock:
            job.begin("fetch")
            run = tmp / "run"
            run.mkdir()
            token = body["token"]
            for name, url in body["files"].items():
                got = fetch_gcs(url, token, run / name)
                job.add(f"{'copied' if got else 'not in the run'}: {name}")
                if not got and name in NEEDED_FILES:
                    raise RuntimeError(f"The run has no {name} in the bucket.")
            import hashlib

            if hashlib.sha256((run / "policy.onnx").read_bytes()).hexdigest() != body["sha"]:
                raise RuntimeError("REFUSED: the brain file does not match the result's hash.")
            before = None
            if body.get("before"):
                (tmp / "before").mkdir()
                before = tmp / "before" / "policy.training.json"
                if not fetch_gcs(body["before"], token, before):
                    before = None
            creature = body["creature"]
            if not built_in(creature) and not sync_one(creature):
                raise RuntimeError(f"The model '{creature}' is not in the model store.")
            job.finish("fetch")

            job.begin("publish")
            # brains.py publish writes the cloud index itself, with an ETag check (owner, 2026-12-10): this copy is
            # only its scratch snapshot (it resolves --parent), never uploaded over the index.
            index = tmp / "brains.json"
            current = read_blob(brains_container(), CLOUD_INDEX)
            index.write_bytes(current or b'{"brains": []}')
            args = [
                "brains.py",
                "publish",
                str(run / "policy.onnx"),
                "--app",
                "UNITE",
                "--name",
                body["name"],
                "--note",
                str(body.get("note") or "")[:300],
            ]
            if (run / "latest.pt").is_file():
                args += ["--checkpoint", str(run / "latest.pt")]
            if body.get("parent"):
                args += ["--parent", body["parent"]]
            code, _ = run_step(
                job, args, TOOLS, {"UNITE_BRAINS_INDEX": str(index), "UNITE_BRAINS_CACHE": str(tmp / "cache")}
            )
            if code != 0:
                raise RuntimeError("Not Complete: the shared brain store refused the brain. See the log.")
            job.finish("publish")

            job.begin("report")
            if SITE_RUNS.is_dir():
                shutil.rmtree(SITE_RUNS)
            SITE_RUNS.mkdir(parents=True)
            if (ix := read_blob(brains_container(), f"{REPORTS}/index.json")) is not None:
                (SITE_RUNS / "index.json").write_bytes(ix)
            args = ["run_report.py", str(run / "policy.training.json")]
            code, _ = run_step(job, [*args, "--before", str(before)] if before else args, TOOLS)
            if code != 0 and before is not None:
                job.add("note: the comparison with the previous version failed; writing the report without it.")
                code, _ = run_step(job, args, TOOLS)
            pages = sorted(SITE_RUNS.glob("*.html"))
            if code != 0 or len(pages) != 1:
                raise RuntimeError("Not Complete: the brain is in the store, but the run report failed. See the log.")
            upload_to(brains_container(), f"{REPORTS}/{pages[0].name}", pages[0].read_bytes(), "text/html")
            upload_to(
                brains_container(), f"{REPORTS}/index.json", (SITE_RUNS / "index.json").read_bytes(), "application/json"
            )
            job.finish("report")
            job.result = {"name": body["name"], "sha": body["sha"], "report": pages[0].stem}
            with job.lock:
                job.state = "done"
    except Exception as ex:  # noqa: BLE001 - every failure is reported on the job
        job.fail(str(ex))
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def remove_brains(body: dict) -> tuple[int, dict]:
    """Unpublish brains from the shared cloud index (stpobrains/brains/_index/brains.json) via brains.py remove.

    Accepts either:
    - {"sha": "<64-hex>"}: removes a single brain from the cloud index (--keep-blobs so deployed sibling apps stay safe).
    - {"creature": "<id>", "allowBuiltIn": bool, "keepBlobs": bool}: removes all brains of a creature (never unitree_r1_a5).
    """
    raw_sha = body.get("sha")
    if raw_sha is not None:
        sha = str(raw_sha).strip().lower()
        if not SHA_RE.match(sha):
            return 400, {"error": "sha must be a 64-hex policy sha256"}
        if not _build_lock.acquire(timeout=90):
            return 409, {"error": "A model or brain is being processed. Try again in a minute."}
        try:
            current = read_blob(brains_container(), CLOUD_INDEX)
            brains = json.loads(current).get("brains", []) if current else []
            match = next((b for b in brains if str(b.get("policy_sha256") or "").lower() == sha), None)
            if match is None:
                return 200, {"sha": sha, "removed": []}
            name = match.get("name") or sha[:12]
            with tempfile.TemporaryDirectory(prefix="unite-remove-") as tmp:
                index = Path(tmp) / "brains.json"
                index.write_bytes(current or b"{}")
                env = {**tool_env(), "UNITE_BRAINS_INDEX": str(index), "UNITE_BRAINS_CACHE": str(Path(tmp) / "cache")}
                r = subprocess.run(
                    [sys.executable, "brains.py", "remove", "--keep-blobs", sha],
                    cwd=TOOLS,
                    env=env,
                    capture_output=True,
                    text=True,
                    timeout=300,
                )
            if r.returncode != 0:
                return 502, {"error": f"brains.py remove exited {r.returncode}: {(r.stderr or r.stdout).strip()[-400:]}"}
            return 200, {"sha": sha, "removed": [name]}
        finally:
            _build_lock.release()

    creature = str(body.get("creature") or "")
    allow_built_in = bool(body.get("allowBuiltIn"))
    keep_blobs = bool(body.get("keepBlobs")) or allow_built_in
    valid_id = EXPORT_MODEL_RE.match(creature) if allow_built_in else ID_RE.match(creature)
    if not valid_id or creature == "unitree_r1_a5" or (not allow_built_in and built_in(creature)):
        return 400, {"error": "creature must be a removable model id"}
    if not _build_lock.acquire(timeout=90):
        return 409, {"error": "A model or brain is being processed. Try again in a minute."}
    try:
        current = read_blob(brains_container(), CLOUD_INDEX)
        brains = json.loads(current).get("brains", []) if current else []
        shas = [
            b["policy_sha256"]
            for b in brains
            if b.get("creature") == creature and SHA_RE.match(str(b.get("policy_sha256") or ""))
        ]
        if not shas:
            return 200, {"creature": creature, "removed": []}
        names = [b.get("name") for b in brains if b.get("policy_sha256") in shas]
        with tempfile.TemporaryDirectory(prefix="unite-remove-") as tmp:
            index = Path(tmp) / "brains.json"
            index.write_bytes(current or b"{}")
            env = {**tool_env(), "UNITE_BRAINS_INDEX": str(index), "UNITE_BRAINS_CACHE": str(Path(tmp) / "cache")}
            cmd = [sys.executable, "brains.py", "remove"]
            if keep_blobs:
                cmd.append("--keep-blobs")
            cmd.extend(shas)
            r = subprocess.run(
                cmd,
                cwd=TOOLS,
                env=env,
                capture_output=True,
                text=True,
                timeout=300,
            )
        if r.returncode != 0:
            return 502, {"error": f"brains.py remove exited {r.returncode}: {(r.stderr or r.stdout).strip()[-400:]}"}
        return 200, {"creature": creature, "removed": names}
    finally:
        _build_lock.release()


def upload_to(c, name: str, data: bytes, content_type_: str) -> None:
    from azure.storage.blob import ContentSettings

    c.upload_blob(name, data, overwrite=True, content_settings=ContentSettings(content_type=content_type_))


# ─── reward plug-in smoke test ───────────────────────────────────────────────


def smoke_skill(body: dict) -> tuple[int, dict]:
    """The PC's check of an AI-written reward plug-in (AST rules + 20 MuJoCo steps) on any model, built-in or cloud."""
    creature, skill = str(body.get("creature") or ""), str(body.get("skill") or "")
    code, spec = body.get("code"), body.get("spec")
    if not ID_RE.match(creature) and not re.fullmatch(r"[a-z][a-z0-9_-]{1,63}", creature):
        return 400, {"error": "creature is not a model id"}
    if not SKILL_RE.match(skill):
        return 400, {"error": "skill must be a lowercase id"}
    if not isinstance(code, str) or not isinstance(spec, str) or not code.strip() or not spec.strip():
        return 400, {"error": "code and spec must be text"}
    if not _build_lock.acquire(timeout=90):
        return 409, {"error": "A model is being built. Try again in a minute."}
    try:
        if not built_in(creature) and not sync_one(creature):
            return 404, {"error": f"There is no model '{creature}'."}
        with tempfile.TemporaryDirectory(prefix="unite-smoke-") as tmp:
            (Path(tmp) / f"{skill}.py").write_text(code, encoding="utf-8")
            spec_path = Path(tmp) / f"{skill}.json"
            spec_path.write_text(spec, encoding="utf-8")
            r = subprocess.run(
                [
                    sys.executable,
                    "validate_skill_plugin.py",
                    "--smoke",
                    "--creature",
                    creature,
                    "--skill",
                    skill,
                    "--spec",
                    str(spec_path),
                    "--json",
                ],
                cwd=TOOLS,
                env=tool_env(),
                capture_output=True,
                text=True,
                timeout=SMOKE_TIMEOUT_S,
            )
    except subprocess.TimeoutExpired:
        return 200, {"ran": True, "ok": False, "error": f"MuJoCo smoke check timed out after {SMOKE_TIMEOUT_S} s."}
    finally:
        _build_lock.release()
    dto = last_json(r.stdout)
    if dto is not None:
        return 200, {"ran": True, "ok": bool(dto.get("ok")), "terms": dto.get("terms") or [], "error": dto.get("error")}
    tail = (r.stderr or r.stdout).strip()[-400:]
    return 200, {"ran": True, "ok": False, "error": f"Smoke check exited {r.returncode}: {tail}"}


# ─── GitHub model-pack export ────────────────────────────────────────────────

OWNER_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9-]{0,38}$")
REPO_RE = re.compile(r"^Po[A-Za-z0-9_-]{1,60}$")
EXPORT_MODEL_RE = re.compile(r"^[a-z][a-z0-9_-]{1,63}$")
EXPORT_BRAIN_RE = re.compile(r"^[a-zA-Z0-9][a-zA-Z0-9._-]{0,95}$")
REL_PATH_RE = re.compile(r"^[a-zA-Z0-9_./-]{1,120}$")
EXPORT_STEPS = ("clone", "export", "push")


def _is_safe_rel_path(value: str) -> bool:
    if not REL_PATH_RE.match(value):
        return False
    if value.startswith("/") or value.endswith("/") or "\\" in value:
        return False
    return all(part not in ("", ".", "..") for part in value.split("/"))


def scrub_secret(text: str, secret: str) -> str:
    return text.replace(secret, "***") if secret else text


def export_pack_problem(body: dict) -> str | None:
    owner = str(body.get("owner") or "")
    repo = str(body.get("repo") or "")
    model_id = str(body.get("modelId") or "")
    if not OWNER_RE.match(owner):
        return "owner is not a valid GitHub owner"
    if not REPO_RE.match(repo) or not (repo.endswith("Unreal") or repo == "PoRobotTrain"):
        return "repo must be a registered UNITE app repo"
    if not EXPORT_MODEL_RE.match(model_id):
        return "modelId is not a valid model id"
    brains = body.get("brains")
    if not isinstance(brains, list) or not brains or len(brains) > 50:
        return "brains must be a non-empty list of up to 50 brain names"
    if any(not isinstance(b, str) or not EXPORT_BRAIN_RE.match(b) for b in brains):
        return "brains contains an invalid brain name"
    folder = str(body.get("folder") or "unite/brains")
    if not _is_safe_rel_path(folder):
        return "folder must be a safe relative path"
    index = body.get("index")
    if index is not None and index != "" and not _is_safe_rel_path(str(index)):
        return "index must be a safe relative path"
    out_dir = str(body.get("outDir") or "unite")
    if not _is_safe_rel_path(out_dir):
        return "outDir must be a safe relative path"
    lang = str(body.get("runtimeLang") or "py")
    if lang not in ("cpp", "py"):
        return "runtimeLang must be cpp or py"
    token = body.get("githubToken")
    if not isinstance(token, str) or not token.strip():
        return "githubToken is required"
    return None


def upsert_registry_json(
    existing_text: str,
    brain_name: str,
    rel_onnx: str,
    sidecar: dict | None,
    status: str = "release",
    app_name: str = "UNITE",
) -> tuple[str, str]:
    doc = json.loads(existing_text)
    policies = doc.setdefault("policies", [])
    sha = str((sidecar or {}).get("policy_sha256") or "")
    entry = {
        "name": brain_name,
        "path": rel_onnx,
        "app": app_name,
        "creature": (sidecar or {}).get("creature") or "",
        "skill": (sidecar or {}).get("skill") or "",
        "tier": status,
        "n_obs": (sidecar or {}).get("n_obs"),
        "n_action": (sidecar or {}).get("n_action"),
        "interface_sha256_16": (sidecar or {}).get("interface_sha256_16") or "",
        "morphology_sha256_16": (sidecar or {}).get("morphology_sha256_16") or "",
        "physics_sha256_16": (sidecar or {}).get("physics_sha256_16") or "",
        "policy_sha256": sha,
        "status": status,
        "portable": bool((sidecar or {}).get("portable")),
        "robot_ready": bool((sidecar or {}).get("robot_ready")),
        "source": "shared brain store (R44), copied by PoPunkouterSoftware Export to repo",
    }
    for i, existing in enumerate(policies):
        if isinstance(existing, dict) and (
            existing.get("name") == brain_name or (sha and existing.get("policy_sha256") == sha)
        ):
            policies[i] = {**existing, **{k: v for k, v in entry.items() if v not in ("", None)}}
            return json.dumps(doc, indent=2) + "\n", "updated"
    policies.append(entry)
    return json.dumps(doc, indent=2) + "\n", "added"


def _is_creature_locked(repo_dir: Path, model_id: str) -> bool:
    lock_path = repo_dir / "contracts.lock.json"
    if not lock_path.is_file():
        return False
    try:
        data = json.loads(lock_path.read_text(encoding="utf-8"))
        return any(isinstance(e, dict) and e.get("id") == model_id for e in (data.get("creatures") or []))
    except (OSError, ValueError):
        return False


def _is_unite_app_repo(repo_dir: Path, repo: str) -> bool:
    """True when the cloned repo is PoRobotTrain, has a root unite.app.json, or contains any .uproject (root or nested under unreal/)."""
    return repo == "PoRobotTrain" or (repo_dir / "unite.app.json").is_file() or any(repo_dir.rglob("*.uproject"))


def export_pack(job: Job, body: dict) -> None:
    """Clones a UNITE app repo from GitHub, adopts/fetches/deploys brains + model + UE5 presets, commits & pushes."""
    owner = str(body["owner"])
    repo = str(body["repo"])
    model_id = str(body["modelId"])
    brains = [str(b) for b in body["brains"]]
    folder = str(body.get("folder") or "unite/brains")
    index_rel = str(body.get("index") or "")
    out_dir = str(body.get("outDir") or "unite")
    lang = str(body.get("runtimeLang") or "py")
    include_ue5 = bool(body.get("includeUe5Presets", True))
    dry_run = bool(body.get("dryRun", False))
    token = str(body["githubToken"]).strip()
    remote_url = f"https://github.com/{owner}/{repo}.git"

    tmp = Path(tempfile.mkdtemp(prefix="unite-export-"))
    askpass = tmp / "askpass.sh"
    askpass.write_text(
        "#!/bin/sh\n"
        'case "$1" in\n'
        '*Username*) printf \'%s\\n\' "x-access-token" ;;\n'
        '*) printf \'%s\\n\' "$UNITE_GH_TOKEN" ;;\n'
        "esac\n",
        encoding="utf-8",
    )
    os.chmod(askpass, 0o700)
    git_env = {
        **tool_env(),
        "GIT_ASKPASS": str(askpass),
        "UNITE_GH_TOKEN": token,
        "GIT_TERMINAL_PROMPT": "0",
        "GIT_LFS_SKIP_SMUDGE": "1",
    }

    def run_git(args: list[str], cwd: Path, timeout_s: int = 180) -> tuple[int, str]:
        r = subprocess.run(
            ["git", *args],
            cwd=cwd,
            env=git_env,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=timeout_s,
        )
        out = scrub_secret((r.stdout + "\n" + r.stderr).strip(), token)
        for line in out.splitlines():
            job.add(line)
        return r.returncode, out

    try:
        with _build_lock:
            job.begin("clone")
            repo_dir = tmp / repo
            code, out = run_git(
                ["clone", "--depth", "1", "--filter=blob:none", "--sparse", remote_url, str(repo_dir)],
                tmp,
                timeout_s=120,
            )
            if code != 0:
                raise RuntimeError(f"Could not clone {owner}/{repo}: {out[-300:]}")
            code, out = run_git(
                [
                    "sparse-checkout",
                    "set",
                    "--no-cone",
                    "/unite.app.json",
                    "/contracts.lock.json",
                    "/unite/**",
                    "/agents/**",
                    "/Source/**",
                    "/sim/**",
                    "/Scripts/**",
                    "/scripts/**",
                    "/RobotControl/configs/**",
                    "/RobotControl/models/**",
                    "*.uproject",
                ],
                repo_dir,
                timeout_s=120,
            )
            if code != 0:
                raise RuntimeError(f"sparse-checkout failed for {owner}/{repo}: {out[-300:]}")
            if not _is_unite_app_repo(repo_dir, repo):
                raise RuntimeError(f"{owner}/{repo} is not a UNITE app (no unite.app.json or .uproject found).")
            job.finish("clone")

            job.begin("export")
            scratch_index = tmp / "brains.json"
            current_index = read_blob(brains_container(), CLOUD_INDEX)
            scratch_index.write_bytes(current_index or b'{"brains": []}')
            brain_env = {"UNITE_BRAINS_INDEX": str(scratch_index), "UNITE_BRAINS_CACHE": str(tmp / "cache")}

            if not built_in(model_id) and not sync_one(model_id):
                code, _ = run_step(job, ["brains.py", "restore-model", brains[0]], TOOLS, brain_env)
                if code != 0:
                    raise RuntimeError(f"Model '{model_id}' is missing and could not be restored from the brain store.")
            elif built_in(model_id) and model_id not in OFFICIAL_MESH_MODELS:
                sync_visual_overlay(model_id)

            target_brains_dir = repo_dir / folder
            if not _is_creature_locked(repo_dir, model_id):
                code, _ = run_step(
                    job,
                    ["adopt_creature.py", model_id, "--repo", str(repo_dir), "--lang", lang, "--out-dir", out_dir],
                    TOOLS,
                    brain_env,
                )
                if code != 0:
                    raise RuntimeError(f"Could not adopt model '{model_id}' into {repo}.")

            for brain_name in brains:
                job.add(f"=== {brain_name} -> {owner}/{repo} ===")
                code, _ = run_step(
                    job, ["brains.py", "fetch", brain_name, "--out", str(target_brains_dir)], TOOLS, brain_env
                )
                if code != 0:
                    raise RuntimeError(f"Could not fetch brain '{brain_name}'.")
                brain_dir = target_brains_dir / brain_name
                if index_rel and (repo_dir / index_rel).is_file():
                    onnx_files = sorted(brain_dir.glob("*.onnx"))
                    if onnx_files:
                        sidecar_path = onnx_files[0].with_suffix(".json")
                        sidecar = (
                            json.loads(sidecar_path.read_text(encoding="utf-8")) if sidecar_path.is_file() else None
                        )
                        rel_onnx = onnx_files[0].relative_to(repo_dir).as_posix()
                        updated, outcome = upsert_registry_json(
                            (repo_dir / index_rel).read_text(encoding="utf-8"),
                            brain_name,
                            rel_onnx,
                            sidecar,
                        )
                        (repo_dir / index_rel).write_text(updated, encoding="utf-8")
                        job.add(f"Listed in {repo}/{index_rel} ({outcome}).")
                if include_ue5 and repo.endswith("Unreal"):
                    arena = "track" if "race" in repo.lower() else "court"
                    run_step(
                        job,
                        ["unite_ue_export.py", "--creature", model_id, "--out", str(brain_dir), "--arena", arena],
                        TOOLS,
                        brain_env,
                    )

            code, _ = run_step(
                job, ["brains.py", "deploy-model", model_id, "--repo", str(repo_dir)], TOOLS, brain_env
            )
            if code != 0:
                raise RuntimeError(f"Could not deploy model '{model_id}' into {repo}.")

            if not index_rel and (repo_dir / "scripts" / "agent_registry.py").is_file():
                code, out = run_git(["add", "-A"], repo_dir, timeout_s=60)
                if code != 0:
                    raise RuntimeError(f"git add failed before registry refresh: {out[-300:]}")
                code, _ = run_step(job, ["scripts/agent_registry.py"], repo_dir, brain_env)
                if code != 0:
                    raise RuntimeError(f"Refreshing agents/registry.json failed in {repo}.")
            job.finish("export")

            job.begin("push")
            _, status_out = run_git(["status", "--porcelain"], repo_dir, timeout_s=60)
            if not status_out.strip():
                job.add(f"[GitHub {owner}/{repo}] Already up to date (no file changes to push).")
                job.finish("push")
                job.result = {"repo": repo, "sha": "", "commitUrl": ""}
                with job.lock:
                    job.state = "done"
                return
            if dry_run:
                job.add(f"[Dry run] Verified pack & presets for {owner}/{repo}. Skipping commit and push.")
                job.finish("push")
                job.result = {"repo": repo, "sha": "", "commitUrl": ""}
                with job.lock:
                    job.state = "done"
                return

            run_git(["config", "user.name", "PoPunkouterSoftware"], repo_dir, timeout_s=30)
            run_git(["config", "user.email", "unite@popunkouter.dev"], repo_dir, timeout_s=30)
            code, out = run_git(["add", "-A"], repo_dir, timeout_s=60)
            if code != 0:
                raise RuntimeError(f"git add failed: {out[-300:]}")
            noun = "brain" if len(brains) == 1 else "brains"
            commit_msg = f"UNITE: copy {model_id} pack ({len(brains)} {noun})"
            code, out = run_git(["commit", "-m", commit_msg], repo_dir, timeout_s=60)
            if code != 0:
                raise RuntimeError(f"git commit failed: {out[-300:]}")
            for attempt in range(3):
                code, out = run_git(["push", "origin", "HEAD"], repo_dir, timeout_s=180)
                if code == 0:
                    break
                if attempt < 2 and ("non-fast-forward" in out or "fetch first" in out or "rejected" in out):
                    job.add(f"[Push] Remote advanced during export; rebasing and retrying ({attempt + 1}/2)...")
                    fcode, fout = run_git(["fetch", "origin", "HEAD"], repo_dir, timeout_s=120)
                    if fcode != 0:
                        raise RuntimeError(f"git fetch before rebase failed: {fout[-300:]}")
                    rcode, rout = run_git(["rebase", "FETCH_HEAD"], repo_dir, timeout_s=120)
                    if rcode != 0:
                        run_git(["rebase", "--abort"], repo_dir, timeout_s=30)
                        raise RuntimeError(f"git rebase failed: {rout[-300:]}")
                    continue
                raise RuntimeError(f"git push failed: {out[-300:]}")
            _, sha_out = run_git(["rev-parse", "--short", "HEAD"], repo_dir, timeout_s=30)
            sha = sha_out.strip().splitlines()[-1] if sha_out.strip() else ""
            commit_url = f"https://github.com/{owner}/{repo}/commit/{sha}" if sha else ""
            job.add(
                f"Pushed {model_id} pack ({len(brains)} {noun}) to https://github.com/{owner}/{repo} (commit {sha})."
            )
            job.finish("push")
            job.result = {"repo": repo, "sha": sha, "commitUrl": commit_url}
            with job.lock:
                job.state = "done"
    except Exception as ex:  # noqa: BLE001 - every failure is reported on the job (with token scrubbed)
        job.fail(scrub_secret(str(ex), token))
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


DELETE_REPO_NAME = "PoPunkouterSoftware"


def delete_repo_model_problem(body: dict) -> tuple[int, str] | None:
    """Validates POST /models/delete-repo body; returns (status_code, error) or None."""
    owner = str(body.get("owner") or "")
    repo = str(body.get("repo") or DELETE_REPO_NAME)
    model_id = str(body.get("modelId") or "")
    if not OWNER_RE.match(owner):
        return 400, "owner is not a valid GitHub owner"
    if repo != DELETE_REPO_NAME:
        return 400, f"repo must be {DELETE_REPO_NAME}"
    if not EXPORT_MODEL_RE.match(model_id):
        return 400, "modelId is not a valid model id"
    if model_id == "unitree_r1_a5":
        return 409, "The Unitree R1 is your physical robot twin: it cannot be deleted."
    token = body.get("githubToken")
    if not isinstance(token, str) or not token.strip():
        return 400, "githubToken is required"
    return None


def delete_repo_model(body: dict) -> tuple[int, dict]:
    """Deletes a git-committed model from PoPunkouterSoftware via sparse clone + remove_model.py + git push."""
    if problem := delete_repo_model_problem(body):
        return problem[0], {"error": problem[1]}

    owner = str(body["owner"])
    repo = str(body.get("repo") or DELETE_REPO_NAME)
    model_id = str(body["modelId"])
    token = str(body["githubToken"]).strip()
    remote_url = f"https://github.com/{owner}/{repo}.git"

    if not _build_lock.acquire(timeout=90):
        return 409, {"error": "Another model or brain is being processed. Try again in a minute."}

    tmp = Path(tempfile.mkdtemp(prefix="unite-delrepo-"))
    try:
        askpass = tmp / "askpass.sh"
        askpass.write_text(
            "#!/bin/sh\n"
            'case "$1" in\n'
            '*Username*) printf \'%s\\n\' "x-access-token" ;;\n'
            '*) printf \'%s\\n\' "$UNITE_GH_TOKEN" ;;\n'
            "esac\n",
            encoding="utf-8",
        )
        os.chmod(askpass, 0o700)
        git_env = {
            **tool_env(),
            "GIT_ASKPASS": str(askpass),
            "UNITE_GH_TOKEN": token,
            "GIT_TERMINAL_PROMPT": "0",
            "GIT_LFS_SKIP_SMUDGE": "1",
        }

        def run_git(args: list[str], cwd: Path, timeout_s: int = 120) -> tuple[int, str]:
            r = subprocess.run(
                ["git", *args],
                cwd=cwd,
                env=git_env,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=timeout_s,
            )
            return r.returncode, scrub_secret((r.stdout + "\n" + r.stderr).strip(), token)

        repo_dir = tmp / repo
        code, out = run_git(
            ["clone", "--depth", "1", "--filter=blob:none", "--sparse", remote_url, str(repo_dir)],
            tmp,
        )
        if code != 0:
            return 502, {"error": f"Could not clone {owner}/{repo}: {out[-300:]}"}

        code, out = run_git(
            [
                "sparse-checkout",
                "set",
                "--no-cone",
                "/scripts/global/remove_model.py",
                "/scripts/global/unite_factory.json",
                "/unite/creatures/**",
                "/unite/benchmarks/history.json",
                "/unite/speed/runs.jsonl",
                "/src/PoPunkouterSoftware.Api/App_Data/global/unite.json",
                "/src/PoPunkouterSoftware.Api/App_Data/global/unite_gallery/**",
            ],
            repo_dir,
        )
        if code != 0:
            return 502, {"error": f"sparse-checkout failed for {owner}/{repo}: {out[-300:]}"}

        remover = repo_dir / "scripts" / "global" / "remove_model.py"
        if not remover.is_file():
            return 502, {"error": f"remove_model.py not found in {owner}/{repo}."}

        r = subprocess.run(
            [sys.executable, "-X", "utf8", str(remover), model_id, "--repo", str(repo_dir)],
            cwd=repo_dir,
            env=tool_env(),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=120,
        )
        summary = last_json(r.stdout) or {}
        problems = summary.get("problems") or []
        removed_paths = summary.get("removed") or []
        if r.returncode != 0 or problems:
            detail = " ".join(str(p) for p in problems) if problems else (r.stderr or r.stdout).strip()[-300:]
            return 502, {"error": scrub_secret(f"remove_model.py failed for {model_id}: {detail}", token)}

        _, status_out = run_git(["status", "--porcelain"], repo_dir, timeout_s=60)
        sha = ""
        commit_url = ""
        if status_out.strip():
            run_git(["config", "user.name", "PoPunkouterSoftware"], repo_dir, timeout_s=30)
            run_git(["config", "user.email", "unite@popunkouter.dev"], repo_dir, timeout_s=30)
            code, out = run_git(["add", "-A"], repo_dir, timeout_s=60)
            if code != 0:
                return 502, {"error": f"git add failed: {out[-300:]}"}
            code, out = run_git(["commit", "-m", f"UNITE: remove model {model_id}"], repo_dir, timeout_s=60)
            if code != 0:
                return 502, {"error": f"git commit failed: {out[-300:]}"}
            for attempt in range(3):
                code, out = run_git(["push", "origin", "HEAD"], repo_dir, timeout_s=120)
                if code == 0:
                    break
                if attempt < 2 and ("non-fast-forward" in out or "fetch first" in out or "rejected" in out):
                    fcode, fout = run_git(["fetch", "origin", "HEAD"], repo_dir, timeout_s=120)
                    if fcode != 0:
                        return 502, {"error": f"git fetch before rebase failed: {fout[-300:]}"}
                    rcode, rout = run_git(["rebase", "FETCH_HEAD"], repo_dir, timeout_s=120)
                    if rcode != 0:
                        run_git(["rebase", "--abort"], repo_dir, timeout_s=30)
                        return 502, {"error": f"git rebase failed: {rout[-300:]}"}
                    continue
                return 502, {"error": f"git push failed: {out[-300:]}"}
            _, sha_out = run_git(["rev-parse", "--short", "HEAD"], repo_dir, timeout_s=30)
            sha = sha_out.strip().splitlines()[-1] if sha_out.strip() else ""
            commit_url = f"https://github.com/{owner}/{repo}/commit/{sha}" if sha else ""

        blobs_removed = 0
        try:
            blobs_removed = delete_prefix(model_id)
        except Exception:  # noqa: BLE001 - best-effort cleanup of optional cloud overlay/mirror blobs
            blobs_removed = 0
        shutil.rmtree(CREATURES / model_id, ignore_errors=True)
        for rel in gallery_rel_paths(model_id):
            (GALLERY_OUT / rel).unlink(missing_ok=True)

        return 200, {
            "id": model_id,
            "removed": removed_paths,
            "sha": sha,
            "commitUrl": commit_url,
            "blobs": blobs_removed,
        }
    except Exception as ex:  # noqa: BLE001
        return 502, {"error": scrub_secret(str(ex), token)}
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
        _build_lock.release()


# ─── HTTP ────────────────────────────────────────────────────────────────────


class Handler(BaseHTTPRequestHandler):
    server_version = "unite-tools/1"

    def log_message(self, fmt, *args):  # one line per request, no bodies
        sys.stderr.write(f"{self.command} {self.path.split('?')[0]} -> {args[1] if len(args) > 1 else ''}\n")

    def reply(self, status: int, payload: dict) -> None:
        data = json.dumps(payload).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def authorized(self) -> bool:
        given = self.headers.get("X-Unite-Key", "")
        if not KEY or not hmac.compare_digest(given.encode(), KEY.encode()):
            self.reply(401, {"error": "missing or wrong X-Unite-Key"})
            return False
        return True

    def body(self) -> dict:
        if "chunked" in (self.headers.get("Transfer-Encoding") or "").lower():
            raise ValueError("send the body with a Content-Length, not chunked")
        length = int(self.headers.get("Content-Length") or 0)
        if length > MAX_BODY:
            raise ValueError("body too large")
        raw = self.rfile.read(length) if length else b"{}"
        data = json.loads(raw or b"{}")
        if not isinstance(data, dict):
            raise ValueError("body must be a JSON object")
        return data

    def do_GET(self):  # noqa: N802
        path = self.path.split("?")[0]
        if path == "/health":
            return self.reply(200, {"ok": True, "tools": TOOLS.is_dir()})
        if not self.authorized():
            return None
        m = re.fullmatch(r"/models/jobs/([0-9a-f]{12})", path)
        if m:
            with _jobs_lock:
                job = _jobs.get(m.group(1))
            return self.reply(200, job.snapshot()) if job else self.reply(404, {"error": "no such job"})
        return self.reply(404, {"error": "not found"})

    def do_POST(self):  # noqa: N802
        if not self.authorized():
            return None
        path = self.path.split("?")[0]
        try:
            body = self.body()
            if path == "/preview/preset":
                return self.reply(*run_preview(["--preview-preset", *preset_args(body)]))
            if path == "/preview/mjcf":
                mjcf = str(body.get("mjcf") or "")
                if "<mujoco" not in mjcf:
                    return self.reply(400, {"error": "mjcf must be MuJoCo XML"})
                with tempfile.TemporaryDirectory(prefix="unite-preview-") as tmp:
                    xml = Path(tmp) / "draft.xml"
                    xml.write_text(mjcf, encoding="utf-8")
                    return self.reply(
                        *run_preview(
                            [
                                "--preview-mjcf",
                                str(xml),
                                "--contract-kind",
                                safe_kind(body.get("kind")),
                                "--category",
                                safe_category(body.get("category")),
                            ]
                        )
                    )
            if path == "/skills/smoke":
                return self.reply(*smoke_skill(body))
            if path == "/brains/publish":
                if problem := publish_problem(body):
                    return self.reply(400, {"error": problem})
                return self.start(Job(str(body["name"]), ("fetch", "publish", "report")), publish_brain, body)
            if path == "/brains/remove":
                return self.reply(*remove_brains(body))
            if path == "/export/pack":
                if problem := export_pack_problem(body):
                    return self.reply(400, {"error": problem})
                return self.start(Job(f"{body['modelId']}-{body['repo']}", EXPORT_STEPS), export_pack, body)
            if path == "/models/delete-repo":
                return self.reply(*delete_repo_model(body))
            if path == "/models":
                cid = str(body.get("id") or "")
                if not ID_RE.match(cid):
                    error = "id must be 2-32 lowercase letters, digits or _, starting with a letter"
                    return self.reply(400, {"error": error})
                if body.get("mode") not in ("preset", "custom", "upload", "refine"):
                    return self.reply(400, {"error": "mode must be preset, custom, upload or refine"})
                if body.get("mode") == "refine":
                    return self.start(Job(cid, model_steps(body)), refine_mesh, body)
                if body.get("mode") == "preset":
                    preset_args(body)
                if body.get("mode") == "upload":
                    if problem := upload_problem(body):
                        return self.reply(400, {"error": problem})
                return self.start(Job(cid, model_steps(body)), build, body)
        except (ValueError, TypeError) as ex:
            return self.reply(400, {"error": str(ex)})
        return self.reply(404, {"error": "not found"})

    def start(self, job: Job, work, body: dict) -> None:
        """Runs one build or publish in the background (one at a time) and answers 202 with the job to poll."""
        if _build_lock.locked():
            return self.reply(409, {"error": "Another model or brain is being processed. Wait for it to finish."})
        with _jobs_lock:
            for old in [k for k, v in _jobs.items() if time.time() - v.started > 6 * 3600]:
                del _jobs[old]
            _jobs[job.id] = job
        threading.Thread(target=work, args=(job, body), daemon=True).start()
        return self.reply(202, job.snapshot())

    def do_DELETE(self):  # noqa: N802
        if not self.authorized():
            return None
        m = re.fullmatch(r"/models/([a-z][a-z0-9_]{1,31})", self.path.split("?")[0])
        if not m:
            return self.reply(404, {"error": "not found"})
        return self.reply(*delete_model(m.group(1)))


def main() -> int:
    if not KEY:
        print("UNITE_TOOLS_KEY is not set: every call but /health is refused.", file=sys.stderr)
    print(f"unite-tools listening on :{PORT} (repo {REPO}, blob {BLOB_URL}/{BLOB_CONTAINER})", flush=True)
    ThreadingHTTPServer(("0.0.0.0", PORT), Handler).serve_forever()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
