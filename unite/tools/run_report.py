# /// script
# requires-python = "==3.12.*"
# dependencies = []
# ///
"""A plain-language before/after report for one training run (R45), for any app that writes a UNITE training card.

    python tools/run_report.py <new>.training.json [--before <old>.training.json] [--out report.html]

Reads the card (R39), the sidecar beside it (<name>.json), the training log it names, and, for the before side,
an older card of the same creature and skill. Writes one self-contained HTML page (inline CSS and SVG, no scripts,
no network) that a non-technical reader can follow:

  * the verdict: does this brain meet the UNITE framework (train once, use in every app without retraining)?
  * what happened in training, in plain words, with the learning curve;
  * before vs after on each of the 10 test conditions, one sentence each;
  * the six UNITE checks, ticked or not;
  * the technical numbers, folded away.

With no --out, the page goes to the PoPunkouterSoftware site (src/PoPunkouterSoftware.Api/App_Data/global/reports/
runs/<slug>.html) and runs/index.json gets an entry, so /global/rl?view=runs lists it after the next deploy.
Python standard library only.
"""

from __future__ import annotations

import argparse
import csv
import datetime as dt
import html
import json
import re
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_training as T  # noqa: E402

UNITE = Path(__file__).resolve().parent.parent
SITE_RUNS = UNITE.parent / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global" / "reports" / "runs"
CONTROL_DT = 0.02  # every UNITE policy runs at 50 Hz (contract), so one env step = 0.02 s of one robot's life

# The 10 test conditions (training-envelope.json eval.corners), in words a non-specialist can picture.
CORNERS = {
    "nominal": ("Flat floor, healthy robot", "the easy case everything else is compared with"),
    "friction_lo": ("Slippery floor", "like polished tile or a wet floor (friction 0.3)"),
    "friction_hi": ("Grippy floor", "like a rubber mat (friction 1.5)"),
    "payload_hi": ("Carrying extra weight", "3 kg strapped to its back"),
    "motor_weak": ("Tired motors", "every motor at 80% of its strength"),
    "latency_max": ("Slow reactions", "every command arrives 25 ms late"),
    "push": ("Being shoved", "random pushes of up to 0.8 m/s"),
    "slope": ("Standing on a ramp", "an 8 degree slope"),
    "rough": ("Bumpy ground", "bumps up to 3 cm high"),
    "sensor_noise": ("Fuzzy senses", "noisy joint and balance sensors, plus a drifting gyro"),
}
SKILLS = {
    "stand": "stand still and keep its balance",
    "footwork": "step around on command, like a boxer moving its feet",
    "walk": "walk in the direction it is told",
    "walk_slow": "walk slowly in the direction it is told, and stop when told",
}


def load(p: Path) -> dict:
    return json.loads(p.read_text(encoding="utf-8"))


def sidecar_for(card_path: Path) -> dict:
    p = card_path.with_name(card_path.name.replace(".training.json", ".json"))
    return load(p) if p.is_file() else {}


def read_log(card_path: Path, card: dict) -> list[dict]:
    p = card_path.parent / (card.get("logs", {}).get("file") or "train_log.csv")
    if not p.is_file():
        return []
    rows = []
    with p.open(encoding="utf-8") as f:
        for r in csv.DictReader(f):
            try:
                rows.append({k: float(v) for k, v in r.items() if v not in ("", None)})
            except ValueError:
                continue
    return rows


def contract_hashes(creature: str) -> dict:
    p = UNITE / "creatures" / creature / "contract.json"
    return load(p)["hashes"] if p.is_file() else {}


def published(sha: str | None) -> bool:
    p = UNITE / "brains.json"
    return bool(sha) and p.is_file() and any(b["policy_sha256"] == sha for b in load(p)["brains"])


