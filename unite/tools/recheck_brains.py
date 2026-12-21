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
    python recheck_brains.py migration-table --v3 v3-fingerprints.json [--out migrations/v3-to-v4.json] [--check]
    python recheck_brains.py migrate <brain folder>... [--dry-run] [--table migrations/v3-to-v4.json]

A brain's card records the fingerprint of the rules its 10 corners were graded under (eval.rules_sha256, written by
unite_train.py and unite_eval.py --stamp-card; unite_eval.rules_sha256: the pass-logic version, the skill's task and
the envelope's eval block). When the rules change, every stored result graded under the old ones still shows its old
verdict: on 2026-12-05 a brain that never moved kept "10/10, portable" after the pass rule had changed.

`run` takes each run folder (unite/behaviour_runs/*, unite/cloud_runs/*: a policy.onnx with its card) whose
fingerprint is not today's, evaluates its brain on the 10 corners exactly as the trainer did (the card's episodes, the
skill's commands), writes eval.json and the card's eval block, and re-runs verify_policy --write, so the sidecar's
portable flag is today's too. A brain whose model is no longer in UNITE cannot be evaluated or loaded by any app: its
sidecar is marked not portable with that reason. The site reads the new verdicts on its next read (Step 5) and the
Step 2 badge at the next site crawl. --status writes progress as JSON after every brain (the site's Step 5 panel).

v4 (2026-12-11) changed how a brain is identified and described (one fingerprint recipe, a slimmer contract, the
sidecar's scope/ready), not what a brain computes: observation and action layout, physics and the pass logic are the
same. So the stored v3 brains are re-certified, not retrained. `migration-table` writes migrations/v3-to-v4.json: the v3
and the v4 value of every fingerprint a card or sidecar pins (contract hashes, envelope, posture skills, eval rules,
app scenes). `migrate <folder>` takes a brain folder as `brains.py fetch --no-verify` downloads it (policy.onnx,
policy.json, policy.training.json, train_log.csv) and, for a brain whose every pin is the table's v3 value, rewrites
the pins to the v4 values (recording the old ones in the card's `migrated` block), grades the brain again on its
corners with the same code as `run`, and writes the v4 sidecar. A pin that is not the table's v3 value means the brain
was trained under an older state: it is refused (retrain). The ONNX file is never modified, so policy_sha256 and the
store path stay the same. --dry-run does all of it in a scratch copy and writes nothing into the folder.
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import shutil
import sys
import tempfile
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_training as T  # noqa: E402
import pocontract_lib as L  # noqa: E402
import unite_eval as E  # noqa: E402
import unite_posture as P  # noqa: E402
import verify_policy as V  # noqa: E402

ROOTS = (L.UNITE / "behaviour_runs", L.UNITE / "cloud_runs")
MIGRATION_PATH = L.UNITE / "migrations" / "v3-to-v4.json"
REMOVED_REASON = "its model '{creature}' is no longer in UNITE (unite/creatures), so no app can load it"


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
    return {
        "passed": sum(1 for c in corners if c.get("pass")),
        "total": len(corners),
        "portable": side.get("portable") is True,
    }


def full_verdict(folder: Path) -> dict:
    """verdict() plus what the v4 sidecar says: scope, ready, robot_ready (v3 sidecars have none of them)."""
    side = _read(folder / "policy.json") or {}
    return {
        **verdict(folder),
        "scope": side.get("scope"),
        "ready": side.get("ready"),
        "robot_ready": side.get("robot_ready") is True,
        "contract_version": side.get("contract_version"),
    }


def scan(roots=ROOTS) -> list[dict]:
    """Every run folder with a brain and a card: current, stale (older rules) or removed (its model is gone)."""
    rows = []
    for root in roots:
        if not root.is_dir():
            continue
        run_folders = {p for p in root.iterdir() if p.is_dir()}
        brain_folders = {p.parent for p in root.rglob("policy.training.json")}
        for folder in sorted(run_folders | brain_folders):
            card = _read(folder / "policy.training.json")
            if not card or not (folder / "policy.onnx").is_file():
                continue
            creature = str(card.get("creature") or "")
            skill = str((card.get("skill") or {}).get("name") or "")
            run = folder.name if folder.parent == root else folder.parent.name
            row = {
                "run": run,
                "folder": str(folder),
                "creature": creature,
                "skill": skill,
                "tier": card.get("tier"),
                "before": verdict(folder),
            }
            if not (L.CREATURES / creature / "contract.json").is_file():
                row["state"] = "removed"
            elif _is_older_major(card, creature):
                row["state"] = "migrate"
            elif (card.get("eval") or {}).get("rules_sha256") == E.rules_sha256(command_mode(skill), creature):
                row["state"] = "current"
            else:
                row["state"] = "stale"
            rows.append(row)
    return rows


def _is_older_major(card: dict, creature: str) -> bool:
    """A card pinning an incompatible envelope or contract (e.g. v3): `migrate` takes it, `run` cannot."""
    contract = json.loads((L.CREATURES / creature / "contract.json").read_text(encoding="utf-8"))
    env = T.load_envelope()
    sha = card.get("envelope_sha256")
    env_ok = sha == T.envelope_sha256(env) or T.envelope_compatible(card.get("envelope_version"), sha, env)
    return not env_ok or any(
        card.get(k) != contract["hashes"][k] for k in ("interface_sha256", "morphology_sha256", "physics_sha256")
    )


def mark_removed(row: dict) -> bool:
    """A brain of a model UNITE no longer has: not portable, with the reason. True when the sidecar changed."""
    side_p = Path(row["folder"]) / "policy.json"
    side = _read(side_p)
    if side is None or side.get("portable") is not True:
        return False
    reason = REMOVED_REASON.format(creature=row["creature"])
    side.update(
        {
            "portable": False,
            "ready": False,
            "robot_ready": False,
            "not_ready_reasons": [*side.get("not_ready_reasons", side.get("not_portable_reasons", [])), reason],
        }
    )
    side.pop("not_portable_reasons", None)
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
    res = E.evaluate_policy(
        folder / "policy.onnx",
        row["creature"],
        episodes=episodes,
        episode_s=0.5 if smoke else 10.0,
        command_mode=mode,
        smoke=smoke,
    )
    (folder / "eval.json").write_text(json.dumps(res, indent=2) + "\n", encoding="utf-8")
    card["eval"] = {
        **(card.get("eval") or {}),
        "episodes": episodes,
        "corners": res,
        "rules_sha256": E.rules_sha256(mode, row["creature"]),
        "rechecked": now(),
    }
    card_p.write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")
    write_sidecar(folder, row["creature"])
    return verdict(folder)


def write_sidecar(folder: Path, creature: str) -> list[str]:
    """What `verify_policy.py --write --require-card` does, in process: the v4 sidecar beside the onnx. Returns the
    card's errors (then no sidecar is written)."""
    onnx = folder / "policy.onnx"
    problems, info, contract = V.check(onnx, creature, require_card=True)
    if problems:
        return problems
    side = V.sidecar_for(onnx, creature, info, contract)
    (folder / "policy.json").write_text(json.dumps(side, indent=2) + "\n", encoding="utf-8")
    return []


def run(rows: list[dict], status_path: Path | None, max_minutes: float | None, only: set[str] | None) -> dict:
    todo = [r for r in rows if r["state"] in ("stale", "removed") and (not only or r["run"] in only)]
    counts = {s: sum(1 for r in rows if r["state"] == s) for s in ("current", "stale", "removed", "migrate")}
    status = {
        "state": "running",
        "started": now(),
        "finished": None,
        "total": len(todo),
        "done": 0,
        "current": None,
        "counts": counts,
        "results": [],
    }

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
        print(
            f"  before {b['passed']}/{b['total']} portable={b['portable']}  after {after['passed']}/{after['total']} "
            f"portable={after['portable']}{'  CHANGED' if changed else ''}",
            flush=True,
        )
    if status["state"] == "running":
        status["state"] = "done"
    status["current"] = None
    status["finished"] = now()
    status["counts"] = {
        s: sum(1 for r in scan() if r["state"] == s) for s in ("current", "stale", "removed", "migrate")
    }
    save()
    return status


def _public(row: dict) -> dict:
    return {k: row[k] for k in ("run", "creature", "skill", "state", "before")}


# ------------------------------------------------------------------------------------------ v3 -> v4 migration
def migration_table(v3: dict, creature: str = "unitree_r1_a5") -> dict:
    """The v3 -> v4 table, from a capture of every v3 fingerprint (`v3`) and today's data (the v4 values, computed by
    this checkout's code). Keys of `v3`: contract{morphology,interface,physics}_sha256, envelope_version,
    envelope_sha256, postures_sha256 (the last whole-file pin), skill_sha256{skill}, rules_sha256{command mode}; and,
    when a brain of that kind may exist, postures_files{whole-file sha256: {skills: {skill: fp}}} (the older
    postures.json files a card from before skill_sha256 pins) and scene_sha256{app scene id}."""
    contract = json.loads((L.CREATURES / creature / "contract.json").read_text(encoding="utf-8"))
    env = T.load_envelope()
    table = {
        "_comment": (
            "UNITE v3 -> v4 migration table, written by `recheck_brains.py migration-table`; do not hand-edit. For "
            "every fingerprint a v3 card or sidecar pins: its v3 value (captured from the last v3 tree) and its v4 "
            "value (computed by these tools). v4 changed recipes and metadata only: one fingerprint recipe "
            "(L.fingerprint), a slimmer contract, the sidecar's scope/ready. What a brain computes (observation and "
            "action layout, physics, the pass logic) is the same, so `recheck_brains.py migrate` re-certifies a v3 "
            "brain whose every pin is a v3 value here and refuses any other (it was trained under an older state and "
            "needs a retrain)."
        ),
        "creature": creature,
        "from": {
            "unite_version": v3.get("unite", "3.4"),
            "contract_version": 3,
            "envelope_version": v3["envelope_version"],
        },
        "to": {
            "unite_version": L.CONTRACT_VERSION_LABEL,
            "contract_version": int(contract["contract_version"]),
            "envelope_version": env["envelope_version"],
            "eval_rules_version": E.EVAL_RULES_VERSION,
        },
        "contract": {
            k: {"v3": v3["contract"][k], "v4": contract["hashes"][k]}
            for k in ("morphology_sha256", "interface_sha256", "physics_sha256")
        },
        "envelope": {
            "version": {"v3": v3["envelope_version"], "v4": env["envelope_version"]},
            "sha256": {"v3": v3["envelope_sha256"], "v4": T.envelope_sha256(env)},
        },
        "posture_skills": {
            sk: {"v3": fp, "v4": P.skill_sha256(sk)}
            for sk, fp in sorted(v3["skill_sha256"].items())
            if sk in P.load()["skills"]
        },
        "postures_files_v3": {
            sha: {"posture_version": rec.get("posture_version"), "skills": dict(rec["skills"])}
            for sha, rec in sorted(
                {
                    **(v3.get("postures_files") or {}),
                    v3["postures_sha256"]: {"posture_version": v3.get("posture_version"), "skills": v3["skill_sha256"]},
                }.items()
            )
        },
        "eval_rules": {
            mode: {"v3": fp, "v4": E.rules_sha256(mode)}
            for mode, fp in sorted(v3["rules_sha256"].items())
            if mode in E.SKILL_TASKS
        },
    }
    if v3.get("scene_sha256"):
        import unite_app as A  # noqa: PLC0415 - numpy only when a scene is listed

        table["app_scenes"] = {
            sid: {"v3": fp, "v4": A.load(sid)["_sha256"]} for sid, fp in sorted(v3["scene_sha256"].items())
        }
    return table


def _state(have, pair: dict) -> str:
    """'v3' / 'v4' / 'same' (a value v4 did not change) / 'other' for one pinned value against the table's pair."""
    if have is None:
        return "other"
    if pair["v3"] == pair["v4"]:
        return "same" if have == pair["v3"] else "other"
    return "v3" if have == pair["v3"] else "v4" if have == pair["v4"] else "other"


def plan_migration(card: dict, side: dict, folder: Path, table: dict) -> dict:
    """Check every pin of a brain against the table. {"problems": [...], "state": "v3" | "v4", "old_pins": {...},
    "new": {card key path: v4 value}, "notes": [...]}. Any pin that is not the table's value for its place is a
    problem."""
    problems, old, new, states, notes = [], {}, {}, {}, []

    def pin(label, have, pair, card_path=None):
        st = _state(have, pair)
        if st == "other":
            problems.append(
                f"{label} is {str(have)[:16]}..., neither the v3 value {str(pair['v3'])[:16]}... "
                f"nor the v4 value {str(pair['v4'])[:16]}...: trained under an older state, retrain"
            )
            return
        states[label] = st
        if st == "v3":
            old[label] = have
            if card_path:
                new[card_path] = pair["v4"]

    if table.get("creature") != card.get("creature") or table.get("creature") != side.get("creature"):
        problems.append(
            f"the table is for {table.get('creature')}, the brain for card {card.get('creature')} / "
            f"sidecar {side.get('creature')}"
        )
    for k, pair in table["contract"].items():
        pin(f"card {k}", card.get(k), pair, k)
        pin(f"sidecar {k}", side.get(k), pair)
    ev = table["envelope"]
    pin("card envelope_version", card.get("envelope_version"), ev["version"], "envelope_version")
    pin("card envelope_sha256", card.get("envelope_sha256"), ev["sha256"], "envelope_sha256")
    pin("sidecar envelope_version", side.get("envelope_version"), ev["version"])
    sc16 = side.get("envelope_sha256_16")
    pin("sidecar envelope_sha256_16", sc16, {"v3": ev["sha256"]["v3"][:16], "v4": ev["sha256"]["v4"][:16]})

    skill = (card.get("skill") or {}).get("name") or ""
    mode = command_mode(skill)
    rules = table["eval_rules"].get(mode)
    if rules is None:
        problems.append(f"no v3 eval-rules record for skill {skill!r} (command mode {mode!r}) in the table")
    elif (card.get("eval") or {}).get("rules_sha256") is None:
        # graded before the card recorded its rules fingerprint: there is nothing to compare, and migrate grades the
        # brain again under today's rules anyway, so the missing pin is noted (in the card's migrated block), not
        # refused
        notes.append("the card has no eval.rules_sha256 (graded before it was recorded); graded again by migrate")
    else:
        pin("card eval.rules_sha256", (card.get("eval") or {}).get("rules_sha256"), rules, "eval.rules_sha256")
    pb = card.get("posture")
    if pb and pb.get("name") not in (None, P.STANDING):
        psk = pb.get("skill") or skill
        pair = table["posture_skills"].get(psk)
        if pair is None:
            problems.append(f"no posture skill {psk!r} in the table")
        elif pb.get("skill_sha256") is not None:
            pin("card posture.skill_sha256", pb["skill_sha256"], pair, "posture.skill_sha256")
        else:  # a card from before skill_sha256: it names only the whole postures.json it was written under
            whole = pb.get("postures_sha256")
            rec = (table.get("postures_files_v3") or {}).get(whole)
            if rec is None:
                problems.append(
                    f"card pins postures.json {str(whole)[:16]}..., which is not a known v3 file "
                    "(older than the table): retrain"
                )
            elif rec["skills"].get(psk) != pair["v3"]:
                problems.append(
                    f"the skill {psk!r} was defined differently in postures.json {str(whole)[:16]}... "
                    "than in the last v3 file: retrain"
                )
            else:
                old["card posture.postures_sha256"] = whole
                new["posture.skill_sha256"] = pair["v4"]
        if "postures_sha256" in pb and pb.get("skill_sha256") is not None:
            old["card posture.postures_sha256"] = pb["postures_sha256"]
        want16 = str(pb.get("postures_sha256"))[:16]
        if side.get("postures_sha256_16") not in (None, want16) and pb.get("postures_sha256"):
            problems.append(f"sidecar postures_sha256_16 {side.get('postures_sha256_16')} is not the card's {want16}")
    app = card.get("app_scene")
    if app:
        pair = (table.get("app_scenes") or {}).get(app.get("id"))
        if pair is None:
            problems.append(f"no app scene {app.get('id')!r} in the table")
        else:
            pin("card app_scene.scene_sha256", app.get("scene_sha256"), pair, "app_scene.scene_sha256")
    # the pair of files must be what the sidecar was written for
    onnx, card_p = folder / "policy.onnx", folder / "policy.training.json"
    if side.get("policy_sha256") != V.sha256_file(onnx):
        problems.append(
            "policy_sha256 in the sidecar is not the onnx's: the onnx changed after the sidecar was written"
        )
    if side.get("training_card_sha256") and side["training_card_sha256"] != V.sha256_file(card_p):
        problems.append("the card changed after the sidecar was written")
    kinds = set(states.values())
    if not problems and kinds <= {"v4", "same"}:
        state = "v4"
    elif not problems and "v4" in kinds and kinds & {"v3"}:
        problems.append(
            "pins are a mix of v3 and v4 values: " + ", ".join(sorted(k for k, v in states.items() if v == "v4"))
        )
        state = "mixed"
    else:
        state = "v3"
    return {"problems": problems, "state": state, "old_pins": old, "new": new, "notes": notes}


def _set_path(obj: dict, path: str, value) -> None:
    *head, last = path.split(".")
    for k in head:
        obj = obj.setdefault(k, {})
    obj[last] = value


def migrate_one(folder: Path, table: dict, dry_run: bool = False) -> dict:
    """Re-certify one brain folder as v4. Returns a row: brain, ok, reason, v3 verdict, v4 verdict, seconds graded."""
    folder = Path(folder)
    row = {"brain": folder.name, "folder": str(folder), "ok": False, "dry_run": dry_run}
    missing = [
        f for f in ("policy.onnx", "policy.json", "policy.training.json", "train_log.csv") if not (folder / f).is_file()
    ]
    if missing:
        return {**row, "reason": f"missing {', '.join(missing)} (fetch the brain with `brains.py fetch --no-verify`)"}
    card, side = _read(folder / "policy.training.json"), _read(folder / "policy.json")
    if not card or not side:
        return {**row, "reason": "policy.training.json or policy.json is not valid JSON"}
    creature = card.get("creature") or ""
    if not (L.CREATURES / creature / "contract.json").is_file():
        return {**row, "reason": f"its model {creature!r} is not in UNITE (unite/creatures)"}
    plan = plan_migration(card, side, folder, table)
    row["v3"] = full_verdict(folder)
    if plan["state"] == "v4" and not plan["problems"]:
        return {**row, "ok": True, "reason": "already v4: every pin is a v4 value, nothing to do"}
    if plan["problems"]:
        return {**row, "reason": "refused: " + "; ".join(plan["problems"])}

    onnx_sha = V.sha256_file(folder / "policy.onnx")
    with tempfile.TemporaryDirectory(prefix="unite-migrate-") as tmp:
        stage = Path(tmp) / folder.name
        stage.mkdir()
        for f in ("policy.onnx", "train_log.csv"):
            shutil.copy2(folder / f, stage / f)
        new = json.loads(json.dumps(card))
        for path, value in plan["new"].items():
            _set_path(new, path, value)
        if (new.get("posture") or {}).get("name") not in (None, P.STANDING):
            new["posture"].pop("postures_sha256", None)  # v4: a posture skill is pinned by its own fingerprint only
        new["unite_version"] = L.CONTRACT_VERSION_LABEL
        new["migrated"] = {
            "from": side.get("unite_version") or f"v{side.get('contract_version', 3)}",
            "to": L.CONTRACT_VERSION_LABEL,
            "date": now(),
            "tool": "recheck_brains.py migrate",
            "note": "v4 changed recipes and metadata only; the onnx is unchanged and was graded again on its corners",
            "policy_sha256": onnx_sha,
            "old_pins": plan["old_pins"],
            **({"notes": plan["notes"]} if plan["notes"] else {}),
            "v3_verdict": {k: row["v3"][k] for k in ("passed", "total", "portable")},
        }
        (stage / "policy.training.json").write_text(json.dumps(new, indent=2) + "\n", encoding="utf-8")
        t0 = time.monotonic()
        try:
            recheck({"folder": str(stage), "creature": creature, "skill": (card.get("skill") or {}).get("name") or ""})
        except Exception as ex:  # noqa: BLE001 - one brain that cannot be graded is reported, not fatal
            return {**row, "reason": f"could not grade: {ex}"[:400]}
        row["grade_s"] = round(time.monotonic() - t0, 1)
        stage_side = _read(stage / "policy.json") or {}
        if stage_side.get("contract_version") != L.CONTRACT_MAJOR or stage_side.get("policy_sha256") != onnx_sha:
            errs = write_sidecar(stage, creature)
            return {**row, "reason": "the v4 sidecar was not written: " + "; ".join(errs or ["unknown"])}
        contract = V.load_contract(creature)
        _p, info, _c = V.check(stage / "policy.onnx", creature, require_card=True)
        bad = V.verify_sidecar(stage / "policy.onnx", creature, contract, info)
        if bad:
            return {**row, "reason": "the v4 sidecar does not verify: " + "; ".join(bad)}
        row["v4"] = full_verdict(stage)
        if not dry_run:
            for f in ("policy.training.json", "policy.json", "eval.json"):
                shutil.copy2(stage / f, folder / f)
    row.update(
        {
            "ok": True,
            "reason": "migrated" if not dry_run else "would migrate (dry run, nothing written)",
            "changed": {k: row["v3"][k] != row["v4"][k] for k in ("passed", "portable")},
        }
    )
    return row


def cmd_migrate(folders, table_path: Path, dry_run: bool, as_json: bool) -> int:
    if not Path(table_path).is_file():
        print(f"no migration table at {table_path}; write it with `migration-table --v3 <file>`", file=sys.stderr)
        return 2
    table = json.loads(Path(table_path).read_text(encoding="utf-8"))
    rows = [migrate_one(Path(f), table, dry_run) for f in folders]
    if as_json:
        print(json.dumps(rows, indent=1))
    for r in rows:
        v3, v4 = r.get("v3"), r.get("v4")
        print(f"{'OK     ' if r['ok'] else 'REFUSED'} {r['brain']}: {r['reason']}")
        if v3 and v4:
            print(
                f"  v3 {v3['passed']}/{v3['total']} portable={v3['portable']}   ->   v4 {v4['passed']}/{v4['total']} "
                f"scope={v4['scope']} ready={v4['ready']} portable={v4['portable']} robot_ready={v4['robot_ready']}"
                f"   (graded in {r.get('grade_s')} s)"
            )
    return 0 if all(r["ok"] for r in rows) else 1


def selftest() -> int:
    """A zero-action R1 brain graded under 'old rules' (no fingerprint) is stale, re-checked to today's verdict,
    current after; a brain of a removed model loses portable."""
    import shutil
    import tempfile

    creature = "unitree_r1_a5"
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        a = root / "a_walk"
        a.mkdir()
        E._zero_policy(creature, a / "policy.onnx")
        hashes = V.load_contract(creature)["hashes"]
        card = {
            "creature": creature,
            "skill": {"name": "walk"},
            "tier": "smoke",
            "envelope_sha256": T.envelope_sha256(T.load_envelope()),
            **{k: hashes[k] for k in ("interface_sha256", "morphology_sha256", "physics_sha256")},
            "eval": {"episodes": 1, "corners": {"nominal": {"pass": True}}},
        }
        (a / "policy.training.json").write_text(json.dumps(card), encoding="utf-8")
        (a / "policy.json").write_text(json.dumps({"creature": creature, "portable": True}), encoding="utf-8")
        gone = root / "b_gone"
        shutil.copytree(a, gone)
        gone_card = {**card, "creature": "no_such_creature"}
        (gone / "policy.training.json").write_text(json.dumps(gone_card), encoding="utf-8")

        rows = scan([root])
        assert [(r["run"], r["state"]) for r in rows] == [("a_walk", "stale"), ("b_gone", "removed")], rows
        assert rows[0]["before"] == {"passed": 1, "total": 1, "portable": True}, rows[0]
        assert mark_removed(rows[1]) and not mark_removed(rows[1])  # once
        assert "no longer in UNITE" in _read(gone / "policy.json")["not_ready_reasons"][-1]

        after = recheck(rows[0])
        assert after["total"] == 10 and after["passed"] in range(11), after  # all 10 corners, graded today
        stamped = _read(a / "policy.training.json")["eval"]
        assert stamped["rules_sha256"] == E.rules_sha256("walk") and stamped["episodes"] == 1
        assert [r["state"] for r in scan([root])] == ["current", "removed"]
        removed = _read(gone / "policy.json")
        assert removed["portable"] is False and removed["ready"] is False and removed["robot_ready"] is False
    selftest_migration()
    print("recheck_brains selftest: OK")
    return 0


def _fake_v3(table: dict) -> dict:
    """A table whose v3 values are made up, so a synthetic brain can wear them (the v4 values are today's)."""
    t = json.loads(json.dumps(table))
    n = [0]

    def fake(label: str) -> str:
        n[0] += 1
        return f"{n[0]:02x}" + label.encode().hex()[:62].ljust(62, "0")

    for k, pair in t["contract"].items():
        if pair["v3"] != pair["v4"]:
            pair["v3"] = fake(k)
    t["envelope"]["version"]["v3"] = 3
    t["envelope"]["sha256"]["v3"] = fake("envelope")
    for sk, pair in t["posture_skills"].items():
        pair["v3"] = fake(sk)
    for mode, pair in t["eval_rules"].items():
        pair["v3"] = fake("rules" + mode)
    t["postures_files_v3"] = {
        "d" * 64: {"posture_version": 1, "skills": {sk: p["v3"] for sk, p in t["posture_skills"].items()}}
    }
    return t


def _v3_brain(root: Path, name: str, table: dict, skill: str, mutate=None) -> Path:
    """A synthetic v3 brain folder: a zero-action R1 onnx, a card and a sidecar wearing the table's v3 pins."""
    creature = "unitree_r1_a5"
    contract = V.load_contract(creature)
    env = T.load_envelope()
    d = root / name
    d.mkdir()
    E._zero_policy(creature, d / "policy.onnx")
    card = (
        T.example_posture_card(env, contract, skill, tier="smoke")
        if P.is_posture_skill(skill)
        else T.example_card(env, contract, tier="smoke")
    )
    card["eval"] = {"episodes": 1, "corners": {}, "rules_sha256": table["eval_rules"][command_mode(skill)]["v3"]}
    card["envelope_version"], card["envelope_sha256"] = 3, table["envelope"]["sha256"]["v3"]
    for k in ("interface_sha256", "morphology_sha256", "physics_sha256"):
        card[k] = table["contract"][k]["v3"]
    if P.is_posture_skill(skill):
        card["posture"].pop("skill_sha256")  # the oldest kind of card: only the whole postures.json is named
        card["posture"]["postures_sha256"] = "d" * 64
    if mutate:
        mutate(card)
    (d / "policy.training.json").write_text(json.dumps(card, indent=2), encoding="utf-8")
    T.write_example_log(d, env, card["reward"]["terms"])
    side = {
        "policy_name": name,
        "creature": creature,
        "n_obs": 131,
        "n_action": 28,
        "contract_version": 3,
        "unite_version": "v3.4",
        "policy_sha256": V.sha256_file(d / "policy.onnx"),
        "training_card": "policy.training.json",
        "training_card_sha256": V.sha256_file(d / "policy.training.json"),
        "envelope_version": 3,
        "envelope_sha256_16": table["envelope"]["sha256"]["v3"][:16],
        "portable": False,
        "robot_ready": False,
    }
    if P.is_posture_skill(skill):
        side["postures_sha256_16"] = "d" * 16
    for k in ("interface_sha256", "morphology_sha256", "physics_sha256"):
        side[k] = table["contract"][k]["v3"]
    (d / "policy.json").write_text(json.dumps(side, indent=2), encoding="utf-8")
    return d


def selftest_migration() -> None:
    """migrate: a synthetic v3 standing brain and a v3 posture brain (whole-file pin) are re-certified; a brain that
    was trained under another state is refused; --dry-run writes nothing; the onnx is never touched."""
    real = migration_table(
        {
            "envelope_version": 3,
            "envelope_sha256": "0" * 64,
            "postures_sha256": "1" * 64,
            "contract": {k: "2" * 64 for k in ("morphology_sha256", "interface_sha256", "physics_sha256")},
            "skill_sha256": {"air_step": "3" * 64},
            "rules_sha256": {"walk": "4" * 64, "air_step": "5" * 64},
        }
    )
    assert set(real["contract"]) == {"morphology_sha256", "interface_sha256", "physics_sha256"} and real["eval_rules"]
    table = _fake_v3(real)
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        walk = _v3_brain(root, "walk_v3", table, "walk")
        posture = _v3_brain(root, "air_step_v3", table, "air_step")
        other = _v3_brain(root, "walk_older", table, "walk", mutate=lambda c: c.update(interface_sha256="9" * 64))
        sha_before = V.sha256_file(walk / "policy.onnx")
        snapshot = {f.name: f.read_bytes() for f in walk.iterdir()}

        dry = migrate_one(walk, table, dry_run=True)
        assert dry["ok"] and dry["v4"]["contract_version"] == 4 and dry["v4"]["scope"] == "portable", dry
        assert {f.name: f.read_bytes() for f in walk.iterdir()} == snapshot, "dry run wrote into the folder"

        r = migrate_one(walk, table)
        assert r["ok"] and r["grade_s"] >= 0 and r["v4"]["total"] == 10, r
        card = _read(walk / "policy.training.json")
        side = _read(walk / "policy.json")
        cur_env = T.load_envelope()
        assert card["envelope_version"] == cur_env["envelope_version"] and card["envelope_sha256"] == T.envelope_sha256(
            cur_env
        )
        assert card["interface_sha256"] == table["contract"]["interface_sha256"]["v4"]
        assert card["eval"]["rules_sha256"] == E.rules_sha256("walk") and card["unite_version"] == "v4.0"
        mg = card["migrated"]
        assert mg["to"] == "v4.0" and mg["policy_sha256"] == sha_before and mg["date"]
        assert mg["old_pins"]["card interface_sha256"] == table["contract"]["interface_sha256"]["v3"], mg
        assert side["contract_version"] == 4 and side["unite_version"] == "v4.0" and side["scope"] == "portable"
        assert side["policy_sha256"] == sha_before == V.sha256_file(walk / "policy.onnx")
        assert V.sha256_file(walk / "policy.training.json") == side["training_card_sha256"]
        contract = V.load_contract("unitree_r1_a5")
        _p, info, _c = V.check(walk / "policy.onnx", "unitree_r1_a5", require_card=True)
        assert not V.verify_sidecar(walk / "policy.onnx", "unitree_r1_a5", contract, info)
        again = migrate_one(walk, table)
        assert again["ok"] and "already v4" in again["reason"], again

        r = migrate_one(posture, table)
        assert r["ok"], r
        pcard, pside = _read(posture / "policy.training.json"), _read(posture / "policy.json")
        assert (
            pcard["posture"]["skill_sha256"] == P.skill_sha256("air_step") and "postures_sha256" not in pcard["posture"]
        )
        assert pcard["migrated"]["old_pins"]["card posture.postures_sha256"] == "d" * 64
        assert pside["scope"] == "posture" and pside["posture"] == "gantry" and pside["portable"] is False
        assert pside["skill_sha256_16"] == P.skill_sha256("air_step")[:16] and "postures_sha256_16" not in pside

        r = migrate_one(other, table)
        assert not r["ok"] and "retrain" in r["reason"] and "card interface_sha256" in r["reason"], r
        assert _read(other / "policy.json")["contract_version"] == 3  # untouched
        (root / "no_card").mkdir()
        assert not migrate_one(root / "no_card", table)["ok"]
    print("recheck_brains migrate selftest: OK")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("what", nargs="?", choices=["list", "run", "migration-table", "migrate"], default="list")
    ap.add_argument("folders", nargs="*", help="migrate: the brain folders")
    ap.add_argument("--v3", type=Path, help="migration-table: the capture of every v3 fingerprint (JSON)")
    ap.add_argument("--out", type=Path, default=MIGRATION_PATH, help="migration-table: where to write the table")
    ap.add_argument("--table", type=Path, default=MIGRATION_PATH, help="migrate: the migration table")
    ap.add_argument("--check", action="store_true", help="migration-table: only check --out is what --v3 would give")
    ap.add_argument("--dry-run", action="store_true", help="migrate: do everything in a scratch copy, write nothing")
    ap.add_argument("--runs", nargs="*", help="only these run folders (names)")
    ap.add_argument("--status", type=Path, help="write progress JSON here after every brain")
    ap.add_argument("--max-minutes", type=float, help="stop starting new brains after this long (nightly job)")
    ap.add_argument("--json", action="store_true", help="list: print JSON")
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args()
    if a.selftest:
        return selftest()
    if a.what == "migration-table":
        if not a.v3:
            ap.error("migration-table needs --v3 <the capture of the v3 fingerprints>")
        table = json.dumps(migration_table(json.loads(a.v3.read_text(encoding="utf-8"))), indent=2) + "\n"
        if a.check:
            same = a.out.is_file() and json.loads(a.out.read_text(encoding="utf-8")) == json.loads(table)
            print(f"{a.out}: {'current' if same else 'STALE or missing'}")
            return 0 if same else 1
        a.out.parent.mkdir(parents=True, exist_ok=True)
        a.out.write_text(table, encoding="utf-8", newline="\n")
        print(f"wrote {a.out}")
        return 0
    if a.what == "migrate":
        if not a.folders:
            ap.error("migrate needs one or more brain folders")
        return cmd_migrate(a.folders, a.table, a.dry_run, False)
    rows = scan()
    if a.what == "list":
        if a.json:
            print(json.dumps([_public(r) for r in rows], indent=1))
        else:
            for r in rows:
                b = r["before"]
                print(
                    f"{r['state']:8} {r['run']:45} {r['creature']:15} {r['skill']:16} {b['passed']}/{b['total']}"
                    f"{' portable' if b['portable'] else ''}"
                )
            print({s: sum(1 for r in rows if r["state"] == s) for s in ("current", "stale", "removed", "migrate")})
        return 0
    status = run(rows, a.status, a.max_minutes, set(a.runs) if a.runs else None)
    changed = [r["run"] for r in status["results"] if r.get("changed")]
    print(
        f"[recheck] {status['state']}: {status['done']}/{status['total']} re-checked, {len(changed)} changed"
        + (f" ({', '.join(changed)})" if changed else ""),
        flush=True,
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
