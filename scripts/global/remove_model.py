"""Delete a UNITE model (Step 1 · Delete model, owner 2026-12-08).

Removes everything that makes a model show on Step 1, on this PC (the files are in the repo; commit the removal):

  unite/creatures/<id>/                                     the model (MJCF, contract, meshes)
  unite/creatures/INDEX.md                                  its row
  src/PoPunkouterSoftware.Api/App_Data/global/unite.json         its entry in "creatures"
  src/PoPunkouterSoftware.Api/App_Data/global/unite_gallery/     <id>.gif, <id>.mesh.gif, runtime/<id>.gen.js,
                                                                  <id>/ (brain GIFs) and its entry in gallery.json

Never the Unitree R1 (the physical robot twin). Published brains stay: the brain store (stpobrains) and
unite/brains.json are what other apps load. The JSON files are rewritten in the style they were written in, so
the diff is the removed entry only; the next `build_global_data.py --only unite` regenerates them the same way.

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


def remove(repo: Path, cid: str) -> dict:
    """Deletes model <cid> under <repo>; the caller checked refusal() first."""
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
        text = p.read_text(encoding="utf-8")
        new = edit(text, cid)
        if new is not None:
            p.write_text(new, encoding="utf-8", newline="\n")
            removed.append(f"{rel(p)} (entry)")

    creatures = repo / "unite" / "creatures"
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