def gpu_name(hardware: str) -> str:
    """'<host> <device> (<versions>)' -> '<device>': the PC's hostname never goes on a page."""
    head = hardware.split(" (")[0].split(" ", 1)
    return head[1] if len(head) == 2 else "the training computer"


def esc(x) -> str:
    return html.escape(str(x))


def per_min(v: float) -> str:
    if v == 0:
        return "never"
    if v < 1:
        return f"about once every {1 / v:.0f} minutes" if v > 0.05 else "almost never"
    return f"{v:.1f} times a minute"


def corner_sentence(key: str, after: dict, before: dict | None, passmark: dict) -> str:
    a = after["falls_per_min"]
    lim = passmark["falls_per_min_max"]
    s = f"Now it falls {per_min(a)}"
    if before is not None:
        b = before["falls_per_min"]
        if abs(a - b) <= max(0.05, 0.05 * b):  # within 5%: about the same
            s = f"About the same: it still falls {per_min(a)}"
        elif a < b:
            s = f"Better: it used to fall {per_min(b)}; now {per_min(a)}"
        else:
            s = f"Worse: it used to fall {per_min(b)}; now {per_min(a)}"
    s += "." if a <= lim else f". The goal is at most {lim:g} a minute."
    extra = []
    if after.get("peak_torque_frac", 0) > passmark["peak_torque_frac_max"]:
        extra.append(f"it strains its motors to {after['peak_torque_frac'] * 100:.0f}% (limit 90%)")
    if after.get("joint_limit_hits_per_min", 0) > passmark["joint_limit_hits_per_min_max"]:
        extra.append("it bends some joints all the way to their end stops")
    if after.get("lin_vel_err_mps", 0) > passmark["lin_vel_err_mps_max"]:
        extra.append(f"it drifts off its commanded speed by {after['lin_vel_err_mps']:.2f} m/s")
    if extra:
        s += " Also, " + "; ".join(extra) + "."
    return s


