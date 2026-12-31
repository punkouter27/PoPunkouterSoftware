# /// script
# requires-python = "==3.12.*"
# dependencies = []
# ///
"""The shared brain store (R44): every app's brains in one place, found by hash, refused when they don't fit.

The robot models stay here in git (creatures/). The brains (.onnx + sidecar + training card) live in Azure blob
storage, account `stpobrains` in the PoShared resource group, container `brains`, one folder per brain:

    <creature>/<policy_sha256>/<name>.onnx | <name>.json | <name>.training.json | train_log.csv

A blob folder is named by the brain's own hash, so a published brain never changes.

The index has one home (owner, 2026-12-10: train on the laptop sometimes, on the Azure site other times): the store's
own `_index/brains.json`. publish and remove change it with an ETag check, so a publish on the laptop and one on the
Azure site at the same moment cannot overwrite each other, and both sites see a brain the moment it is published.
`brains.json` (beside this folder) is its committed snapshot, so every change to it is still reviewed in git: publish,
remove and pull-cloud rewrite it from the cloud index. A --local-only brain is the one kind kept only in the snapshot.

Each brain also points at the exact model it was trained on (owner, 2026-12-08): publish stores a snapshot of
`creatures/<creature>/` once per content hash, so a model deleted or changed here later never strands its brains:

    _models/<creature>/<model_sha256>/model.json | contract.json | creature.xml | scene.xml | meshes/... | ...

`model.json` lists every file with its sha256; model_sha256 is the hash of that list. When a model and its brains are
deployed to an app, the app gets this snapshot as a committed copy in `unite/models/<creature>/` and runs from it, never
from here (R26, R27, owner 2026-12-08): `deploy-model` writes it.

    python tools/brains.py list                                  # the index
    python tools/brains.py publish <policy.onnx> --app PoBoxUnreal [--legacy] [--name N] [--note TEXT]
    python tools/brains.py publish <policy.onnx> --recertify      # the same ONNX graded again (R46): replace its
                                                                 # sidecar, card and log; keep name, app and note
    python tools/brains.py fetch <name | sha256 prefix> --out <dir> [--with-model]
                                                                 # download + hash check + sidecar check
                                                                 # (--with-model: its model in <dir>/<name>/model/)
    python tools/brains.py restore-model <name | sha256 prefix>   # put the brain's model back in creatures/<id>/
                                                                 # when that folder is missing (deleted here)
    python tools/brains.py deploy-model <creature> --repo <app repo>
                                                                 # copy the model its deployed brains were trained
                                                                 # on into <repo>/unite/models/<creature>/ (+ the
                                                                 # UNITE data it runs with into <repo>/unite/data/)
    python tools/brains.py check [--remote]                      # index vs contracts (and vs the blobs)
    python tools/brains.py pull-cloud                            # rewrite brains.json from the cloud index and copy
                                                                 # the cloud's run reports into git (07:00 refresh)
    python tools/brains.py push-cloud                            # once: copy brains.json's brains into the cloud
                                                                 # index and make it the one index
    python tools/brains.py remove (<name | sha256 prefix> ... | --superseded) [--keep-blobs]
                                                                 # drop index entries and delete their blob folders

publish runs the R10/R14 sidecar check first (verify_policy.py --verify-sidecar) and refuses a brain that fails it,
unless --legacy: a legacy brain is stored as evidence and every loader refuses it by design (R14, R22).
fetch re-hashes the download and re-verifies the sidecar; an app loading a brain it did not train still adds
--require-portable itself (R41).

Needs the Azure CLI signed in to an account with Storage Blob Data Reader (fetch) or Contributor (publish) on
stpobrains; the account has no keys and no public access. Python standard library only.
Exit codes: 0 = OK, 1 = refused / inconsistent, 2 = cannot decide (missing file, az failure).
"""

from __future__ import annotations

import argparse
import concurrent.futures
import datetime as dt
import fnmatch
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET
from collections.abc import Callable, Sequence
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_training as T  # noqa: E402
import pocontract_lib as L  # noqa: E402
import unite_posture as P  # noqa: E402
import unite_ue_export as UE  # noqa: E402

UNITE = Path(__file__).resolve().parent.parent
INDEX = (
    Path(os.environ["UNITE_BRAINS_INDEX"]).resolve() if os.environ.get("UNITE_BRAINS_INDEX") else UNITE / "brains.json"
)
LOCAL_CACHE = (
    Path(os.environ["UNITE_BRAINS_CACHE"]).resolve()
    if os.environ.get("UNITE_BRAINS_CACHE")
    else UNITE / ".local" / "brains_cache"
)
ACCOUNT, CONTAINER = "stpobrains", "brains"
MODELS = "_models"  # the model snapshots' top folder in the container; "_" keeps it apart from creature ids
# The one index of published brains (owner, 2026-12-10), written by brains.py on the laptop and in the UNITE tools
# service; "canonical": true once push-cloud has copied brains.json into it. Run reports of brains marked Complete on
# the Azure site sit under _reports/; pull-cloud copies both into git.
CLOUD_INDEX = "_index/brains.json"
CLOUD_COMMENT = (
    "The one index of published brains (R44). Written only by tools/brains.py (publish, remove) with an ETag "
    "check; unite/brains.json is its committed snapshot. Do not hand-edit."
)
CONFLICT = ("ConditionNotMet", "BlobAlreadyExists")  # the ETag check failed: someone else wrote the index first
CLOUD_REPORTS = "_reports"
CREATURES_CONTAINER = "creatures"
SITE_RUNS = UNITE.parent / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global" / "reports" / "runs"
SITE_GALLERY = UNITE.parent / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global" / "unite_gallery"
STATUSES = ("dev", "release", "robot", "smoke", "legacy")


