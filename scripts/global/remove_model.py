"""Delete a UNITE model (Step 1 · Delete model, owner 2026-12-08).

Removes all local traces of a model and its behaviors on this PC:

  unite/creatures/<id>/                                     the model (MJCF, contract, meshes)
  unite/creatures/INDEX.md                                  its row
  src/PoPunkouterSoftware.Api/App_Data/global/unite.json         its entry in "creatures"
  src/PoPunkouterSoftware.Api/App_Data/global/unite_gallery/     <id>.gif, <id>.mesh.gif, <id>.webp, <id>.mesh.webp,
                                                                  runtime/<id>.gen.js, <id>/ (brain GIFs) and gallery.json entry
  unite/cloud_runs/                                         run dirs for <id> (prefix or policy/speed/colab_status.json)
  unite/behaviour_runs/ & scripts/global/.local/unite_pipeline/  laptop run dirs and pipeline state for <id>
  unite/factory_seeds/                                      seed files/dirs starting with <id>_
  unite/.local/brains_cache/<id>/                           cached brain files
  scripts/gcp/runs/                                         staging dirs matching *_<id>_* or <id>_*
  unite/benchmarks/history.json                             benchmark rows where modelId == <id>
  unite/speed/runs.jsonl                                    speed log lines where creature == <id>
  scripts/global/unite_factory.json                         charter requests / per_character referencing <id>
  scripts/global/.local/unite_factory/{status,priorities,characters}.json & unite/.local/factory/status.json

Never the Unitree R1 (the physical robot twin). Published brains are managed separately by TrainingWiper
(brains.py remove) so sibling-app deployments stay protected. The JSON files are rewritten in the style they
were written in, so the diff is the removed entries only.

    python scripts/global/remove_model.py <id> [--repo <root>]

Prints one JSON line {"model", "removed", "problems"}; exit 0 when the model is gone, 2 when refused.
"""

from __future__ import annotations

import argparse
import json
import re
import shutil
import sys
from pathlib import Path

R1 = "unitree_r1_a5"
ID_RE = re.compile(r"^[a-z][a-z0-9_-]{0,63}$")  # BehaviourIds.IsValid in the site

CLOUD_RUN_PREFIXES = ("", "colab_", "factory_", "factory_colab_", "manual_colab_", "unite_")


def refusal(cid: str) -> str | None:
    """Why <cid> may not be deleted, or None."""
    if not ID_RE.match(cid or ""):
        return f"'{cid}' is not a model id."
    if cid == R1:
        return "The Unitree R1 is your physical robot twin: it cannot be deleted."
    return None


def _dump_like(original: str, obj) -> str:
    """json.dumps in the style <original> was written in (indent, ASCII escaping, final newline)."""
    parsed = json.loads(original)
    for indent in (2, 1, None):
        for ascii_only in (True, False):
            text = json.dumps(parsed, indent=indent, ensure_ascii=ascii_only)
            if original.rstrip("\n") == text:
                tail = "\n" if original.endswith("\n") else ""
                return json.dumps(obj, indent=indent, ensure_ascii=ascii_only) + tail
    return json.dumps(obj, indent=2, ensure_ascii=True) + "\n"


def drop_creature(text: str, cid: str) -> str | None:
    """<text> (a JSON object with a "creatures" list) without the creature <cid>; None when it is not listed."""
    data = json.loads(text)
    creatures = data.get("creatures") or []
    kept = [c for c in creatures if not (isinstance(c, dict) and c.get("id") == cid)]
    if len(kept) == len(creatures):
        return None
    data["creatures"] = kept
    return _dump_like(text, data)


def drop_index_row(text: str, cid: str) -> str | None:
    """INDEX.md without the table row of <cid>; None when it has none."""
    lines = text.splitlines(keepends=True)
    kept = [line for line in lines if not line.startswith(f"| [{cid}](")]
    return None if len(kept) == len(lines) else "".join(kept)


def _matches_run_name(name: str, cid: str, *, allow_inner: bool = False) -> bool:
    if name == cid or any(name.startswith(f"{pfx}{cid}_") for pfx in CLOUD_RUN_PREFIXES):
        return True
    return allow_inner and f"_{cid}_" in name


def _matches_behaviour_id(value: object, cid: str) -> bool:
    if not isinstance(value, str) or not value:
        return False
    return value == cid or value.startswith(f"{cid}_") or value.startswith(f"{cid}-")


def _matches_factory_id(value: object, cid: str) -> bool:
    if not isinstance(value, str) or not value:
        return False
    if ":" in value:
        _, rest = value.split(":", 1)
        return _matches_behaviour_id(rest, cid)
    return _matches_behaviour_id(value, cid)


def _dir_has_creature_json(directory: Path, cid: str, filenames: tuple[str, ...]) -> bool:
    candidates: list[Path] = [directory / name for name in filenames]
    try:
        for child in directory.iterdir():
            if child.is_dir():
                for name in filenames:
                    candidates.append(child / name)
    except OSError:
        pass

    for path in candidates:
        if not path.is_file():
            continue
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            continue
        if isinstance(data, dict) and data.get("creature") == cid:
            return True
    return False