def curve_svg(rows: list[dict], curriculum_min: float | None) -> str:
    pts = [(r["wall_s"] / 60.0, r["mean_ep_len_s"]) for r in rows if "wall_s" in r and "mean_ep_len_s" in r]
    if len(pts) < 2:
        return "<p class='muted'>No training log was found beside the card, so there is no curve.</p>"
    # smooth a little so the line reads as a trend, not noise
    k = max(1, len(pts) // 60)
    sm = []
    for i in range(len(pts)):
        win = pts[max(0, i - k) : i + k + 1]
        sm.append((pts[i][0], sum(p[1] for p in win) / len(win)))
    W, H, L, B, T, R = 720, 260, 48, 34, 14, 12
    x1 = max(p[0] for p in sm) or 1.0
    y1 = max(1.0, max(p[1] for p in sm) * 1.1)

    def X(x):
        return L + (W - L - R) * x / x1

    def Y(y):
        return T + (H - T - B) * (1 - y / y1)

    path = " ".join(f"{'M' if i == 0 else 'L'}{X(x):.1f},{Y(y):.1f}" for i, (x, y) in enumerate(sm))
    yt = [y1 * i / 4 for i in range(5)]
    xt = [x1 * i / 4 for i in range(5)]
    g = [f"<line x1='{L}' x2='{W - R}' y1='{Y(v):.1f}' y2='{Y(v):.1f}' class='grid'/>" for v in yt]
    g += [f"<text x='{L - 6}' y='{Y(v) + 4:.1f}' class='tick' text-anchor='end'>{v:.0f}s</text>" for v in yt]
    g += [f"<text x='{X(v):.1f}' y='{H - 12}' class='tick' text-anchor='middle'>{v:.0f} min</text>" for v in xt]
    if curriculum_min and curriculum_min < x1:
        cx = X(curriculum_min)
        g.append(f"<line x1='{cx:.1f}' x2='{cx:.1f}' y1='{T}' y2='{H - B}' class='mark'/>")
        g.append(f"<text x='{cx + 5:.1f}' y='{T + 12}' class='tick'>all hard conditions on</text>")
    return (
        f"<svg viewBox='0 0 {W} {H}' role='img' aria-label='How long the robot stayed up in practice, over the run'>"
        + "".join(g)
        + f"<path d='{path}' class='line'/></svg>"
    )


def build(card_path: Path, before_path: Path | None) -> tuple[str, dict]:
    card = load(card_path)
    sc = sidecar_for(card_path)
    before = load(before_path) if before_path else None
    envl = load(UNITE / "training-envelope.json")
    rows = read_log(card_path, card)
    creature = card["creature"]
    profile_corners, passmark, _, _ = T.eval_profile(envl, creature)
    skill = card.get("skill", {}).get("name", "?")
    app = card.get("skill", {}).get("app") or sc.get("app") or "?"
    name = sc.get("policy_name") or card_path.name.replace(".training.json", "")
    if name in ("policy", "model", "latest"):  # unite_train exports every brain as "policy": name it by its run folder
        name = card_path.parent.name
    tr = card.get("trainer", {})
    hp = tr.get("hyperparameters", {})
    cur = hp.get("curriculum") or None
    cur_min = float(cur["minutes"]) if isinstance(cur, dict) and cur.get("minutes") is not None else None
    steps = int(tr.get("env_steps", 0))
    wall_min = tr.get("wall_s", 0) / 60.0
    practice_h = steps * CONTROL_DT / 3600.0
    corners = card.get("eval", {}).get("corners", {})
    bcorners = (before or {}).get("eval", {}).get("corners", {})
    bname = before_path.name.replace(".training.json", "") if before_path else None
    passed = [k for k, v in corners.items() if v.get("pass")]
    posture = sc.get("posture") or (card.get("posture") or {}).get("name")
    is_posture = bool(posture and posture != "standing")
    n_corners = len(corners) if is_posture and corners else len(profile_corners)
    req_passed = (
        passed
        if is_posture
        else [k for k in profile_corners if corners.get(k, {}).get("pass")]
    )
    opt_corners = [] if is_posture else [k for k in corners if k not in profile_corners]
    opt_passed = [k for k in opt_corners if corners.get(k, {}).get("pass")]
    opt_note = f" (+{len(opt_passed)}/{len(opt_corners)} optional)" if opt_corners else ""
    scope = sc.get("scope") or ("posture" if is_posture else "portable")
    portable = bool(sc.get("ready"))  # v4: the brain passes the gate of its scope
    h = contract_hashes(creature)

    checks = [
        (
            "The robot model comes from UNITE",
            bool(h) and card.get("morphology_sha256") == h.get("morphology_sha256"),
            f"{creature}, the shared model every app loads",
        ),
        (
            "The brain speaks the shared language",
            bool(h) and card.get("interface_sha256") == h.get("interface_sha256"),
            "131 numbers in, 28 out, in the same order in every app",
        ),
        ("It carries its proof", bool(sc) and bool(card), "a sidecar and a training card describe exactly what it is"),
        (
            f"It passed all {n_corners} required test conditions",
            len(req_passed) == n_corners and card.get("tier") in ("release", "robot"),
            f"{len(req_passed)} of {n_corners} required{opt_note} passed; tier {card.get('tier')}",
        ),
        ("It is in the shared brain store", published(sc.get("policy_sha256")), "where other apps fetch it by hash"),
        (
            f"Its runner can load it ({posture} posture)"
            if is_posture
            else "Its app can load it as it is"
            if scope == "app"
            else "Other apps can load it as it is",
            portable,
            f"they check scope 'posture' and posture '{posture}' and refuse anything else"
            if is_posture
            else "they check scope 'app' and its own app, and refuse anything else"
            if scope == "app"
            else "they check scope 'portable' and refuse anything else",
        ),
    ]
    unite_ok = all(c[1] for c in checks)

    skill_words = SKILLS.get(skill, f"do '{skill}'")
    if unite_ok:
        verdict = (
            f"Meets UNITE ({posture} posture): ready for {posture} runners, no retraining."
            if is_posture
            else "Meets the UNITE framework: ready for every app, no retraining."
        )
        verdict_detail = "It passed every test condition and is in the shared brain store."
    elif portable:
        verdict = "Passes every test condition, but not shared yet."
        verdict_detail = "Publish it to the brain store (tools/brains.py publish) and it meets the UNITE framework."
    else:
        worst = sorted(corners.items(), key=lambda kv: -kv[1]["falls_per_min"])[:2]
        names = " and ".join(CORNERS.get(k, (k, ""))[0].lower() for k, _ in worst)
        verdict = "Not UNITE-ready yet: only this app can use it."
        verdict_detail = (
            f"It passed {len(passed)} of {n_corners} test conditions. It struggles most with {names}. "
            "Another app would have to retrain it, so it does not meet the UNITE framework yet."
        )

    story = [
        f"The goal was to teach the {creature} robot to {skill_words}. A brain is a small neural network: "
        "it reads the robot's senses 50 times a second and decides how to move every joint.",
        f"In {wall_min:.0f} minutes on {esc(gpu_name(tr.get('hardware', '')))}, "
        f"{tr.get('num_envs', 0):,} copies of the robot practised at the same time, in a physics simulator. "
        f"Together they lived through {steps / 1e6:.1f} million moments, about {practice_h:,.0f} hours of practice "
        "for a single robot.",
        "Each copy got points for staying upright and steady, and lost points for falling, jerking or straining its "
        "motors. After every round the brain was nudged towards whatever earned more points.",
    ]
    if cur_min is not None:
        story.append(
            f"It started on easy ground with a healthy robot. Over the first {cur_min:g} minutes the "
            "conditions got harder until every copy faced the full mix: slippery and grippy floors, ramps, bumps, "
            "shoves, extra weight, tired motors, slow reactions and fuzzy senses."
        )
    elif cur == "staged":
        story.append(
            "It used a staged curriculum, starting on nominal conditions before ramping up to the full real-Earth mix."
        )
    else:
        story.append(
            "From the start every copy faced the full mix of conditions: slippery and grippy floors, ramps, bumps, "
            "shoves, extra weight, tired motors, slow reactions and fuzzy senses."
        )
    story.append(
        "Then the finished brain was tested, without any practice randomness, "
        f"on each of the {n_corners} conditions below. "
        + (
            "The goal for every posture condition: zero terminations, within speed, torque and tracking caps."
            if is_posture
            else "The goal for every condition: at most one fall a minute."
        )
    )

    rows_html = []
    for key, (title, what) in CORNERS.items():
        a = corners.get(key)
        if a is None:
            continue
        b = bcorners.get(key)
        ok = a.get("pass")
        bcell = f"{b['falls_per_min']:.1f}" if b else "&ndash;"
        rows_html.append(
            f"<tr><td><strong>{esc(title)}</strong><br><span class='muted'>{esc(what)}</span></td>"
            f"<td class='num'>{bcell}</td><td class='num'>{a['falls_per_min']:.1f}</td>"
            f"<td><span class='pill {'ok' if ok else 'no'}'>{'pass' if ok else 'not yet'}</span></td>"
            f"<td>{esc(corner_sentence(key, a, b, passmark))}</td></tr>"
        )

    checks_html = "".join(
        f"<li class='{'ok' if c[1] else 'no'}'><span class='tick'>{'&#10003;' if c[1] else '&#10007;'}</span>"
        f"<div><strong>{esc(c[0])}</strong><br><span class='muted'>{esc(c[2])}</span></div></li>"
        for c in checks
    )

    tech = {
        "brain": name,
        "policy_sha256": sc.get("policy_sha256"),
        "app": app,
        "creature": creature,
        "skill": skill,
        "tier": card.get("tier"),
        "portable": portable,
        "env_steps": steps,
        "wall_s": tr.get("wall_s"),
        "num_envs": tr.get("num_envs"),
        "hyperparameters": hp,
        "hardware": gpu_name(tr.get("hardware", "")),
        "envelope_version": card.get("envelope_version"),
        "before": bname,
    }
    title = f"{app}: {skill} on {creature}"
    when = dt.date.today().isoformat()
    before_note = (
        f"Compared with the earlier brain <code>{esc(bname)}</code>."
        if bname
        else "There is no earlier brain to compare with, so only the new results are shown."
    )
    page = TEMPLATE.format(
        title=esc(title),
        name=esc(name),
        when=when,
        verdict=esc(verdict),
        verdict_detail=esc(verdict_detail),
        vclass="ok" if unite_ok else ("mid" if portable else "no"),
        story="".join(f"<p>{s}</p>" for s in story),
        curve=curve_svg(rows, cur_min),
        before_note=before_note,
        rows="".join(rows_html),
        checks=checks_html,
        tech=esc(json.dumps(tech, indent=2)),
    )
    entry = {
        "slug": re.sub(r"[^a-z0-9-]+", "-", f"{app}-{name}".lower()).strip("-"),
        "title": title,
        "brain": name,
        "app": app,
        "creature": creature,
        "skill": skill,
        "date": when,
        "unite": unite_ok,
        "portable": portable,
        "passed": len(passed),
        "conditions": len(CORNERS),
        "verdict": verdict,
        "before": bname,
    }
    return page, entry


TEMPLATE = """<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Training report</title>
<style>
:root {{ --bg:#f7f8fa; --panel:#fff; --text:#1b2330; --muted:#5d6b7e; --line:#dde3ea; --accent:#2f6fde;
  --ok:#1f8a4c; --okbg:#e3f4ea; --no:#b3401f; --nobg:#fbe9e3; --mid:#946200; --midbg:#fbf1d9; }}
@media (prefers-color-scheme: dark) {{ :root {{ --bg:#0f141b; --panel:#171e27; --text:#e5ebf2; --muted:#9aa8ba;
  --line:#2a3542; --accent:#6ea2ff; --ok:#5fd38d; --okbg:#173326; --no:#ff8b6b; --nobg:#3a1f17; --mid:#f0c14b;
  --midbg:#3a2f12; }} }}
* {{ box-sizing:border-box; }}
body {{ margin:0; background:var(--bg); color:var(--text); font:15px/1.6 "Segoe UI",system-ui,sans-serif; }}
.wrap {{ max-width:980px; margin:0 auto; padding:24px 16px 64px; }}
h1 {{ font-size:24px; margin:0 0 4px; }} h2 {{ font-size:18px; margin:32px 0 10px; }}
.muted {{ color:var(--muted); font-size:13.5px; }}
.card {{ background:var(--panel); border:1px solid var(--line); border-radius:10px; padding:16px 18px; }}
.verdict {{ border-left:6px solid var(--line); margin-top:18px; }}
.verdict.ok {{ border-left-color:var(--ok); background:var(--okbg); }}
.verdict.no {{ border-left-color:var(--no); background:var(--nobg); }}
.verdict.mid {{ border-left-color:var(--mid); background:var(--midbg); }}
.verdict strong {{ font-size:17px; }}
.unite {{ font-size:14px; }}
svg {{ width:100%; height:auto; }} .line {{ fill:none; stroke:var(--accent); stroke-width:2.5; }}
.grid {{ stroke:var(--line); }} .tick {{ fill:var(--muted); font-size:11px; }}
.mark {{ stroke:var(--mid); stroke-dasharray:4 4; }}
.tablewrap {{ overflow-x:auto; }}
table {{ width:100%; border-collapse:collapse; min-width:640px; }}
th, td {{ text-align:left; vertical-align:top; padding:9px 8px; border-bottom:1px solid var(--line); }}
th {{ font-size:12.5px; color:var(--muted); font-weight:600; }}
td.num {{ text-align:right; font-variant-numeric:tabular-nums; white-space:nowrap; }}
.pill {{ display:inline-block; padding:1px 9px; border-radius:999px; font-size:12px; font-weight:600; }}
.pill.ok {{ color:var(--ok); background:var(--okbg); }} .pill.no {{ color:var(--no); background:var(--nobg); }}
ul.checks {{ list-style:none; padding:0; margin:0; display:grid; gap:10px; }}
ul.checks li {{ display:flex; gap:10px; align-items:flex-start; }}
ul.checks .tick {{ font-size:18px; width:22px; flex:none; }}
ul.checks li.ok .tick {{ color:var(--ok); }} ul.checks li.no .tick {{ color:var(--no); }}
pre {{ white-space:pre-wrap; word-break:break-word; font-size:12px; }}
code {{ font-size:13px; }}
</style></head><body><div class="wrap">
<p class="muted">Training report &middot; {when}</p>
<h1>{title}</h1>
<p class="muted">Brain <code>{name}</code></p>

<div class="card verdict {vclass}"><strong>{verdict}</strong><br>{verdict_detail}</div>

<h2>What UNITE means</h2>
<div class="card unite">Every Po app shares the same robot models and the same brain format. <strong>The UNITE framework
means training a model and its brain once, so both can be used in every app without retraining.</strong> A brain counts
only when it passes all 10 test conditions below and is in the shared brain store; then any app can load it as it is.
All training follows it.</div>

<h2>What happened in training</h2>
<div class="card">{story}
<p class="muted">How long a practising robot stayed up before falling or its round ended (longer is better):</p>
{curve}</div>

<h2>Before and after, on the 10 test conditions</h2>
<p class="muted">{before_note} Numbers are falls per minute; the goal is at most 1.</p>
<div class="card tablewrap"><table>
<thead><tr><th>Condition</th><th class="num">Before</th><th class="num">After</th><th>Result</th>
<th>In plain words</th></tr></thead>
<tbody>{rows}</tbody></table></div>

<h2>The six UNITE checks</h2>
<div class="card"><ul class="checks">{checks}</ul></div>

<h2>Technical details</h2>
<details class="card"><summary>Show the numbers</summary><pre>{tech}</pre></details>
</div></body></html>
"""


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("card", help="the new brain's <name>.training.json (its sidecar and log beside it)")
    ap.add_argument("--before", help="an earlier card of the same creature and skill, for the comparison")
    ap.add_argument("--out", help="write here instead of the site's reports/runs folder")
    a = ap.parse_args()
    card = Path(a.card).resolve()
    if not card.is_file():
        print(f"run_report: no card at {card}", file=sys.stderr)
        return 2
    page, entry = build(card, Path(a.before).resolve() if a.before else None)
    if a.out:
        Path(a.out).write_text(page, encoding="utf-8")
        print(f"wrote {a.out}")
        return 0
    SITE_RUNS.mkdir(parents=True, exist_ok=True)
    (SITE_RUNS / f"{entry['slug']}.html").write_text(page, encoding="utf-8")
    ix_path = SITE_RUNS / "index.json"
    fresh = {"_comment": "Written by unite/tools/run_report.py (R45).", "reports": []}
    ix = load(ix_path) if ix_path.is_file() else fresh
    ix["reports"] = [r for r in ix["reports"] if r["slug"] != entry["slug"]] + [entry]
    ix["reports"].sort(key=lambda r: (r["date"], r["slug"]), reverse=True)
    ix_path.write_text(json.dumps(ix, indent=2) + "\n", encoding="utf-8")
    print(f"wrote {SITE_RUNS / (entry['slug'] + '.html')} and index.json ({entry['verdict']})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