def sha256(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


_REST_TOKEN: str | None = None
_REST_TOKEN_LOCK = threading.Lock()
_REST_VERSION = "2023-11-03"


def _storage_token() -> str | None:
    """Obtain an Azure Storage AAD Bearer token once per process (replaces 6-10 slow az.cmd subprocesses)."""
    global _REST_TOKEN
    if _REST_TOKEN:
        return _REST_TOKEN
    with _REST_TOKEN_LOCK:
        if _REST_TOKEN:
            return _REST_TOKEN
        exe = shutil.which("az") or shutil.which("az.cmd")
        if not exe:
            return None
        r = subprocess.run(
            [
                exe,
                "account",
                "get-access-token",
                "--resource",
                "https://storage.azure.com/",
                "--query",
                "accessToken",
                "-o",
                "tsv",
                "--only-show-errors",
            ],
            capture_output=True,
            text=True,
        )
        tok = (r.stdout or "").strip()
        if r.returncode == 0 and tok:
            _REST_TOKEN = tok
            return tok
        return None


def _rest_try(args: tuple[str, ...]) -> tuple[int, str, str] | None:
    """Fast pure-stdlib HTTPS Azure Blob REST handler for common az storage blob calls; returns None to fall back."""
    if len(args) < 2 or args[0] != "blob":
        return None
    op = args[1]
    if op not in ("list", "show", "download", "upload"):
        return None

    opts: dict[str, str] = {}
    i = 2
    while i < len(args):
        k = args[i]
        if k.startswith("-") and i + 1 < len(args):
            opts[k] = args[i + 1]
            i += 2
        else:
            return None

    container = opts.get("-c") or opts.get("--container-name")
    if not container:
        return None
    tok = _storage_token()
    if not tok:
        return None

    base = f"https://{ACCOUNT}.blob.core.windows.net/{urllib.parse.quote(container, safe='')}"
    common_headers = {
        "Authorization": f"Bearer {tok}",
        "x-ms-version": _REST_VERSION,
        "x-ms-date": dt.datetime.now(dt.timezone.utc).strftime("%a, %d %b %Y %H:%M:%S GMT"),
    }

    try:
        if op == "list" and opts.get("--query") == "[].name":
            prefix = opts.get("--prefix", "")
            names: list[str] = []
            marker = ""
            while True:
                qs = {"restype": "container", "comp": "list"}
                if prefix:
                    qs["prefix"] = prefix
                if marker:
                    qs["marker"] = marker
                req = urllib.request.Request(f"{base}?{urllib.parse.urlencode(qs)}", headers=common_headers, method="GET")
                with urllib.request.urlopen(req, timeout=30) as resp:
                    root = ET.fromstring(resp.read())
                for b in root.findall(".//Blob/Name"):
                    if b.text:
                        names.append(b.text)
                nxt = root.findtext("NextMarker")
                if not nxt:
                    break
                marker = nxt
            return 0, json.dumps(names), ""

        blob = opts.get("-n") or opts.get("--name")
        if not blob:
            return None
        blob_url = f"{base}/{urllib.parse.quote(blob, safe='/')}"

        if op == "show" and opts.get("--query") == "properties.etag" and opts.get("-o") == "tsv":
            req = urllib.request.Request(blob_url, headers=common_headers, method="HEAD")
            with urllib.request.urlopen(req, timeout=30) as resp:
                etag = (resp.headers.get("ETag") or "").strip()
            return 0, etag + "\n", ""

        if op == "download":
            dst = opts.get("-f") or opts.get("--file")
            if not dst:
                return None
            hdrs = dict(common_headers)
            if if_match := opts.get("--if-match"):
                hdrs["If-Match"] = if_match
            req = urllib.request.Request(blob_url, headers=hdrs, method="GET")
            with urllib.request.urlopen(req, timeout=60) as resp:
                Path(dst).parent.mkdir(parents=True, exist_ok=True)
                Path(dst).write_bytes(resp.read())
            return 0, "", ""

        if op == "upload":
            src = opts.get("-f") or opts.get("--file")
            if not src:
                return None
            data = Path(src).read_bytes()
            hdrs = dict(common_headers)
            hdrs["x-ms-blob-type"] = "BlockBlob"
            hdrs["Content-Length"] = str(len(data))
            if if_match := opts.get("--if-match"):
                hdrs["If-Match"] = if_match
            if if_none := opts.get("--if-none-match"):
                hdrs["If-None-Match"] = if_none
            elif opts.get("--overwrite", "true").lower() == "false":
                hdrs["If-None-Match"] = "*"
            req = urllib.request.Request(blob_url, data=data, headers=hdrs, method="PUT")
            with urllib.request.urlopen(req, timeout=120) as resp:
                resp.read()
            return 0, "", ""
    except urllib.error.HTTPError as exc:
        body = exc.read().decode("utf-8", errors="replace")
        err_code = exc.headers.get("x-ms-error-code") or ""
        return 1, "", f"HTTP {exc.code} {err_code}: {body[:300]}"
    except Exception:
        return None
    return None


def az_try(*args: str) -> tuple[int, str, str]:
    """`az storage ...` on the brain store: uses fast HTTPS Blob REST with cached AAD token, falling back to az CLI."""
    if os.environ.get("UNITE_BRAINS_FORCE_AZ_CLI") != "1":
        fast = _rest_try(args)
        if fast is not None:
            return fast
    exe = shutil.which("az") or shutil.which("az.cmd")
    if not exe:
        sys.exit("brains: the Azure CLI (az) is not installed")
    cmd = [exe, "storage", *args, "--account-name", ACCOUNT, "--auth-mode", "login", "--only-show-errors"]
    r = subprocess.run(cmd, capture_output=True, text=True)
    return r.returncode, r.stdout, r.stderr


def az(*args: str) -> str:
    code, out, err = az_try(*args)
    if code:
        print(err.strip() or out.strip(), file=sys.stderr)
        sys.exit(2)
    return out


def load_index() -> dict:
    if INDEX.is_file():
        return json.loads(INDEX.read_text(encoding="utf-8"))
    return {"_comment": "Generated by tools/brains.py publish (R44). Do not hand-edit.", "brains": []}


def save_index(ix: dict) -> None:
    ix["brains"].sort(key=lambda b: (b["creature"], b["app"], b["name"]))
    INDEX.write_text(json.dumps(ix, indent=2) + "\n", encoding="utf-8")


def contract_hashes(creature: str) -> dict | None:
    p = UNITE / "creatures" / creature / "contract.json"
    return json.loads(p.read_text(encoding="utf-8"))["hashes"] if p.is_file() else None


def verify_sidecar(onnx: Path, creature: str) -> tuple[bool, str]:
    tool = UNITE / "tools" / "verify_policy.py"
    extra = []
    side = onnx.with_suffix(".json")
    if side.is_file():  # R53: an app brain is checked as its own app's runtime checks it
        app = (json.loads(side.read_text(encoding="utf-8")).get("app_scene") or {}).get("app")
        if app:
            extra = ["--require-app", app]
    r = subprocess.run(
        [sys.executable, str(tool), str(onnx), "--creature", creature, "--verify-sidecar", *extra],
        capture_output=True,
        text=True,
    )
    return r.returncode == 0, (r.stdout + r.stderr).strip()


def run_sim2sim_gate(onnx: Path, creature: str, *, strict_missing_deps: bool = False) -> tuple[bool, str]:
    """Run standalone CPU MuJoCo + ORT Sim2Sim verification (Item #13) before blob publish."""
    tool = UNITE / "tools" / "sim2sim_gate.py"
    if not tool.is_file():
        return (False, "sim2sim_gate.py missing") if strict_missing_deps else (True, "sim2sim_gate.py absent (skipped)")
    r = subprocess.run(
        [
            sys.executable,
            str(tool),
            str(onnx),
            "--creature",
            creature,
            "--episodes",
            "1",
            "--episode-s",
            "1.0",
            "--verify-sidecar",
            "--no-fall-check",
        ],
        capture_output=True,
        text=True,
    )
    out = (r.stdout + r.stderr).strip()
    if r.returncode != 0 and not strict_missing_deps and "ModuleNotFoundError" in out:
        return True, f"sim2sim_gate skipped (optional runtime deps missing in {sys.executable})"
    return r.returncode == 0, out


def _hits(ix: dict, key: str) -> list[dict]:
    return [b for b in ix["brains"] if b["name"] == key or b["policy_sha256"].startswith(key.lower())]


def find(ix: dict, key: str) -> dict:
    hits = _hits(ix, key)
    if len(hits) != 1:
        sys.exit(f"brains: '{key}' matches {len(hits)} brains (give a longer sha256 prefix or the exact name)")
    return hits[0]


def lookup(key: str) -> dict:
    """A brain by name or sha256 prefix: from brains.json, else from the cloud index (published on the other machine
    since this snapshot was last pulled)."""
    hits = _hits(load_index(), key)
    if not hits and not _is_local_only_env():
        hits = _hits(_cloud_index() or {"brains": []}, key)
    if len(hits) != 1:
        sys.exit(f"brains: '{key}' matches {len(hits)} brains (give a longer sha256 prefix or the exact name)")
    return hits[0]


# ---------------------------------------------------------------------------------------------- the cloud index
def _sort_key(b: dict) -> tuple[str, str, str]:
    return (str(b.get("creature") or ""), str(b.get("app") or ""), str(b.get("name") or ""))


def _conflict(text: str) -> bool:
    return any(c in text for c in CONFLICT)


def _cloud_index() -> dict | None:
    """The cloud index as it is now, or None when there is none yet."""
    for _ in range(3):
        try:
            return _cloud_read()[0]
        except _Changed:
            continue
    sys.exit("brains: the cloud index kept changing while it was read; try again")


class _Changed(Exception):
    """The cloud index changed between reading its ETag and reading or writing it."""


def _cloud_read() -> tuple[dict | None, str | None]:
    """The cloud index and its ETag; (None, None) when there is none yet."""
    if CLOUD_INDEX not in json.loads(az("blob", "list", "-c", CONTAINER, "--prefix", "_index/", "--query", "[].name")):
        return None, None
    etag = az("blob", "show", "-c", CONTAINER, "-n", CLOUD_INDEX, "--query", "properties.etag", "-o", "tsv").strip()
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp, "cloud.json")
        code, out, err = az_try(
            "blob",
            "download",
            "-c",
            CONTAINER,
            "-n",
            CLOUD_INDEX,
            "-f",
            str(path),
            "--overwrite",
            "true",
            "--if-match",
            etag,
        )
        if code:
            if _conflict(err + out):
                raise _Changed
            print(err.strip() or out.strip(), file=sys.stderr)
            sys.exit(2)
        return json.loads(path.read_text(encoding="utf-8")), etag


