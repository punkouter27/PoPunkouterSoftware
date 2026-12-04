"""On-demand local portfolio screenshot refresher (PRD A2).

Reads `src/PoPunkouterSoftware.Client/wwwroot/data/apps.json`, builds a capture manifest for every
app with a public `url`, and optionally captures fresh desktop PNG/WebP screenshots via Playwright
(without spending GitHub Actions or Azure F1 quota).

Usage:
    python scripts/global/refresh_screenshots.py --dry-run
    python scripts/global/refresh_screenshots.py --out App_Data/screenshots --only PoTraffic
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
from typing import Any
from urllib.parse import urlparse

REPO = Path(__file__).resolve().parents[2]
DEFAULT_CATALOG = REPO / "src" / "PoPunkouterSoftware.Client" / "wwwroot" / "data" / "apps.json"


def load_capture_targets(catalog_path: Path = DEFAULT_CATALOG, only: list[str] | None = None) -> list[dict[str, str]]:
    """Return apps in `apps.json` that have an HTTP(S) live URL, with canonical host-based filenames."""
    raw = json.loads(catalog_path.read_text(encoding="utf-8"))
    entries = raw.get("apps", raw) if isinstance(raw, dict) else raw
    only_set = {x.lower() for x in (only or [])}
    targets: list[dict[str, str]] = []
    for entry in entries:
        if not isinstance(entry, dict):
            continue
        name = str(entry.get("name", "")).strip()
        url = str(entry.get("url", "")).strip()
        if not name or not url.startswith(("http://", "https://")):
            continue
        if only_set and name.lower() not in only_set:
            continue
        host = urlparse(url).hostname or name.lower()
        targets.append({"name": name, "url": url, "host": host, "file": f"{host}.png"})
    return targets


def capture_targets(targets: list[dict[str, str]], out_dir: Path, dry_run: bool = False) -> dict[str, Any]:
    if dry_run:
        return {"ok": True, "mode": "dry-run", "count": len(targets), "targets": targets}

    try:
        from playwright.sync_api import sync_playwright
    except Exception as exc:
        return {
            "ok": False,
            "mode": "error",
            "error": f"Playwright Python package is not installed ({exc}). Run with --dry-run or install playwright.",
            "targets": targets,
        }

    out_dir.mkdir(parents=True, exist_ok=True)
    captured: list[dict[str, Any]] = []
    with sync_playwright() as p:
        browser = p.chromium.launch()
        page = browser.new_page(viewport={"width": 1280, "height": 800})
        for t in targets:
            dest = out_dir / t["file"]
            try:
                page.goto(t["url"], wait_until="networkidle", timeout=25000)
                page.screenshot(path=str(dest), full_page=False)
                captured.append({"name": t["name"], "file": str(dest), "ok": True})
            except Exception as exc:
                captured.append({"name": t["name"], "file": str(dest), "ok": False, "error": str(exc)})
        browser.close()
    return {"ok": all(c["ok"] for c in captured), "mode": "captured", "results": captured}


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="On-demand local screenshot capture for PoPunkouterSoftware showcase.")
    ap.add_argument("--catalog", type=Path, default=DEFAULT_CATALOG)
    ap.add_argument("--out", type=Path, default=REPO / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "screenshots")
    ap.add_argument("--only", nargs="*", default=None)
    ap.add_argument("--dry-run", action="store_true")
    args = ap.parse_args(argv)
    targets = load_capture_targets(args.catalog, args.only)
    res = capture_targets(targets, args.out, dry_run=args.dry_run)
    print(json.dumps(res, indent=2))
    return 0 if res["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
