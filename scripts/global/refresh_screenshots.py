"""On-demand local portfolio screenshot refresher (PRD A2).

Reads `src/PoPunkouterSoftware.Client/wwwroot/data/apps.json`, builds a capture manifest for every
active app with a public `url`, and optionally captures fresh desktop PNG screenshots via Playwright
into a local staging directory for upload to Azure Blob Storage (`app-screenshots` container;
`AppScreenshotStore.cs` serves from Blob Storage, not local disk).

Usage:
    python scripts/global/refresh_screenshots.py --dry-run
    python scripts/global/refresh_screenshots.py --out .local/screenshots --only PoTraffic
"""

from __future__ import annotations

import argparse
import json
import re
from pathlib import Path
from typing import Any
from urllib.parse import urlparse

REPO = Path(__file__).resolve().parents[2]
DEFAULT_CATALOG = REPO / "src" / "PoPunkouterSoftware.Client" / "wwwroot" / "data" / "apps.json"
_SAFE_FILE_CHARS = re.compile(r"[^a-z0-9._-]+")


def _safe_filename(raw_stem: str) -> str:
    cleaned = _SAFE_FILE_CHARS.sub("_", raw_stem.lower()).strip("._")
    return f"{cleaned or 'app'}.png"


def load_capture_targets(catalog_path: Path = DEFAULT_CATALOG, only: list[str] | None = None) -> list[dict[str, str]]:
    """Return active apps in `apps.json` with an HTTP(S) live URL and sanitized host-based PNG filenames."""
    raw = json.loads(catalog_path.read_text(encoding="utf-8"))
    entries = raw.get("apps", raw) if isinstance(raw, dict) else raw
    only_set = {x.lower() for x in (only or [])}
    targets: list[dict[str, str]] = []
    for entry in entries:
        if not isinstance(entry, dict):
            continue
        if str(entry.get("status", "")).strip().lower() == "disabled":
            continue
        name = str(entry.get("name", "")).strip()
        url = str(entry.get("url", "")).strip()
        if not name or not url.startswith(("http://", "https://")):
            continue
        if only_set and name.lower() not in only_set:
            continue
        host = urlparse(url).hostname or name.lower()
        targets.append({"name": name, "url": url, "host": host, "file": _safe_filename(host)})
    return targets


def capture_targets(targets: list[dict[str, str]], out_dir: Path, dry_run: bool = False) -> dict[str, Any]:
    if dry_run:
        return {"ok": True, "mode": "dry-run", "count": len(targets), "targets": targets}
    if not targets:
        return {"ok": True, "mode": "captured", "results": []}

    try:
        from playwright.sync_api import sync_playwright
    except Exception as exc:
        return {
            "ok": False,
            "mode": "error",
            "error": f"Playwright Python package is not installed ({exc}). Run with --dry-run or install playwright.",
            "targets": targets,
        }

    root = out_dir.resolve()
    root.mkdir(parents=True, exist_ok=True)
    captured: list[dict[str, Any]] = []
    with sync_playwright() as p:
        browser = p.chromium.launch()
        try:
            page = browser.new_page(viewport={"width": 1280, "height": 800})
            for t in targets:
                dest = (root / Path(t["file"]).name).resolve()
                if not dest.is_relative_to(root):
                    captured.append({"name": t["name"], "file": t["file"], "ok": False, "error": "invalid filename"})
                    continue
                try:
                    page.goto(t["url"], wait_until="networkidle", timeout=25000)
                    page.screenshot(path=str(dest), full_page=False)
                    captured.append({"name": t["name"], "file": str(dest), "ok": True})
                except Exception as exc:
                    captured.append({"name": t["name"], "file": str(dest), "ok": False, "error": str(exc)})
        finally:
            browser.close()
    return {"ok": all(c["ok"] for c in captured), "mode": "captured", "results": captured}


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="On-demand local screenshot capture for PoPunkouterSoftware showcase.")
    ap.add_argument("--catalog", type=Path, default=DEFAULT_CATALOG)
    ap.add_argument("--out", type=Path, default=REPO / "scripts" / "global" / ".local" / "screenshots")
    ap.add_argument("--only", nargs="*", default=None)
    ap.add_argument("--dry-run", action="store_true")
    args = ap.parse_args(argv)
    targets = load_capture_targets(args.catalog, args.only)
    res = capture_targets(targets, args.out, dry_run=args.dry_run)
    print(json.dumps(res, indent=2))
    return 0 if res["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
