"""Build the two RL reports Step 6 (/global/brains, views report and history) shows: the RL
comparison & triage overview and RL progress over time.

They are GLOBAL's own generators (scripts/global/rl_reports, vendored unchanged apart from
paths), so the hand-written analysis — what to train next, portability matrix, character
passports, skill library, starter recipes, per-repo deep dives — comes across intact. This
script runs them and makes the output safe to serve from the site:

  * screenshots and GIFs  -> raw.githubusercontent.com (every Po repo is public)
  * links to repo files   -> github.com/<owner>/<repo>/blob/<branch>/<path>, new tab
  * links between reports -> /global/brains?view=..., and the Unite home / standards pages, top window
  * anything else relative (snapshot files, local folders) -> plain text
  * colours -> the site's palette as CSS variables: light by default, dark under
    prefers-color-scheme (the generators were written for a fixed dark slab), and no
    emoji in headings

Output: App_Data/global/reports/rl-overview.html and rl-progress.html, served (sign-in only,
in a sandboxed frame) by /api/global/reports/{name}.

  python scripts/global/build_rl_reports.py
"""

from __future__ import annotations

import datetime as dt
import html
import json
import re
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE / "rl_reports"))

import station_common as sc  # noqa: E402

REPORTS = sc.OUT / "reports"

TOP_LINKS = {
    "../../index.html": "/global",
    "rl_progress_over_time.html": "/global/brains?view=history",
    "rl_training_overview.html": "/global/brains?view=report",
    "../standards/README.md": "/global/standards",
}


def _github_map() -> dict[str, tuple[str, str]]:
    """repo -> (owner/name, branch) from the fleet crawl's git remotes."""
    fleet = sc.load_json(sc.OUT / "fleet.json", {"repos": {}})
    out = {}
    for name, repo in fleet.get("repos", {}).items():
        git = repo.get("git") or {}
        match = re.search(r"github\.com[:/]([^/]+/[^/.]+?)(?:\.git)?$", git.get("remote") or "")
        if match:
            out[name] = (match.group(1), git.get("branch") or "master")
    return out


def rewrite(page: str, github: dict[str, tuple[str, str]]) -> tuple[str, int]:
    """Point every relative link at GitHub or the site; returns (html, links that became plain text)."""
    dropped = 0

    def repo_url(rel: str, raw: bool) -> str | None:
        repo, _, path = rel.partition("/")
        if repo not in github or not path:
            return None
        slug, branch = github[repo]
        if raw:
            return f"https://raw.githubusercontent.com/{slug}/{branch}/{path}"
        return f"https://github.com/{slug}/blob/{branch}/{path}"

    def src(match: re.Match) -> str:
        url = repo_url(html.unescape(match.group(2)), raw=True)
        return f'{match.group(1)}="{html.escape(url) if url else ""}"'

    page = re.sub(r'(src)="\.\./\.\./\.\./([^"]+)"', src, page)

    def anchor(match: re.Match) -> str:
        nonlocal dropped
        attrs, target = match.group(1), html.unescape(match.group(2))
        if target in TOP_LINKS:
            return f'<a{attrs}href="{TOP_LINKS[target]}" target="_top"'
        if target.startswith("../../../"):
            url = repo_url(target[len("../../../"):], raw=False)
            if url:
                return f'<a{attrs}href="{html.escape(url)}" target="_blank" rel="noopener noreferrer"'
        if target.startswith(("#", "http://", "https://", "mailto:")):
            extra = ' target="_blank" rel="noopener noreferrer"' if target.startswith("http") else ""
            return f'<a{attrs}href="{html.escape(target)}"{extra}'
        dropped += 1
        return f"<a{attrs}"

    page = re.sub(r'<a(\s[^>]*?)href="([^"]*)"', anchor, page)
    return page, dropped


# The site's palette (wwwroot/css/po-tokens.css), light by default and dark under
# prefers-color-scheme, under the names the generators use. Text colours keep 4.5:1 on
# --bg, --panel and --panel2 in both schemes.
THEME_CSS = """
  :root {
    color-scheme: light dark;
    --bg: #ffffff; --panel: #f6f7fb; --panel2: #eef0f6; --deep: #e9ecf3; --border: #dcdfe8;
    --text: #141826; --muted: #555c70;
    --gold: #8a5300; --cyan: #1a59b3; --green: #136f36; --purple: #4f46e5; --red: #b3232a; --orange: #9a4400;
  }
  @media (prefers-color-scheme: dark) {
    :root {
      --bg: #171a23; --panel: #1f2330; --panel2: #262b3a; --deep: #0f1117; --border: #2c3142;
      --text: #e8eaf2; --muted: #a1a8bd;
      --gold: #f0b84f; --cyan: #79a8ff; --green: #5fd08c; --purple: #a29dff; --red: #ff7b7b; --orange: #fb923c;
    }
  }
"""