def drop_benchmark_history(text: str, cid: str) -> str | None:
    """Remove entries in unite/benchmarks/history.json whose modelId == cid."""
    data = json.loads(text)
    if not isinstance(data, list):
        return None
    kept = [
        item
        for item in data
        if not (isinstance(item, dict) and (item.get("modelId") == cid or item.get("model_id") == cid))
    ]
    if len(kept) == len(data):
        return None
    return _dump_like(text, kept)


def drop_speed_jsonl(text: str, cid: str) -> str | None:
    """Remove lines in unite/speed/runs.jsonl where parsed JSON has creature == cid."""
    lines = text.splitlines(keepends=True)
    kept: list[str] = []
    changed = False
    for line in lines:
        stripped = line.strip()
        if not stripped:
            kept.append(line)
            continue
        try:
            obj = json.loads(stripped)
        except json.JSONDecodeError:
            kept.append(line)
            continue
        if isinstance(obj, dict) and obj.get("creature") == cid:
            changed = True
            continue
        kept.append(line)
    return "".join(kept) if changed else None


def drop_factory_charter(text: str, cid: str) -> str | None:
    """Remove requests / per_character entries referencing <cid> in scripts/global/unite_factory.json."""
    data = json.loads(text)
    if not isinstance(data, dict):
        return None
    changed = False

    requests = data.get("requests")
    if isinstance(requests, list):
        kept_reqs = [
            req
            for req in requests
            if not (isinstance(req, dict) and (req.get("character") == cid or req.get("id") == cid))
        ]
        if len(kept_reqs) != len(requests):
            data["requests"] = kept_reqs
            changed = True

    chars = data.get("characters")
    if isinstance(chars, dict):
        per_char = chars.get("per_character")
        if isinstance(per_char, dict) and cid in per_char:
            del per_char[cid]
            changed = True

    return _dump_like(text, data) if changed else None


def _entry_references_model(entry: object, cid: str) -> bool:
    if not isinstance(entry, dict):
        return False
    if entry.get("creature") == cid or entry.get("modelId") == cid or entry.get("model_id") == cid:
        return True
    if _matches_behaviour_id(entry.get("behaviour"), cid):
        return True
    if _matches_factory_id(entry.get("id"), cid):
        return True
    run_id = entry.get("run_id") or entry.get("runId")
    if isinstance(run_id, str) and _matches_run_name(run_id, cid, allow_inner=True):
        return True
    return False


def drop_factory_status(text: str, cid: str) -> str | None:
    """Filter out now/training/queue/results/recent/lanes/requests referencing <cid> from status.json."""
    data = json.loads(text)
    if not isinstance(data, dict):
        return None
    changed = False

    if "now" in data:
        now_val = data["now"]
        if isinstance(now_val, dict) and _entry_references_model(now_val, cid):
            data["now"] = None
            changed = True
        elif isinstance(now_val, list):
            kept_now = [item for item in now_val if not _entry_references_model(item, cid)]
            if len(kept_now) != len(now_val):
                data["now"] = kept_now
                changed = True

    for key in ("training", "queue", "results", "recent"):
        items = data.get(key)
        if isinstance(items, list):
            kept = [item for item in items if not _entry_references_model(item, cid)]
            if len(kept) != len(items):
                data[key] = kept
                changed = True

    factory = data.get("factory")
    if isinstance(factory, dict):
        lanes = factory.get("lanes")
        if isinstance(lanes, list):
            for lane in lanes:
                if isinstance(lane, dict) and lane.get("creature") == cid:
                    lane["creature"] = None
                    lane["skill"] = None
                    lane["busy_until"] = None
                    lane["manual"] = False
                    changed = True
        if changed and factory.get("mode") == "training" and not (data.get("training") or []):
            factory["mode"] = "idle"
            factory["note"] = "Idle after model deletion"

    requests = data.get("requests")
    if isinstance(requests, list):
        kept_reqs = []
        for req in requests:
            if isinstance(req, dict) and req.get("character") == cid:
                changed = True
                continue
            if isinstance(req, dict) and isinstance(req.get("characters"), list) and cid in req["characters"]:
                req["characters"] = [c for c in req["characters"] if c != cid]
                changed = True
            kept_reqs.append(req)
        data["requests"] = kept_reqs

    return _dump_like(text, data) if changed else None


def drop_factory_priorities(text: str, cid: str) -> str | None:
    """Remove priority order entries and labels referencing <cid> from priorities.json."""
    data = json.loads(text)
    if not isinstance(data, dict):
        return None
    changed = False

    order = data.get("order")
    if isinstance(order, list):
        kept = [item for item in order if not _matches_factory_id(item, cid)]
        if len(kept) != len(order):
            data["order"] = kept
            changed = True

    labels = data.get("labels")
    if isinstance(labels, dict):
        drop_keys = [
            k
            for k, v in labels.items()
            if _matches_factory_id(k, cid)
            or (isinstance(v, str) and v.lower().startswith(f"{cid.lower()}:"))
        ]
        for k in drop_keys:
            del labels[k]
            changed = True

    return _dump_like(text, data) if changed else None