def update_cloud_index(change: Callable[[list[dict]], list[dict]], *, canonical: bool | None = None) -> dict:
    """Read the cloud index, apply change to its brains and write it back only if nobody wrote it in between (ETag);
    retried on a conflict. The index as written."""
    for attempt in range(8):
        try:
            cloud, etag = _cloud_read()
        except _Changed:
            time.sleep(0.5 * (attempt + 1))
            continue
        ix = cloud or {"brains": []}
        ix["_comment"] = CLOUD_COMMENT
        ix["brains"] = sorted(change([dict(b) for b in ix.get("brains", [])]), key=_sort_key)
        if canonical is not None:
            ix["canonical"] = canonical
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp, "brains.json")
            path.write_text(json.dumps(ix, indent=2) + "\n", encoding="utf-8")
            only_if = ["--if-match", etag] if etag else ["--if-none-match", "*"]
            code, out, err = az_try(
                "blob", "upload", "-c", CONTAINER, "-n", CLOUD_INDEX, "-f", str(path), "--overwrite", "true", *only_if
            )
        if code == 0:
            return ix
        if not _conflict(err + out):
            print(err.strip() or out.strip(), file=sys.stderr)
            sys.exit(2)
        time.sleep(0.5 * (attempt + 1))
    sys.exit("brains: the cloud index kept changing while it was written; nothing was lost, try again")


def mirror(cloud: dict, local: dict) -> dict:
    """brains.json as the snapshot of a canonical cloud index: its brains, plus this machine's --local-only ones."""
    shas = {b["policy_sha256"] for b in cloud.get("brains", [])}
    kept = [b for b in local.get("brains", []) if b.get("local_only") and b["policy_sha256"] not in shas]
    out = {k: v for k, v in local.items() if k != "brains"}
    out["brains"] = [dict(b) for b in cloud.get("brains", [])] + kept
    return out


# ---------------------------------------------------------------------------------------------- model snapshots
def _matches_exclude(rel: str, patterns: Sequence[str] | None) -> bool:
    return bool(patterns) and any(fnmatch.fnmatch(rel, pat) for pat in patterns)


def _check_allowed_creature(app_cfg: dict | None, repo_name: str, creature: str) -> str | None:
    """Enforce per-repo creature export rules (PoRobotTrain accepts unitree_r1_a5 only)."""
    if repo_name == "PoRobotTrain" and creature != "unitree_r1_a5":
        return f"PoRobotTrain only accepts unitree_r1_a5 (Unitree R1) models and behaviors; '{creature}' is not allowed"
    allowed = (app_cfg or {}).get("allowed_creatures")
    if isinstance(allowed, list) and allowed and "*" not in allowed and creature not in allowed:
        return f"{repo_name} only accepts {allowed}; '{creature}' is not allowed"
    return None


def _find_app_config(start: Path) -> dict | None:
    """Walk up from start looking for a target repo's unite.app.json."""
    cur = start if start.is_dir() else start.parent
    for directory in (cur, *cur.parents):
        cfg = directory / "unite.app.json"
        if cfg.is_file():
            try:
                data = json.loads(cfg.read_text(encoding="utf-8"))
                return data if isinstance(data, dict) else None
            except (OSError, ValueError):
                return None
    return None


def _parse_brain_version(name: str) -> int:
    m = re.search(r"_v(\d+)(?:_|$)", str(name or ""))
    return int(m.group(1)) if m else 1


def _model_version_info(folder: Path, skin_meta: dict | None = None) -> tuple[int, int]:
    """Return (model_version, skin_detail_level) for a UNITE creature folder.
    Base primitive model starts at v1 (skin Lv 0); each skin detail level bumps version (v1 -> v2 -> v3 ...),
    and an explicit creatures/<id>/model_version.json can bump it further when model files change."""
    skin_lv = int((skin_meta or {}).get("detail_level") or 0)
    stored_ver = 0
    vpath = folder / "model_version.json"
    if vpath.is_file():
        try:
            vdata = json.loads(vpath.read_text(encoding="utf-8"))
            stored_ver = int(vdata.get("version") or 0)
            skin_lv = max(skin_lv, int(vdata.get("skin_detail_level") or 0))
        except (OSError, ValueError, TypeError, json.JSONDecodeError):
            pass
    return max(1, stored_ver, 1 + skin_lv), skin_lv


def model_manifest(folder: Path, creature: str, exclude: Sequence[str] | None = None) -> dict:
    """Every file of a model folder with its sha256; model_sha256 hashes that list, so equal folders share one."""
    files = []
    for f in sorted(p for p in folder.rglob("*") if p.is_file() and "__pycache__" not in p.parts):
        rel = f.relative_to(folder).as_posix()
        if _matches_exclude(rel, exclude):
            continue
        files.append({"path": rel, "sha256": sha256(f), "bytes": f.stat().st_size})
    listing = "\n".join(f"{f['path']}\t{f['sha256']}" for f in files)
    contract_path = folder / "contract.json"
    contract = json.loads(contract_path.read_text(encoding="utf-8")) if contract_path.is_file() else {}
    hashes = contract.get("hashes") or {}
    skin_binding = None
    if any(f["path"] == "skin.glb" for f in files) and contract:
        binding, skin_errs = UE.inspect_skin_glb(folder, contract)
        if binding is not None and not skin_errs:
            skin_binding = binding
    model_ver, skin_lv = _model_version_info(folder, skin_binding)
    manifest: dict = {
        "creature": creature,
        "model_version": model_ver,
        "skin_detail_level": skin_lv,
        "model_sha256": hashlib.sha256(listing.encode("utf-8")).hexdigest(),
        "interface_sha256_16": (hashes.get("interface_sha256") or "")[:16],
        "morphology_sha256_16": (hashes.get("morphology_sha256") or "")[:16],
        "physics_sha256_16": (hashes.get("physics_sha256") or "")[:16],
        "files": files,
    }
    if skin_binding is not None:
        manifest["skin"] = skin_binding
    return manifest


def model_prefix(creature: str, model_sha: str) -> str:
    return f"{MODELS}/{creature}/{model_sha}"


def model_fits(manifest: dict, sidecar: dict) -> bool:
    """The model now in creatures/ is the one the brain was trained on (all three contract hashes agree)."""
    return all(
        manifest[f"{k}_sha256_16"] and manifest[f"{k}_sha256_16"] == (sidecar.get(f"{k}_sha256") or "")[:16]
        for k in ("interface", "morphology", "physics")
    )


def check_model_folder(folder: Path, ref: dict) -> list[str]:
    """What is wrong with a downloaded snapshot: every file against model.json, model.json against the index."""
    mpath = folder / "model.json"
    if not mpath.is_file():
        return ["model.json is missing"]
    manifest = json.loads(mpath.read_text(encoding="utf-8"))
    bad = []
    for f in manifest["files"]:
        p = folder / f["path"]
        if not p.is_file():
            bad.append(f"{f['path']} is missing")
        elif sha256(p) != f["sha256"]:
            bad.append(f"{f['path']} does not hash to model.json")
    listing = "\n".join(f"{f['path']}\t{f['sha256']}" for f in manifest["files"])
    if hashlib.sha256(listing.encode("utf-8")).hexdigest() != ref["sha256"]:
        bad.append("model.json does not hash to the index's model_sha256")
    return bad


def _cache_dir(prefix: str) -> Path:
    return LOCAL_CACHE.joinpath(*prefix.strip("/").split("/"))


def _is_local_only_env() -> bool:
    return os.environ.get("UNITE_LOCAL_STORE") == "1" or os.environ.get("UNITE_SANDBOX") == "1"