# Every colour the vendored generators hard-code, mapped onto the palette above.
_HEX = {
    "var(--bg)": ["#0a0f17"],
    "var(--panel)": ["#111926", "#121a27", "#101723", "#0e1624"],
    "var(--panel2)": ["#151f2e", "#162132", "#172233", "#182232", "#1a283d", "#1c2a40", "#1e293b", "#223044",
                      "#263449", "#17332a"],
    "var(--deep)": ["#070b11"],
    "var(--border)": ["#243247", "#334155"],
    "var(--muted)": ["#475569", "#52637a", "#64748b", "#93a4bc", "#b7c7de"],
    "var(--text)": ["#cbd5e1", "#e6edf7", "#dbeafe", "#ffffff", "#fff"],
    "var(--gold)": ["#f5c242", "#fde047", "#eab308"],
    "var(--cyan)": ["#60c6ff", "#38bdf8", "#7dd3fc"],
    "var(--green)": ["#4ade80", "#22c55e", "#86efac"],
    "var(--purple)": ["#c084fc"],
    "var(--red)": ["#f87171", "#ef4444", "#fca5a5"],
    "var(--orange)": ["#f97316", "#fb923c", "#fdba74"],
}
_HEX_TO_VAR = {h: v for v, hexes in _HEX.items() for h in hexes}
_RGB = {
    (245, 194, 66): "gold", (234, 179, 8): "gold",
    (96, 198, 255): "cyan", (56, 189, 248): "cyan",
    (74, 222, 128): "green", (34, 197, 94): "green",
    (192, 132, 252): "purple",
    (248, 113, 113): "red", (239, 68, 68): "red",
    (249, 115, 22): "orange",
    (255, 255, 255): "text", (147, 164, 188): "muted", (10, 15, 23): "bg",
}
_EMOJI = re.compile("[\U0001F000-\U0001FAFF\u2600-\u27BF\u2B00-\u2BFF\uFE0F\u200D]+\\s*")


def theme(page: str) -> str:
    """Swap the generators' fixed dark palette for the site's light/dark one; no emoji in headings."""
    page = re.sub(r":root\s*\{[^}]*\}", "", page, count=1)

    def hex_colour(match: re.Match) -> str:
        return _HEX_TO_VAR.get(match.group(0).lower(), match.group(0))

    page = re.sub(r"#[0-9a-fA-F]{6}\b|#fff\b", hex_colour, page)

    def rgba(match: re.Match) -> str:
        r, g, b = (int(x) for x in match.group(1, 2, 3))
        name = _RGB.get((r, g, b))
        if name is None:
            return match.group(0)
        alpha = float(match.group(4))
        return f"color-mix(in srgb, var(--{name}) {alpha * 100:g}%, transparent)"

    page = re.sub(r"rgba\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*([0-9.]+)\s*\)", rgba, page)

    def heading(match: re.Match) -> str:
        return _EMOJI.sub("", match.group(0))

    page = re.sub(r"<h([1-6])\b[^>]*>.*?</h\1>", heading, page, flags=re.S)
    return page.replace("<style>", "<style>" + THEME_CSS, 1)


def build_overview() -> str:
    import build_rl_dashboard as dashboard

    return dashboard.build_html()


def build_progress() -> str:
    import record_and_build_history as history

    facts = sc.load_json(sc.OUT / "rl_facts.json", {})
    onnx_records, _ = history.scan_onnx_timeline()
    bench = history.load_benchmark_histories()
    entries = [json.loads(line) for line in history.TIMELINE_PATH.read_text(encoding="utf-8").splitlines()
               if line.strip()] if history.TIMELINE_PATH.exists() else []
    if not entries:
        raise SystemExit("no RL snapshot yet: run build_global_data.py --only rl first")
    snaps = sorted(history.SNAP_DIR.glob("*.json")) if history.SNAP_DIR.is_dir() else []
    snap = sc.load_json(snaps[-1], None) if snaps else None
    if not snap:
        # The full snapshots are not committed: rebuild the newest one from the committed timeline
        # entry and facts, so the report can be regenerated on any clone.
        last = entries[-1]
        snap = history.summarize(facts, onnx_records, dt.datetime.now(), last["timestamp"], last["snapshot_file"])
    snap.setdefault("facts", facts)
    return history.build_history_html(snap, entries, onnx_records, bench)


def main() -> int:
    REPORTS.mkdir(parents=True, exist_ok=True)
    github = _github_map()
    for name, build in (("rl-overview", build_overview), ("rl-progress", build_progress)):
        page, dropped = rewrite(build(), github)
        page = theme(page)
        out = REPORTS / f"{name}.html"
        out.write_text(page, encoding="utf-8", newline="\n")
        images = len(re.findall(r'src="https://raw\.githubusercontent\.com/', page))
        print(f"  wrote {out.relative_to(sc.REPO)} ({out.stat().st_size // 1024} KB, {images} images from GitHub, "
              f"{dropped} local-only links made plain text)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
