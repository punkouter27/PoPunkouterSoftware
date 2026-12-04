"""List the behaviours requested on Step 2 that still need code (skills/README.md, owner 2026-12-03).

Reads the running dev site (pwsh ./scripts/run-dev.ps1; localhost skips sign-in) and prints, for every behaviour
whose skill is not in skills/catalog.json, what Claude Code needs to write its reward plug-in.

    python docs/unite/tools/behaviour_requests.py [--url http://localhost:8000]
"""

from __future__ import annotations

import argparse
import json
import sys
import urllib.request
from pathlib import Path

UNITE = Path(__file__).resolve().parent.parent


def body_type(creature: str) -> str:
    p = UNITE / "creatures" / creature / "contract.json"
    return json.loads(p.read_text(encoding="utf-8")).get("kind", "?") if p.is_file() else "?"


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--url", default="http://localhost:8000", help="the dev site (run-dev.ps1's port)")
    a = ap.parse_args()
    with urllib.request.urlopen(f"{a.url.rstrip('/')}/api/global/behaviours", timeout=30) as r:  # noqa: S310 (localhost)
        data = json.load(r)
    known = {s["id"] for s in json.loads((UNITE / "skills" / "catalog.json").read_text(encoding="utf-8"))["skills"]}
    todo = [b for b in data["behaviours"] if b.get("needsCode") or b["skill"] not in known]
    if not todo:
        print("No behaviour needs code.")
        return 0
    for b in todo:
        creature = b.get("creature") or "unitree_r1_a5"
        print(f"- {b['id']}  model={creature} ({body_type(creature)})  skill={b['skill']}  status={b['status']}")
        print(f"  title: {b['title']}")
        print(f"  wants: {b.get('requirements') or b.get('description') or '(no description)'}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
