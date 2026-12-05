# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "mujoco==4.1.0",
#   "numpy==2.5.5",
#   "onnx==1.23.2",
#   "onnxruntime==1.32.0",
# ]
# ///
"""Grade every stored brain again under today's rules (owner, 2026-12-05: "re-check every brain when the rules change").

    python recheck_brains.py list                       # which run folders were graded under older rules
    python recheck_brains.py run [--max-minutes 60] [--status status.json] [--runs a b]

A brain's card records the fingerprint of the rules its 10 corners were graded under (eval.rules_sha256, written by
unite_train.py and unite_eval.py --stamp-card; unite_eval.rules_sha256: the pass-logic version, the skill's task and
the envelope's eval block). When the rules change, every stored result graded under the old ones still shows its old
verdict: on 2026-12-05 a worm that never moved kept "10/10, portable" after a crawl had to cover ground.

`run` takes each run folder (docs/unite/behaviour_runs/*, docs/unite/cloud_runs/*: a policy.onnx with its card) whose
fingerprint is not today's, evaluates its brain on the 10 corners exactly as the trainer did (the card's episodes, the
skill's commands), writes eval.json and the card's eval block, and re-runs verify_policy --write, so the sidecar's
portable flag is today's too. A brain whose model is no longer in UNITE cannot be evaluated or loaded by any app: its
sidecar is marked not portable with that reason. The site reads the new verdicts on its next read (Step 5) and the
Step 2 badge at the next crawl. --status writes progress as JSON after every brain (the site's Step 5 panel).
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pocontract_lib as L  # noqa: E402
import unite_eval as E  # noqa: E402

ROOTS = (L.UNITE / "behaviour_runs", L.UNITE / "cloud_runs")
REMOVED_REASON = "its model '{creature}' is no longer in UNITE (docs/unite/creatures), so no app can load it"


def now() -> str:
    return dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds")


def _read(p: Path) -> dict | None:
    try:
        return json.loads(p.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None


def command_mode(skill: str) -> str:
    """The evaluator's command mode for a skill: the trainer's own rule (unite_train: skill, or walk when unknown)."""
    return skill if skill in E.SKILL_TASKS else "walk"


def verdict(folder: Path) -> dict:
    """Corners passed, of how many, and the sidecar's portable flag: what Step 5 shows."""
    card = _read(folder / "policy.training.json") or {}
    ev = _read(folder / "eval.json") or card.get("eval", {}).get("corners", {})
    corners = [c for c in (ev or {}).values() if isinstance(c, dict)]
    side = _read(folder / "policy.json") or {}
    return {"passed": sum(1 for c in corners if c.get("pass")), "total": len(corners),
            "portable": side.get("portable") is True}


def scan(roots=ROOTS) -> list[dict]:
    """Every run folder with a brain and a card: current, stale (older rules) or removed (its model is gone)."""
    rows = []
    for root in roots:
        if not root.is_dir():
            continue
        for folder in sorted(p for p in root.iterdir() if p.is_dir()):
            card = _read(folder / "policy.training.json")
            if not card or not (folder / "policy.onnx").is_file():
                continue
            creature = str(card.get("creature") or "")
            skill = str((card.get("skill") or {}).get("name") or "")
            row = {"run": folder.name, "folder": str(folder), "creature": creature, "skill": skill,
                   "tier": card.get("tier"), "before": verdict(folder)}
            if not (L.CREATURES / creature / "contract.json").is_file():
                row["state"] = "removed"
            elif (card.get("eval") or {}).get("rules_sha256") == E.rules_sha256(command_mode(skill)):
                row["state"] = "current"
            else:
                row["state"] = "stale"
            rows.append(row)
    return rows


def mark_removed(row: dict) -> bool:
    """A brain of a model UNITE no longer has: not portable, with the reason. True when the sidecar changed."""
    side_p = Path(row["folder"]) / "policy.json"
    side = _read(side_p)
    if side is None or side.get("portable") is not True:
        return False
    side["portable"] = False
    reason = REMOVED_REASON.format(creature=row["creature"])
    side["not_portable_reasons"] = [*side.get("not_portable_reasons", []), reason]
    side_p.write_text(json.dumps(side, indent=2) + "\n", encoding="utf-8")
    return True


def recheck(row: dict) -> dict:
    """Evaluate one stale brain as its trainer did, stamp the card, refresh the sidecar; the new verdict."""
    folder = Path(row["folder"])
    card_p = folder / "policy.training.json"
    card = _read(card_p) or {}
    smoke = card.get("tier") == "smoke"
    mode = command_mode(row["skill"])
    episodes = int((card.get("eval") or {}).get("episodes") or (1 if smoke else 20))
    res = E.evaluate_policy(folder / "policy.onnx", row["creature"], episodes=episodes,
                            episode_s=0.5 if smoke else 10.0, command_mode=mode, smoke=smoke)
    (folder / "eval.json").write_text(json.dumps(res, indent=2) + "\n", encoding="utf-8")
    card["eval"] = {**(card.get("eval") or {}), "episodes": episodes, "corners": res,
                    "rules_sha256": E.rules_sha256(mode), "rechecked": now()}
    card_p.write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")
    vp = L.UNITE / "tools" / "verify_policy.py"
    subprocess.run([sys.executable, str(vp), str(folder / "policy.onnx"), "--creature", row["creature"], "--write",
                    "--require-card"], capture_output=True, text=True)
    return verdict(folder)