def publish_model(creature: str, sidecar: dict, *, local_only: bool = False) -> dict | None:
    """Store creatures/<creature>/ once per content hash; its index reference, or None when it does not fit."""
    folder = UNITE / "creatures" / creature
    manifest = model_manifest(folder, creature)
    if not model_fits(manifest, sidecar):
        print(f"  model not attached: creatures/{creature}/ is no longer the model this brain was trained on")
        return None
    prefix = model_prefix(creature, manifest["model_sha256"])
    # Always warm the local cache so same-PC restore/fetch needs no network round-trip.
    cache_snap = _cache_dir(prefix)
    if not (cache_snap / "model.json").is_file():
        if cache_snap.exists():
            shutil.rmtree(cache_snap)
        cache_snap.parent.mkdir(parents=True, exist_ok=True)
        shutil.copytree(folder, cache_snap, ignore=shutil.ignore_patterns("__pycache__"))
        (cache_snap / "model.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    if local_only:
        print(f"  cached model locally: {prefix}/ ({len(manifest['files'])} files)")
    else:
        stored = json.loads(
            az("blob", "list", "-c", CONTAINER, "--prefix", prefix + "/model.json", "--query", "[].name")
        )
        if stored:
            print(f"  model already stored: {prefix}/")
        else:
            az("blob", "upload-batch", "-d", CONTAINER, "-s", str(cache_snap), "--destination-path", prefix)
            print(f"  uploaded model {prefix}/ ({len(manifest['files'])} files)")
    return {
        "sha256": manifest["model_sha256"],
        "blob": f"{ACCOUNT}/{CONTAINER}/{prefix}/",
        "files": len(manifest["files"]),
    }


def download_model(b: dict, dest: Path) -> list[str]:
    """Download a brain's model snapshot into dest (replaced) and check it; the problems, empty when it is right."""
    ref = b["model"]
    prefix = ref["blob"].removeprefix(f"{ACCOUNT}/{CONTAINER}/").rstrip("/")
    cached = _cache_dir(prefix)
    if (cached / "model.json").is_file() and not check_model_folder(cached, ref):
        if dest.exists():
            shutil.rmtree(dest)
        dest.parent.mkdir(parents=True, exist_ok=True)
        shutil.copytree(cached, dest)
        return []
    with tempfile.TemporaryDirectory() as tmp:
        az("blob", "download-batch", "-s", CONTAINER, "-d", tmp, "--pattern", prefix + "/*")
        got = Path(tmp, *prefix.split("/"))
        bad = check_model_folder(got, ref)
        if bad:
            return bad
        if dest.exists():
            shutil.rmtree(dest)
        dest.parent.mkdir(parents=True, exist_ok=True)
        shutil.copytree(got, dest)
        if cached.exists():
            shutil.rmtree(cached)
        cached.parent.mkdir(parents=True, exist_ok=True)
        shutil.copytree(got, cached)
    return []


# ---------------------------------------------------------------------------------------------- commands
def cmd_list(a) -> int:
    ix = load_index()
    for b in ix["brains"]:
        port = ("portable" if b.get("portable") else b.get("scope") or "-") + ("" if b.get("ready", True) else "!")
        ckpt = "ckpt" if b.get("checkpoint") else "-"
        parent = (b.get("parent_sha256") or "")[:8] or "-"
        print(
            f"{b['policy_sha256'][:12]}  {b['status']:8} {port:9} {ckpt:5} "
            f"p:{parent:8} {b['creature']:16} {b['app']:14} {b['name']}"
        )
    print(f"{len(ix['brains'])} brains in {INDEX.name}")
    return 0


def resolve_parent_sha(ix: dict, parent_key: str) -> str:
    """Resolve a parent brain name or sha256 prefix from the index (or accept a full 64-hex sha256)."""
    k = parent_key.strip()
    hits = [b for b in ix["brains"] if b["name"] == k or b["policy_sha256"].startswith(k.lower())]
    if len(hits) == 1:
        return hits[0]["policy_sha256"]
    if len(k) == 64 and all(c in "0123456789abcdef" for c in k.lower()):
        return k.lower()
    sys.exit(f"brains: parent '{parent_key}' matches {len(hits)} brains in index (provide exact name or sha256)")


def cmd_lineage(a) -> int:
    ix = load_index()
    by_sha = {b["policy_sha256"]: b for b in ix["brains"]}
    cur = find(ix, a.key)
    chain = []
    seen = set()
    while cur is not None:
        sha = cur["policy_sha256"]
        if sha in seen:
            chain.append(f"(cycle at {sha[:12]})")
            break
        seen.add(sha)
        stage = cur.get("curriculum_stage") or "-"
        ckpt = "ckpt" if cur.get("checkpoint") else "no-ckpt"
        chain.append(f"{cur['name']} ({sha[:12]}, {cur['status']}, stage={stage}, {ckpt})")
        psha = cur.get("parent_sha256")
        if not psha:
            break
        cur = by_sha.get(psha)
        if cur is None:
            chain.append(f"(external parent {psha[:12]})")
    for depth, line in enumerate(reversed(chain)):
        prefix = "  " * depth + ("└─ " if depth else "")
        print(prefix + line)
    return 0


def cmd_publish(a) -> int:
    onnx = Path(a.policy).resolve()
    side = onnx.with_suffix(".json")
    if not onnx.is_file() or not side.is_file():
        print(f"brains: need {onnx.name} and its sidecar {side.name}", file=sys.stderr)
        return 2
    sc = json.loads(side.read_text(encoding="utf-8"))
    sha = sha256(onnx)
    if sc.get("policy_sha256") != sha:
        print(f"REFUSED: sidecar policy_sha256 {sc.get('policy_sha256')} != file {sha}", file=sys.stderr)
        return 1
    creature = sc["creature"]
    if contract_hashes(creature) is None:
        print(f"REFUSED: no UNITE contract for creature '{creature}' (R28)", file=sys.stderr)
        return 1
    ok, text = verify_sidecar(onnx, creature)
    if not ok and not a.legacy:
        print(f"REFUSED: the sidecar check failed (publish with --legacy only for a refused-by-design brain)\n{text}")
        return 1
    force_gate = bool(getattr(a, "sim2sim_gate", False))
    skip_gate = bool(getattr(a, "skip_sim2sim_gate", False)) or os.environ.get("UNITE_SKIP_SIM2SIM_GATE") == "1"
    if not a.legacy and not skip_gate and (force_gate or creature == "unitree_r1_a5"):
        g_ok, g_text = run_sim2sim_gate(onnx, creature, strict_missing_deps=force_gate)
        if not g_ok:
            print(f"REFUSED: standalone Sim2Sim CPU MuJoCo gate failed (pass --skip-sim2sim-gate to bypass)\n{g_text}")
            return 1
        if g_text:
            print(f"  {g_text}")
    files = [onnx, side]
    card = onnx.parent / sc["training_card"] if sc.get("training_card") else onnx.with_suffix(".training.json")
    if card.is_file():
        files.append(card)
        log = onnx.parent / "train_log.csv"  # the card's check (R39) reads the training log beside it
        if log.is_file():
            files.append(log)

    ckpt_path = Path(a.checkpoint).resolve() if a.checkpoint else None
    ckpt_sha = None
    if ckpt_path is not None:
        if not ckpt_path.is_file():
            print(f"brains: checkpoint not found: {ckpt_path}", file=sys.stderr)
            return 2
        ckpt_sha = sha256(ckpt_path)
        files.append(ckpt_path)

    ix = load_index()
    # --recertify (R46): the same ONNX, graded again (recheck_brains.py run / migrate). Its folder is its hash, so
    # the ONNX is already stored and never changes; only the sidecar, the card and the log are replaced, and the
    # index entry keeps its name, app, note and lineage.
    stored = next((b for b in ix["brains"] if b["policy_sha256"] == sha), None)
    recertify = bool(getattr(a, "recertify", False))
    if recertify and stored is None:
        print(f"REFUSED: --recertify needs a brain already in the index with policy_sha256 {sha[:12]}", file=sys.stderr)
        return 1
    if recertify:
        a.app = a.app or stored.get("app")
        a.name = a.name or stored.get("name")
        a.note = a.note or stored.get("note")
        a.curriculum_stage = a.curriculum_stage or stored.get("curriculum_stage")
    if not a.app:
        print("brains: publish needs --app (the repo that trained it)", file=sys.stderr)
        return 2
    parent_sha = resolve_parent_sha(ix, a.parent) if a.parent else None

    prefix = f"{creature}/{sha}"
    local_only = bool(getattr(a, "local_only", False) or _is_local_only_env())
    # Always warm the local cache so same-PC Step 6 fetch needs zero Azure round-trips.
    cache_dst = _cache_dir(prefix)
    cache_dst.mkdir(parents=True, exist_ok=True)
    for f in files:
        dst_f = cache_dst / f.name
        if not dst_f.is_file() or sha256(dst_f) != sha256(f):
            shutil.copy2(f, dst_f)

    if local_only:
        print(f"  cached locally ({len(files)} files): {cache_dst}")
    else:
        existing = set(json.loads(az("blob", "list", "-c", CONTAINER, "--prefix", prefix + "/", "--query", "[].name")))
        to_upload: list[tuple[Path, str, bool]] = []
        for f in files:
            name = f"{prefix}/{f.name}"
            replace = recertify and f.suffix != ".onnx" and f != ckpt_path
            if name in existing and not replace:
                print(f"  already stored: {name}")
                continue
            to_upload.append((f, name, replace))
        if to_upload:
            # Prime AAD token once before parallel uploads so threads share one token.
            _storage_token()

            def _upload_one(item: tuple[Path, str, bool]) -> str:
                f_path, b_name, rep = item
                az(
                    "blob",
                    "upload",
                    "-c",
                    CONTAINER,
                    "-n",
                    b_name,
                    "-f",
                    str(f_path),
                    "--overwrite",
                    "true" if rep else "false",
                )
                return f"  {'replaced' if b_name in existing else 'uploaded'} {b_name}"

            with concurrent.futures.ThreadPoolExecutor(max_workers=min(5, len(to_upload))) as pool:
                for msg in pool.map(_upload_one, to_upload):
                    print(msg)
    status = "legacy" if a.legacy else (sc.get("tier") or "dev")
    entry = {
        "name": a.name or sc.get("policy_name") or onnx.stem,
        "app": a.app,
        "creature": creature,
        "skill": sc.get("skill"),
        "status": status if status in STATUSES else "dev",
        "scope": sc.get("scope") or "portable",  # v4: where it may run; ready: it passes that scope's gate
        "ready": bool(sc.get("ready")) and not a.legacy,
        "portable": bool(sc.get("portable")) and not a.legacy,
        "robot_ready": bool(sc.get("robot_ready")) and not a.legacy,
        "policy_sha256": sha,
        "contract_version": int(sc.get("contract_version") or 1),  # R46: the major this brain is certified for
        "interface_sha256_16": sc["interface_sha256"][:16],
        "morphology_sha256_16": sc["morphology_sha256"][:16],
        "physics_sha256_16": sc["physics_sha256"][:16],
        "envelope_version": sc.get("envelope_version"),
        "blob": f"{ACCOUNT}/{CONTAINER}/{prefix}/",
        "files": [f.name for f in files],
        "published": dt.date.today().isoformat(),
    }
    if local_only:
        entry["local_only"] = True
    if ckpt_path is not None:
        entry["checkpoint"] = ckpt_path.name
        entry["checkpoint_sha256"] = ckpt_sha
    if parent_sha:
        entry["parent_sha256"] = parent_sha
    if recertify:
        for key in ("checkpoint", "checkpoint_sha256", "parent_sha256", "local_only"):
            if key not in entry and key in stored:
                entry[key] = stored[key]
        entry["files"] = list(stored.get("files") or []) + [
            f for f in entry["files"] if f not in (stored.get("files") or [])
        ]
        entry["recertified"] = dt.date.today().isoformat()
    if a.curriculum_stage:
        entry["curriculum_stage"] = a.curriculum_stage
    if a.note:
        entry["note"] = a.note
    if not a.no_model and (ref := publish_model(creature, sc, local_only=local_only)) is not None:
        entry["model"] = ref
    old = [b for b in ix["brains"] if b["policy_sha256"] == sha]
    if old:
        entry["published"] = old[0]["published"]
    ix["brains"] = [b for b in ix["brains"] if b["policy_sha256"] != sha] + [entry]
    if not local_only:
        cloud = update_cloud_index(lambda brains: [b for b in brains if b.get("policy_sha256") != sha] + [entry])
        if cloud.get("canonical"):
            ix = mirror(cloud, ix)
    save_index(ix)
    where = "local cache" if local_only else entry["blob"]
    print(f"PUBLISHED {entry['name']} ({entry['status']}, sha {sha[:12]}) -> {where}")
    return 0


def cmd_fetch(a) -> int:
    b = lookup(a.key)
    out_root = Path(a.out).resolve()
    out = out_root / b["name"]
    out.mkdir(parents=True, exist_ok=True)
    prefix = b["blob"].removeprefix(f"{ACCOUNT}/{CONTAINER}/")
    ckpt_name = b.get("checkpoint")
    onnx_name = next(f for f in b["files"] if f.endswith(".onnx"))
    sidecar_name = Path(onnx_name).with_suffix(".json").name
    app_cfg = _find_app_config(out_root)
    repo_name = next((d.name for d in (out_root, *out_root.parents) if (d / "unite.app.json").is_file()), out_root.name)
    if err := _check_allowed_creature(app_cfg, repo_name, b["creature"]):
        print(f"REFUSED: {err}", file=sys.stderr)
        return 1
    brain_excludes = [str(p) for p in ((app_cfg or {}).get("brain_deploy_exclude") or []) if p]
    want_files = [
        f
        for f in b["files"]
        if (a.with_checkpoint or (f != ckpt_name and not f.endswith(".pt")))
        and (f in (onnx_name, sidecar_name) or not _matches_exclude(f, brain_excludes))
    ]
    for f in b["files"]:
        if f not in want_files and _matches_exclude(f, brain_excludes):
            (out / f).unlink(missing_ok=True)
    cache_src = _cache_dir(prefix)
    used_cache = (
        all((cache_src / f).is_file() for f in want_files) and sha256(cache_src / onnx_name) == b["policy_sha256"]
    )
    if used_cache:
        for f in want_files:
            shutil.copy2(cache_src / f, out / f)
    else:
        cache_src.mkdir(parents=True, exist_ok=True)
        for f in want_files:
            az("blob", "download", "-c", CONTAINER, "-n", prefix + f, "-f", str(out / f), "--overwrite", "true")
            shutil.copy2(out / f, cache_src / f)
    onnx = out / onnx_name
    if sha256(onnx) != b["policy_sha256"]:
        print(f"REFUSED: downloaded {onnx.name} does not hash to {b['policy_sha256']}", file=sys.stderr)
        return 1
    if a.with_checkpoint and ckpt_name:
        ckpt_file = out / ckpt_name
        if b.get("checkpoint_sha256") and sha256(ckpt_file) != b["checkpoint_sha256"]:
            print(f"REFUSED: downloaded checkpoint {ckpt_name} hash mismatch", file=sys.stderr)
            return 1
    ok, text = verify_sidecar(onnx, b["creature"])
    if not ok and b["status"] != "legacy" and not getattr(a, "no_verify", False):
        print(f"REFUSED: the sidecar check failed\n{text}", file=sys.stderr)
        return 1
    src_note = "  [local cache]" if used_cache else ""
    print(
        f"FETCHED {b['name']} ({b['status']}) -> {onnx}{src_note}" + ("  [legacy: loaders refuse it]" if not ok else "")
    )
    if a.with_model:
        if not b.get("model"):
            print("  no model snapshot: this brain was published before models were stored with brains")
        elif bad := download_model(b, out / "model"):
            print("REFUSED: the model snapshot " + "; ".join(bad), file=sys.stderr)
            return 1
        else:
            print(f"  model {b['model']['sha256'][:12]} -> {out / 'model'}")
    return 0


def cmd_restore_model(a) -> int:
    """Put a brain's model back in creatures/<id>/ when that folder is gone (Delete model on Step 1, a fresh clone)."""
    b = lookup(a.key)
    dest = UNITE / "creatures" / b["creature"]
    if dest.exists():
        print(f"OK: creatures/{b['creature']}/ is here; nothing to restore")
        return 0
    if not b.get("model"):
        print(f"REFUSED: {b['name']} has no model snapshot in the store (published before 2026-12-08)", file=sys.stderr)
        return 1
    if bad := download_model(b, dest):
        print("REFUSED: the model snapshot " + "; ".join(bad), file=sys.stderr)
        return 1
    (dest / "model.json").unlink()  # the manifest belongs to the snapshot, not to creatures/
    print(f"RESTORED creatures/{b['creature']}/ from {b['model']['blob']}")
    return 0


# Files the app's runtime reads besides the model (R26): copied into <repo>/unite/data/ unless unite.app.json lists
# its own.
DEFAULT_UNITE_DATA = ("training-envelope.json", "postures.json")


def _git_head(folder: Path) -> tuple[str, bool]:
    try:
        head = subprocess.run(["git", "rev-parse", "HEAD"], cwd=folder, capture_output=True, text=True).stdout.strip()
        dirty = bool(
            subprocess.run(
                ["git", "status", "--porcelain", "--", "."], cwd=folder, capture_output=True, text=True
            ).stdout.strip()
        )
        return head, dirty
    except OSError:
        return "", False


def cmd_deploy_model(a) -> int:
    """Physically deploy a finished model into an app repo (R26/R27, owner 2026-12-08): the app runs from the copy, so
    later changes here never reach it until it is deployed again. Refuses unless every brain the repo holds for the
    creature was trained on exactly this model, envelope and postures."""
    creature, repo = a.creature, Path(a.repo).resolve()
    app_json = repo / "unite.app.json"
    if not app_json.is_file():
        print(f"REFUSED: {repo} has no unite.app.json: only a UNITE app receives a model (R52)", file=sys.stderr)
        return 1
    app = json.loads(app_json.read_text(encoding="utf-8"))
    if err := _check_allowed_creature(app, repo.name, creature):
        print(f"REFUSED: {err}", file=sys.stderr)
        return 1
    src = UNITE / "creatures" / creature
    if not (src / "contract.json").is_file():
        print(f"REFUSED: creatures/{creature}/contract.json is missing (restore-model first)", file=sys.stderr)
        return 2
    model_excludes = [str(p) for p in (app.get("model_deploy_exclude") or []) if p]
    if (src / "skin.glb").is_file() and not _matches_exclude("skin.glb", model_excludes):
        contract_data = json.loads((src / "contract.json").read_text(encoding="utf-8"))
        _, skin_errs = UE.inspect_skin_glb(src, contract_data)
        if skin_errs:
            print(
                "REFUSED: skin.glb is not ready for RL-driven animation:\n  " + "\n  ".join(skin_errs),
                file=sys.stderr,
            )
            return 1
    manifest = model_manifest(src, creature, exclude=model_excludes)
    data_names = list(app.get("unite_data") or DEFAULT_UNITE_DATA)
    env_json = json.loads((UNITE / "training-envelope.json").read_text(encoding="utf-8"))
    envelope16 = L.fingerprint(env_json)[:16]
    allowed_env16 = {envelope16}
    if env_json.get("envelope_version") in (5, 6):
        allowed_env16.update(sha[:16] for sha in T.COMPATIBLE_ENVELOPES.values())
    skills = P.load()["skills"]

    brains_dir = repo / (app.get("brains_dir") or "unite/brains")
    brains, bad = [], []
    for sc in sorted(brains_dir.glob("*/policy.json")) if brains_dir.is_dir() else []:
        side = json.loads(sc.read_text(encoding="utf-8"))
        if (side.get("creature") or side.get("trained_for")) != creature:
            continue
        name = sc.parent.name
        brains.append(name)
        if not model_fits(manifest, side):
            bad.append(f"{name}: trained on another model (interface/morphology/physics hash differs)")
        if side.get("envelope_sha256_16") and side["envelope_sha256_16"] not in allowed_env16:
            bad.append(f"{name}: trained under another training-envelope.json")
        if side.get("scope") == "posture" and (
            side.get("skill") not in skills or side.get("skill_sha256_16") != P.skill_sha256(side["skill"])[:16]
        ):
            bad.append(f"{name}: trained under another definition of the posture skill {side.get('skill')!r}")
    if not brains:
        print(
            f"REFUSED: {brains_dir} holds no brain for {creature}: deploy a finished brain first (Step 6)",
            file=sys.stderr,
        )
        return 1
    if bad:
        print("REFUSED: this is not the model those brains were trained on:\n  " + "\n  ".join(bad), file=sys.stderr)
        return 1

    lock = repo / "contracts.lock.json"
    if lock.is_file():
        lk = json.loads(lock.read_text(encoding="utf-8"))
        creatures = lk.get("creatures")
        if lk.get("creature"):
            entries = [lk]
        elif isinstance(creatures, dict):
            entries = list(creatures.values())
        else:
            entries = list(creatures or [])
        for e in entries:
            name = e.get("id") or e.get("creature") or e.get("name")
            h = e.get("hashes") or {}
            pinned = h.get("interface_sha256")
            if name == creature and pinned and pinned[:16] != manifest["interface_sha256_16"]:
                print(
                    f"REFUSED: {lock.name} pins another interface for {creature}: re-pin the app first", file=sys.stderr
                )
                return 1

    models_root = repo / "unite" / "models"
    dest = models_root / creature
    with tempfile.TemporaryDirectory(dir=repo) as tmp:
        stage = Path(tmp) / creature
        stage.mkdir(parents=True, exist_ok=True)
        for entry in manifest["files"]:
            dst_file = stage / entry["path"]
            dst_file.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src / entry["path"], dst_file)
        (stage / "model.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
        if bad := check_model_folder(stage, {"sha256": manifest["model_sha256"]}):
            print("REFUSED: the copy does not match its own manifest: " + "; ".join(bad), file=sys.stderr)
            return 1
        if dest.exists():
            shutil.rmtree(dest)
        models_root.mkdir(parents=True, exist_ok=True)
        shutil.move(str(stage), str(dest))

    data_dir = repo / "unite" / "data"
    data_dir.mkdir(parents=True, exist_ok=True)
    data = {}
    for n in data_names:
        f = UNITE / n
        if not f.is_file():
            print(f"REFUSED: UNITE data file {n} is missing", file=sys.stderr)
            return 2
        shutil.copy2(f, data_dir / n)
        data[n] = sha256(data_dir / n)

    head, dirty = _git_head(UNITE)
    record_path = repo / "unite" / "deployed.json"
    record = json.loads(record_path.read_text(encoding="utf-8")) if record_path.is_file() else {}
    record["_comment"] = (
        "Written by PoPunkouterSoftware unite/tools/brains.py deploy-model (UNITE R26/R27). This repo runs its "
        "UNITE models and brains from these committed copies only; changes in PoPunkouterSoftware reach it only when "
        "deployed again. Do not hand-edit."
    )
    model_entry = {
        "model_version": manifest["model_version"],
        "skin_detail_level": manifest["skin_detail_level"],
        "model_sha256": manifest["model_sha256"],
        "interface_sha256_16": manifest["interface_sha256_16"],
        "morphology_sha256_16": manifest["morphology_sha256_16"],
        "physics_sha256_16": manifest["physics_sha256_16"],
        "files": len(manifest["files"]),
        "brains": brains,
        "brain_versions": {bname: _parse_brain_version(bname) for bname in brains},
        "deployed_at": dt.datetime.now(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        "source_commit": head,
        "source_dirty": dirty,
    }
    if skin_meta := manifest.get("skin"):
        model_entry["skin_detail_level"] = skin_meta["detail_level"]
        model_entry["skin_bones"] = skin_meta["bone_count"]
    record.setdefault("models", {})[creature] = model_entry
    record["data"] = data
    record_path.write_text(json.dumps(record, indent=2) + "\n", encoding="utf-8")
    size = sum(f["bytes"] for f in manifest["files"]) / 1e6
    skin_note = ""
    if skin_meta := manifest.get("skin"):
        skin_note = (
            f"\n  skin.glb: Lv {skin_meta['detail_level']}, {skin_meta['bone_count']} bones "
            f"(1:1 MuJoCo rig + weights + morphology hash verified)"
        )
    print(
        f"DEPLOYED model {creature} v{manifest['model_version']} {manifest['model_sha256'][:12]} ({len(manifest['files'])} files, {size:.1f} MB) "
        f"-> {dest}\n  for {len(brains)} brain(s): {', '.join(brains)}{skin_note}"
        f"\n  data -> {data_dir}: {', '.join(data)}"
        + ("\n  note: PoPunkouterSoftware has uncommitted changes in unite" if dirty else "")
    )
    return 0


def cmd_remove(a) -> int:
    """Drop brains from the index and delete their blob folders (the container keeps deleted blobs for its 30-day
    retention). --superseded selects every brain whose interface no longer matches its creature's contract: after a
    major contract change (R46) those can never load again, so they are not kept as legacy evidence."""
    ix = load_index()
    if a.superseded:
        targets = []
        for b in ix["brains"]:
            h = contract_hashes(b["creature"])
            if h is None or b["interface_sha256_16"] != h["interface_sha256"][:16]:
                targets.append(b)
    else:
        targets = [lookup(k) for k in a.keys]
    if not targets:
        print("nothing to remove")
        return 0
    for b in targets:
        prefix = b["blob"].removeprefix(f"{ACCOUNT}/{CONTAINER}/")
        cached = _cache_dir(prefix)
        if cached.exists():
            shutil.rmtree(cached)
        skip_remote = a.keep_blobs or getattr(a, "local_only", False) or b.get("local_only")
        if not skip_remote:
            az("blob", "delete-batch", "-s", CONTAINER, "--pattern", prefix + "*")
        ix["brains"] = [x for x in ix["brains"] if x["policy_sha256"] != b["policy_sha256"]]
        blobs = "" if skip_remote else " + blobs " + prefix
        print(f"removed {b['app']}/{b['name']} ({b['policy_sha256'][:16]}){blobs}")
    if not (getattr(a, "local_only", False) or _is_local_only_env()):
        cloud = prune_cloud_index({b["policy_sha256"] for b in targets})
        if cloud is not None and cloud.get("canonical"):
            ix = mirror(cloud, ix)
    save_index(ix)
    return 0


def prune_cloud_index(shas: set[str]) -> dict | None:
    """Drop removed brains from the cloud index, so they do not come back at the next pull-cloud. The index as
    written, or None when there is no cloud index."""
    if _cloud_index() is None:
        return None
    cloud = update_cloud_index(lambda brains: [b for b in brains if b.get("policy_sha256") not in shas])
    print(f"  dropped {len(shas)} brain(s) from the cloud index too")
    return cloud


def cmd_pull_cloud(a) -> int:
    """Rewrites brains.json from the cloud index (adds and removes, once it is canonical; before push-cloud it only
    adds), and copies the cloud's run reports into the site's reports/runs folder, so git holds them. Idempotent."""
    cloud = _cloud_index()
    ix = load_index()
    have = {b["policy_sha256"]: b["name"] for b in ix["brains"]}
    if cloud is not None and cloud.get("canonical"):
        ix = mirror(cloud, ix)
    else:
        ix["brains"] += [
            b for b in (cloud or {}).get("brains", []) if b.get("policy_sha256") and b["policy_sha256"] not in have
        ]
    now = {b["policy_sha256"]: b["name"] for b in ix["brains"]}
    new = [n for s, n in now.items() if s not in have]
    gone = [n for s, n in have.items() if s not in now]
    if new or gone:
        save_index(ix)
    print(
        f"pull-cloud: {len(new)} new, {len(gone)} removed brain(s) from the cloud index"
        + "".join(f"\n  + {n}" for n in new)
        + "".join(f"\n  - {n}" for n in gone)
    )

    names = set(json.loads(az("blob", "list", "-c", CONTAINER, "--prefix", CLOUD_REPORTS + "/", "--query", "[].name")))
    if f"{CLOUD_REPORTS}/index.json" not in names:
        return 0
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp, "index.json")
        az(
            "blob",
            "download",
            "-c",
            CONTAINER,
            "-n",
            f"{CLOUD_REPORTS}/index.json",
            "-f",
            str(path),
            "--overwrite",
            "true",
        )
        reports = json.loads(path.read_text(encoding="utf-8")).get("reports", [])
    ix_path = SITE_RUNS / "index.json"
    site = json.loads(ix_path.read_text(encoding="utf-8")) if ix_path.is_file() else {"reports": []}
    known = {r["slug"] for r in site["reports"]}
    added = 0
    for r in reports:
        slug = str(r.get("slug") or "")
        page = f"{CLOUD_REPORTS}/{slug}.html"
        if slug in known or not slug.replace("-", "").isalnum() or page not in names:
            continue
        SITE_RUNS.mkdir(parents=True, exist_ok=True)
        target = SITE_RUNS / f"{slug}.html"
        az("blob", "download", "-c", CONTAINER, "-n", page, "-f", str(target), "--overwrite", "true")
        site["reports"].append(r)
        added += 1
    if added:
        site["reports"].sort(key=lambda r: (r["date"], r["slug"]), reverse=True)
        ix_path.write_text(json.dumps(site, indent=2) + "\n", encoding="utf-8")
    print(f"pull-cloud: {added} new run report(s)")
    return 0


def cmd_push_cloud(a) -> int:
    """Once (owner, 2026-12-10): copies every brain in brains.json that the cloud index lacks into it and marks it
    canonical, so the cloud index becomes the one index and brains.json its snapshot. Idempotent."""
    ix = load_index()
    mine = [b for b in ix["brains"] if not b.get("local_only")]

    def add_missing(brains: list[dict]) -> list[dict]:
        have = {b.get("policy_sha256") for b in brains}
        return brains + [dict(b) for b in mine if b["policy_sha256"] not in have]

    before = _cloud_index() or {"brains": []}
    cloud = update_cloud_index(add_missing, canonical=True)
    save_index(mirror(cloud, ix))
    added = len(cloud["brains"]) - len(before.get("brains", []))
    print(
        f"push-cloud: {added} brain(s) copied into the cloud index; it now holds {len(cloud['brains'])} and is the "
        "one index (brains.json is its snapshot)"
    )
    return 0


def cmd_pull_cloud_models(a) -> int:
    """Copy models created on the Azure site (stpobrains/creatures/<id>/) into unite/creatures/<id>/ and
    App_Data/global/unite_gallery/ so git holds them beside built-in models. Never overwrites existing local models."""
    import re

    id_re = re.compile(r"^[a-z][a-z0-9_]{1,31}$")
    names = json.loads(az("blob", "list", "-c", CREATURES_CONTAINER, "--query", "[].name"))
    by_model: dict[str, list[str]] = {}
    ready: set[str] = set()
    for name in names:
        parts = name.split("/", 2)
        if len(parts) < 2 or not id_re.match(parts[0]):
            continue
        cid = parts[0]
        if len(parts) == 2 and parts[1] == "unite.json":
            ready.add(cid)
        elif len(parts) == 3 and parts[1] in ("files", "gallery"):
            by_model.setdefault(cid, []).append(name)

    pulled = []
    for cid in sorted(ready):
        cdir = UNITE / "creatures" / cid
        if (cdir / "contract.json").is_file() and not getattr(a, "force", False):
            continue
        blobs = by_model.get(cid, [])
        if not any(b.endswith("/files/contract.json") for b in blobs):
            continue
        for bname in sorted(blobs):
            _, area, rel = bname.split("/", 2)
            if not rel or ".." in rel.split("/") or rel.startswith("/"):
                continue
            target = (cdir if area == "files" else SITE_GALLERY) / Path(*rel.split("/"))
            target.parent.mkdir(parents=True, exist_ok=True)
            az("blob", "download", "-c", CREATURES_CONTAINER, "-n", bname, "-f", str(target), "--overwrite", "true")
        pulled.append(cid)

    listing = "".join(f"\n  + {cid}" for cid in pulled)
    print(f"pull-cloud-models: {len(pulled)} new model(s) from {ACCOUNT}/{CREATURES_CONTAINER}{listing}")
    return 0


def cmd_check(a) -> int:
    ix, bad = load_index(), []
    seen = set()
    for b in ix["brains"]:
        tag = f"{b['app']}/{b['name']}"
        if b["policy_sha256"] in seen:
            bad.append(f"{tag}: duplicate policy_sha256")
        seen.add(b["policy_sha256"])
        if b["status"] not in STATUSES:
            bad.append(f"{tag}: unknown status {b['status']}")
        h = contract_hashes(b["creature"])
        if h is None:
            bad.append(f"{tag}: no contract for creature {b['creature']}")
            continue
        current = (
            b["interface_sha256_16"] == h["interface_sha256"][:16]
            and b["morphology_sha256_16"] == h["morphology_sha256"][:16]
            and b["physics_sha256_16"] == h["physics_sha256"][:16]
        )
        if not current and b["status"] != "legacy":
            bad.append(f"{tag}: trained against an older {b['creature']} contract; republish it with --legacy")
        if b["portable"] and b["status"] not in ("release", "robot"):
            bad.append(f"{tag}: portable but tier {b['status']} (R41)")
        if "scope" in b and (
            b["scope"] not in ("portable", "posture", "app")
            or b["portable"] != (b["scope"] == "portable" and b.get("ready") is True)
            or (b.get("robot_ready") and (not b.get("ready") or b["scope"] == "app"))
        ):
            bad.append(f"{tag}: scope {b['scope']!r}, ready {b.get('ready')!r}, portable and robot_ready disagree (v4)")
        if (m := b.get("model")) and m.get(
            "blob"
        ) != f"{ACCOUNT}/{CONTAINER}/{model_prefix(b['creature'], m.get('sha256', ''))}/":
            bad.append(f"{tag}: its model reference does not name _models/{b['creature']}/<model_sha256>/")
    if a.remote:
        with tempfile.TemporaryDirectory() as tmp:
            for b in ix["brains"]:
                prefix = b["blob"].removeprefix(f"{ACCOUNT}/{CONTAINER}/")
                names = set(json.loads(az("blob", "list", "-c", CONTAINER, "--prefix", prefix, "--query", "[].name")))
                missing = [f for f in b["files"] if prefix + f not in names]
                if missing:
                    bad.append(f"{b['app']}/{b['name']}: missing blobs {missing}")
                    continue
                if m := b.get("model"):
                    mjson = m["blob"].removeprefix(f"{ACCOUNT}/{CONTAINER}/") + "model.json"
                    if not json.loads(az("blob", "list", "-c", CONTAINER, "--prefix", mjson, "--query", "[].name")):
                        bad.append(f"{b['app']}/{b['name']}: its model snapshot is missing ({mjson})")
                onnx = next(f for f in b["files"] if f.endswith(".onnx"))
                dst = Path(tmp) / f"{b['policy_sha256']}.onnx"
                az("blob", "download", "-c", CONTAINER, "-n", prefix + onnx, "-f", str(dst))
                if sha256(dst) != b["policy_sha256"]:
                    bad.append(f"{b['app']}/{b['name']}: stored onnx hash differs from the index")
    for m in bad:
        print("FAIL", m)
    where = " and the blobs" if a.remote else ""
    print(f"{'OK' if not bad else 'FAILED'}: {len(ix['brains'])} brains, index vs contracts{where}")
    return 1 if bad else 0


def cmd_selftest() -> int:
    """Offline selftest for lineage resolution, checkpoint indexing, and the index checks (a temporary index, never
    brains.json)."""
    global INDEX
    h = contract_hashes("unitree_r1_a5")
    base = {
        "app": "UNITE",
        "creature": "unitree_r1_a5",
        "status": "release",
        "scope": "portable",
        "ready": True,
        "portable": True,
        "robot_ready": False,
        "interface_sha256_16": h["interface_sha256"][:16],
        "morphology_sha256_16": h["morphology_sha256"][:16],
        "physics_sha256_16": h["physics_sha256"][:16],
    }
    ix = {
        "brains": [
            {
                **base,
                "name": "base_stand",
                "policy_sha256": "a" * 64,
                "checkpoint": "latest.pt",
                "checkpoint_sha256": "c" * 64,
                "curriculum_stage": "full_earth",
            },
            {
                **base,
                "name": "box_footwork",
                "policy_sha256": "b" * 64,
                "parent_sha256": "a" * 64,
                "checkpoint": "latest.pt",
                "checkpoint_sha256": "d" * 64,
                "curriculum_stage": "finetune",
            },
            {
                **base,
                "name": "gantry_march",
                "policy_sha256": "e" * 64,
                "scope": "posture",
                "portable": False,
                "robot_ready": True,
            },
            {**base, "name": "dribble", "policy_sha256": "f" * 64, "scope": "app", "portable": False},
        ]
    }
    assert resolve_parent_sha(ix, "base_stand") == "a" * 64
    assert resolve_parent_sha(ix, "aaaa") == "a" * 64
    assert resolve_parent_sha(ix, "9" * 64) == "9" * 64
    with tempfile.TemporaryDirectory() as tmp:
        INDEX = Path(tmp) / "brains.json"
        INDEX.write_text(json.dumps(ix), encoding="utf-8")
        rc = cmd_check(argparse.Namespace(remote=False))
        if rc != 0:
            return rc
        # a posture brain claiming portable, and an app brain claiming robot_ready, are inconsistent
        ix["brains"][2]["portable"] = True
        ix["brains"][3]["robot_ready"] = True
        INDEX.write_text(json.dumps(ix), encoding="utf-8")
        if cmd_check(argparse.Namespace(remote=False)) == 0:
            print("selftest: an inconsistent scope/portable/robot_ready was not flagged")
            return 1
    print("BRAINS SELFTEST OK")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--selftest", action="store_true", help="run offline selftest")
    sub = ap.add_subparsers(dest="cmd")
    sub.add_parser("list")
    p = sub.add_parser("publish")
    p.add_argument("policy", help="the .onnx; its sidecar (.json) and training card sit beside it")
    p.add_argument("--app", help="the repo that trained it, e.g. PoBoxUnreal (required unless --recertify)")
    p.add_argument(
        "--recertify",
        action="store_true",
        help="the brain is already stored and was graded again (recheck_brains.py run / migrate): replace "
        "its sidecar, card and log in the store and refresh its index entry; the ONNX is not touched",
    )
    p.add_argument("--legacy", action="store_true", help="store a refused-by-design brain as evidence")
    p.add_argument(
        "--checkpoint", help="optional .pt training checkpoint (actor+critic+optimizer) for warm-start/fine-tuning"
    )
    p.add_argument("--parent", help="optional parent brain name or policy_sha256 for lineage tracking")
    p.add_argument(
        "--curriculum-stage", help="optional curriculum stage label (e.g. nominal, mild_dr, full_earth, finetune)"
    )
    p.add_argument("--note", help="one line for the index")
    p.add_argument("--name", help="index name when the sidecar's policy_name is generic (e.g. 'policy')")
    p.add_argument("--no-model", action="store_true", help="do not store the model snapshot with the brain")
    p.add_argument(
        "--local-only", action="store_true", help="store only in the local cache and index (no Azure upload)"
    )
    p.add_argument(
        "--sim2sim-gate",
        action="store_true",
        help="require standalone CPU MuJoCo + ORT Sim2Sim gate before publish (default on for unitree_r1_a5)",
    )
    p.add_argument(
        "--skip-sim2sim-gate",
        action="store_true",
        help="bypass standalone CPU MuJoCo Sim2Sim gate on publish",
    )
    p = sub.add_parser("fetch")
    p.add_argument("key", help="brain name or policy_sha256 prefix")
    p.add_argument("--out", required=True, help="download into <out>/<name>/")
    p.add_argument("--with-checkpoint", action="store_true", help="also download the .pt training checkpoint if stored")
    p.add_argument(
        "--with-model", action="store_true", help="also download its model snapshot into <out>/<name>/model/"
    )
    p.add_argument(
        "--no-verify",
        action="store_true",
        help="keep the files even when the sidecar check fails (a v3 brain, to run recheck_brains.py "
        "migrate on); the hash of the onnx is still checked",
    )
    p = sub.add_parser("restore-model")
    p.add_argument("key", help="brain name or policy_sha256 prefix whose model to put back in creatures/")
    p = sub.add_parser("deploy-model")
    p.add_argument("creature", help="creature id, e.g. unitree_r1_a5")
    p.add_argument("--repo", required=True, help="the app repo that holds the brains (Unreal app or PoRobotTrain)")
    p = sub.add_parser("lineage")
    p.add_argument("key", help="brain name or policy_sha256 prefix")
    p = sub.add_parser("remove")
    p.add_argument("keys", nargs="*", help="brain names or policy_sha256 prefixes")
    p.add_argument(
        "--superseded", action="store_true", help="every brain whose interface no longer matches its contract"
    )
    p.add_argument("--keep-blobs", action="store_true", help="only drop the index entries")
    p.add_argument("--local-only", action="store_true", help="remove index and local cache without calling Azure")
    sub.add_parser("pull-cloud")
    sub.add_parser("push-cloud")
    p = sub.add_parser("pull-cloud-models")
    p.add_argument("--force", action="store_true", help="overwrite existing local creature folders")
    p = sub.add_parser("check")
    p.add_argument("--remote", action="store_true", help="also confirm every blob exists and hashes right")
    a = ap.parse_args()
    if a.selftest:
        return cmd_selftest()
    if not a.cmd:
        ap.error(
            "a subcommand (list, publish, fetch, restore-model, deploy-model, lineage, check, remove) "
            "or --selftest is required"
        )
    return {
        "list": cmd_list,
        "publish": cmd_publish,
        "fetch": cmd_fetch,
        "lineage": cmd_lineage,
        "check": cmd_check,
        "remove": cmd_remove,
        "pull-cloud": cmd_pull_cloud,
        "push-cloud": cmd_push_cloud,
        "pull-cloud-models": cmd_pull_cloud_models,
        "restore-model": cmd_restore_model,
        "deploy-model": cmd_deploy_model,
    }[a.cmd](a)


if __name__ == "__main__":
    sys.exit(main())