def drop_factory_characters(text: str, cid: str) -> str | None:
    """Remove <cid> from characters.json."""
    data = json.loads(text)
    if not isinstance(data, dict):
        return None
    chars = data.get("characters")
    if isinstance(chars, dict) and cid in chars:
        del chars[cid]
        return _dump_like(text, data)
    return None


def remove(repo: Path, cid: str) -> dict:
    """Deletes model <cid> and all local traces under <repo>; the caller checked refusal() first."""
    removed: list[str] = []
    problems: list[str] = []

    def rel(p: Path) -> str:
        return p.relative_to(repo).as_posix()

    def delete(p: Path) -> None:
        try:
            if p.is_dir():
                shutil.rmtree(p)
            elif p.exists():
                p.unlink()
            else:
                return
            removed.append(rel(p))
        except OSError as ex:
            problems.append(f"{rel(p)} could not be deleted ({ex.strerror or ex}).")

    def rewrite(p: Path, edit) -> None:
        if not p.is_file():
            return
        try:
            text = p.read_text(encoding="utf-8")
            new = edit(text, cid)
            if new is not None:
                p.write_text(new, encoding="utf-8", newline="\n")
                removed.append(f"{rel(p)} (entry)")
        except (OSError, json.JSONDecodeError) as ex:
            problems.append(f"{rel(p)} could not be updated ({ex}).")

    unite = repo / "unite"
    creatures = unite / "creatures"
    gallery = repo / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global" / "unite_gallery"

    delete(creatures / cid)
    rewrite(creatures / "INDEX.md", drop_index_row)
    for p in (
        gallery / f"{cid}.gif",
        gallery / f"{cid}.mesh.gif",
        gallery / f"{cid}.webp",
        gallery / f"{cid}.mesh.webp",
        gallery / "runtime" / f"{cid}.gen.js",
        gallery / cid,
    ):
        delete(p)
    rewrite(gallery / "gallery.json", drop_creature)
    rewrite(gallery.parent / "unite.json", drop_creature)

    cloud_runs = unite / "cloud_runs"
    if cloud_runs.is_dir():
        for child in sorted(cloud_runs.iterdir()):
            if not child.is_dir():
                continue
            if _matches_run_name(child.name, cid) or _dir_has_creature_json(
                child, cid, ("policy.json", "speed.json", "colab_status.json")
            ):
                delete(child)

    pipeline_dir = repo / "scripts" / "global" / ".local" / "unite_pipeline"
    deleted_beh_runs: set[str] = set()
    behaviour_runs = unite / "behaviour_runs"
    if behaviour_runs.is_dir():
        for child in sorted(behaviour_runs.iterdir()):
            if not child.is_dir():
                continue
            if (
                child.name == cid
                or child.name.startswith(f"{cid}_")
                or _dir_has_creature_json(child, cid, ("policy.json", "speed.json"))
            ):
                deleted_beh_runs.add(child.name)
                delete(child)
    if pipeline_dir.is_dir():
        for child in sorted(pipeline_dir.iterdir()):
            if not child.is_dir():
                continue
            if child.name in deleted_beh_runs or child.name == cid or child.name.startswith(f"{cid}_"):
                delete(child)

    factory_seeds = unite / "factory_seeds"
    if factory_seeds.is_dir():
        for child in sorted(factory_seeds.iterdir()):
            if child.name.startswith(f"{cid}_"):
                delete(child)

    delete(unite / ".local" / "brains_cache" / cid)

    gcp_runs = repo / "scripts" / "gcp" / "runs"
    if gcp_runs.is_dir():
        for child in sorted(gcp_runs.iterdir()):
            if not child.is_dir():
                continue
            if _matches_run_name(child.name, cid, allow_inner=True) or _dir_has_creature_json(
                child, cid, ("policy.json", "speed.json")
            ):
                delete(child)

    rewrite(unite / "benchmarks" / "history.json", drop_benchmark_history)
    rewrite(unite / "speed" / "runs.jsonl", drop_speed_jsonl)
    rewrite(repo / "scripts" / "global" / "unite_factory.json", drop_factory_charter)
    rewrite(repo / "scripts" / "global" / ".local" / "unite_factory" / "status.json", drop_factory_status)
    rewrite(unite / ".local" / "factory" / "status.json", drop_factory_status)
    rewrite(repo / "scripts" / "global" / ".local" / "unite_factory" / "priorities.json", drop_factory_priorities)
    rewrite(repo / "scripts" / "global" / ".local" / "unite_factory" / "characters.json", drop_factory_characters)

    return {"model": cid, "removed": removed, "problems": problems}


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("id")
    ap.add_argument("--repo", type=Path, default=Path(__file__).resolve().parents[2])
    a = ap.parse_args(argv)
    if (why := refusal(a.id)) is not None:
        print(json.dumps({"model": a.id, "removed": [], "problems": [why]}))
        return 2
    print(json.dumps(remove(a.repo.resolve(), a.id)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