def run(rows: list[dict], status_path: Path | None, max_minutes: float | None, only: set[str] | None) -> dict:
    todo = [r for r in rows if r["state"] in ("stale", "removed") and (not only or r["run"] in only)]
    counts = {s: sum(1 for r in rows if r["state"] == s) for s in ("current", "stale", "removed")}
    status = {"state": "running", "started": now(), "finished": None, "total": len(todo), "done": 0, "current": None,
              "counts": counts, "results": []}

    def save():
        status["updated"] = now()
        if status_path:
            status_path.parent.mkdir(parents=True, exist_ok=True)
            status_path.write_text(json.dumps(status, indent=1) + "\n", encoding="utf-8")

    save()
    t0 = time.monotonic()
    for row in todo:
        if max_minutes is not None and time.monotonic() - t0 > max_minutes * 60:
            status["state"] = "time limit"
            break
        status["current"] = row["run"]
        save()
        print(f"[recheck] {row['run']} ({row['creature']} {row['skill']}, {row['state']}) ...", flush=True)
        if row["state"] == "removed":
            changed = mark_removed(row)
            after = verdict(Path(row["folder"]))
        else:
            try:
                after = recheck(row)
            except Exception as ex:  # one brain that cannot be evaluated never stops the others
                status["results"].append({**_public(row), "after": None, "changed": False, "error": str(ex)[:300]})
                status["done"] += 1
                print(f"  could not evaluate: {ex}", flush=True)
                continue
            changed = after != row["before"]
        status["results"].append({**_public(row), "after": after, "changed": changed})
        status["done"] += 1
        b = row["before"]
        print(f"  before {b['passed']}/{b['total']} portable={b['portable']}  after {after['passed']}/{after['total']} "
              f"portable={after['portable']}{'  CHANGED' if changed else ''}", flush=True)
    if status["state"] == "running":
        status["state"] = "done"
    status["current"] = None
    status["finished"] = now()
    status["counts"] = {s: sum(1 for r in scan() if r["state"] == s) for s in ("current", "stale", "removed")}
    save()
    return status


def _public(row: dict) -> dict:
    return {k: row[k] for k in ("run", "creature", "skill", "state", "before")}


def selftest() -> int:
    """A zero-action worm brain graded under 'old rules' (no fingerprint) is stale, re-checked to today's verdict,
    current after; a brain of a removed model loses portable."""
    import shutil
    import tempfile

    creature = next(p.name for p in sorted(L.CREATURES.iterdir())
                    if (p / "contract.json").is_file() and p.name.startswith("worm"))
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        a = root / "a_crawl"
        a.mkdir()
        E._zero_policy(creature, a / "policy.onnx")
        card = {"creature": creature, "skill": {"name": "crawl"}, "tier": "smoke",
                "eval": {"episodes": 1, "corners": {"nominal": {"pass": True}}}}
        (a / "policy.training.json").write_text(json.dumps(card), encoding="utf-8")
        (a / "policy.json").write_text(json.dumps({"creature": creature, "portable": True}), encoding="utf-8")
        gone = root / "b_gone"
        shutil.copytree(a, gone)
        gone_card = {**card, "creature": "no_such_creature"}
        (gone / "policy.training.json").write_text(json.dumps(gone_card), encoding="utf-8")

        rows = scan([root])
        assert [(r["run"], r["state"]) for r in rows] == [("a_crawl", "stale"), ("b_gone", "removed")], rows
        assert rows[0]["before"] == {"passed": 1, "total": 1, "portable": True}, rows[0]
        assert mark_removed(rows[1]) and not mark_removed(rows[1])  # once
        assert "no longer in UNITE" in _read(gone / "policy.json")["not_portable_reasons"][-1]

        after = recheck(rows[0])
        assert after["total"] == 10 and after["passed"] == 0, after  # a zero brain does not crawl anywhere
        stamped = _read(a / "policy.training.json")["eval"]
        assert stamped["rules_sha256"] == E.rules_sha256("crawl") and stamped["episodes"] == 1
        assert [r["state"] for r in scan([root])] == ["current", "removed"]
    print("recheck_brains selftest: OK")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("what", nargs="?", choices=["list", "run"], default="list")
    ap.add_argument("--runs", nargs="*", help="only these run folders (names)")
    ap.add_argument("--status", type=Path, help="write progress JSON here after every brain")
    ap.add_argument("--max-minutes", type=float, help="stop starting new brains after this long (nightly job)")
    ap.add_argument("--json", action="store_true", help="list: print JSON")
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args()
    if a.selftest:
        return selftest()
    rows = scan()
    if a.what == "list":
        if a.json:
            print(json.dumps([_public(r) for r in rows], indent=1))
        else:
            for r in rows:
                b = r["before"]
                print(f"{r['state']:8} {r['run']:45} {r['creature']:15} {r['skill']:16} {b['passed']}/{b['total']}"
                      f"{' portable' if b['portable'] else ''}")
            print({s: sum(1 for r in rows if r["state"] == s) for s in ("current", "stale", "removed")})
        return 0
    status = run(rows, a.status, a.max_minutes, set(a.runs) if a.runs else None)
    changed = [r["run"] for r in status["results"] if r.get("changed")]
    print(f"[recheck] {status['state']}: {status['done']}/{status['total']} re-checked, {len(changed)} changed"
          + (f" ({', '.join(changed)})" if changed else ""), flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
