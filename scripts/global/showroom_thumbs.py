"""Small WebP copies of the showroom pictures, so the /global/showroom wall loads kilobytes, not megabytes.

The wall used to load every capture full-size from raw.githubusercontent.com (about 100 MB for the
whole wall, single GIFs of 5 MB) to draw 56x36 thumbnails and 16:9 heroes. This step reads the
crawl in fleet.json, makes one 320x180 hero (the newest capture of each repo) and one 112x72
thumbnail per capture (first frame of a GIF), and writes them to App_Data/global/showroom/ under
content-hashed names, served by /api/global/showroom/{name} with an immutable cache header. The
lightbox still opens the original on GitHub.

It also records, per capture, whether the file is on the repo's pushed branch and whether it is
stored in Git LFS, so the page leaves out captures GitHub does not have and asks for the one right
address (raw or LFS) instead of trying both.

Usage:  python scripts/global/showroom_thumbs.py     (build_global_data.py runs it after `fleet`)
Needs:  Pillow (pip install pillow)
"""

from __future__ import annotations

import hashlib
import io
import json
import subprocess
import sys
from pathlib import Path

import station_common as sc

try:
    from PIL import Image, ImageOps
except ImportError:  # pragma: no cover - reported, not fatal: the wall falls back to the originals
    Image = None
    ImageOps = None

OUT = sc.DATA / "showroom"
HERO = (320, 180)  # the 16:9 card hero
THUMB = (112, 72)  # the 56x36 strip thumbnail at 2x
VERSION = b"thumbs-v1"  # change when the sizes or encoding change, so every name (and cache) changes


def _git(repo: Path, *args: str) -> str | None:
    try:
        out = subprocess.run(["git", "-C", str(repo), *args], capture_output=True, text=True,
                             encoding="utf-8", errors="replace", timeout=60)
    except (OSError, subprocess.SubprocessError):
        return None
    return out.stdout if out.returncode == 0 else None


def _pushed_paths(repo: Path) -> set[str] | None:
    """Paths on the branch GitHub has (the upstream, else origin/HEAD); None when unknown."""
    for ref in ("@{upstream}", "origin/HEAD"):
        listing = _git(repo, "ls-tree", "-r", "--name-only", ref)
        if listing is not None:
            return {line.strip() for line in listing.splitlines() if line.strip()}
    return None


def _lfs_paths(repo: Path, paths: list[str]) -> set[str]:
    if not paths:
        return set()
    out = _git(repo, "check-attr", "filter", "--", *paths) or ""
    return {line.split(": filter: ")[0] for line in out.splitlines() if line.endswith(": filter: lfs")}


def _render(src: Path, size: tuple[int, int]) -> bytes:
    with Image.open(src) as im:
        im.seek(0)  # first frame of a GIF
        frame = im.convert("RGB")
    fitted = ImageOps.fit(frame, size, Image.Resampling.LANCZOS)
    buf = io.BytesIO()
    fitted.save(buf, "WEBP", quality=72, method=6)
    return buf.getvalue()


def _write(data_hash: str, kind: str, src: Path, size: tuple[int, int], keep: set[str]) -> str | None:
    name = f"{data_hash}-{kind}.webp"
    keep.add(name)
    target = OUT / name
    if target.exists():
        return name
    try:
        target.write_bytes(_render(src, size))
    except (OSError, ValueError, Image.DecompressionBombError) as exc:
        keep.discard(name)
        print(f"  skip {src.name}: {exc}")
        return None
    return name


def build(fleet_path: Path = sc.DATA / "fleet.json") -> int:
    if Image is None:
        print("showroom: Pillow is not installed (pip install pillow); the wall keeps loading originals")
        return 0
    fleet = json.loads(fleet_path.read_text(encoding="utf-8"))
    root = Path(fleet.get("root") or sc.WORKSPACE)
    if not root.is_dir():
        root = sc.WORKSPACE
    OUT.mkdir(parents=True, exist_ok=True)
    keep: set[str] = set()

    for name, repo in (fleet.get("repos") or {}).items():
        showcase = ((repo.get("media") or {}).get("showcase")) or []
        if not showcase:
            continue
        folder = root / name
        in_repo = {m["rel"]: m["rel"][len(name) + 1:] if m["rel"].startswith(name + "/") else m["rel"]
                   for m in showcase}
        pushed = _pushed_paths(folder)
        lfs = _lfs_paths(folder, list(in_repo.values()))
        for item in showcase:
            for key in ("thumb", "hero", "pushed", "lfs"):
                item.pop(key, None)
            if pushed is not None:
                item["pushed"] = in_repo[item["rel"]] in pushed
            item["lfs"] = in_repo[item["rel"]] in lfs
        # The card hero is the newest capture on GitHub; the page drops unpushed ones and orders by
        # mtime the same way (stable on ties).
        on_github = [m for m in showcase if m.get("pushed") is not False]
        newest = max(on_github, key=lambda m: m.get("mtime", 0)) if on_github else None
        for item in showcase:
            src = root / item["rel"]
            if item.get("pushed") is False or not src.is_file():
                continue
            data_hash = hashlib.sha256(VERSION + src.read_bytes()).hexdigest()[:16]
            if thumb := _write(data_hash, "t", src, THUMB, keep):
                item["thumb"] = thumb
            if item is newest and (hero := _write(data_hash, "h", src, HERO, keep)):
                item["hero"] = hero

    removed = 0
    for old in OUT.glob("*.webp"):
        if old.name not in keep:
            old.unlink()
            removed += 1
    fleet_path.write_text(json.dumps(fleet, indent=1), encoding="utf-8")
    total = sum(p.stat().st_size for p in OUT.glob("*.webp"))
    heroes = sum(p.stat().st_size for p in OUT.glob("*-h.webp"))
    print(f"showroom: {len(keep)} pictures, {total / 1024:.0f} KB "
          f"(heroes {heroes / 1024:.0f} KB, thumbs {(total - heroes) / 1024:.0f} KB), {removed} stale removed")
    return 0


if __name__ == "__main__":
    sys.exit(build())
