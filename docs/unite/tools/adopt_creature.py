# /// script
# requires-python = "==3.12.*"
# dependencies = []
# ///
"""Adopt a UNITE creature into an app repo: the way a creature "moves" to another repo (RULES.md section 5, R26, R27).

Run it FROM the app repo (it writes only under --repo, the current directory by default):

    python ../PoPunkouterSoftware/docs/unite/tools/adopt_creature.py unitree_r1_a5 --lang py
    python ../PoPunkouterSoftware/docs/unite/tools/adopt_creature.py unitree_r1_a5 worm3 --lang js cs --out-dir unite
    python ../PoPunkouterSoftware/docs/unite/tools/adopt_creature.py --check          # CI: exit 1 when stale

What it writes in that repo:
  contracts.lock.json                    the creature added to (or refreshed in) the lock: path + three hashes.
                                         Creatures and legacy_interfaces already in the lock are kept.
  <out-dir>/<creature>.gen.<ext>         the generated runtime (emit_contract.py): n_obs, n_action, role order,
                                         defaults, action scales, soft limits, buildObs/build_obs, sidecar check.

What it does NOT do: copy contract.json, creature.xml, scene.xml or meshes (R27). The app reads those by
path at `<workspace>/PoPunkouterSoftware/docs/unite/creatures/<id>/` (R26), and CI runs from the lock and
the generated runtime alone. A creature without a contract is reported, not invented (R28).

`--check` re-renders the lock (for every creature already in it) and every generated runtime it finds
under --out-dir, and exits 1 if anything differs: the drift guard RULES.md section 5 Part 1 step 6 asks for.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import emit_contract as EC  # noqa: E402
import pocontract_lib as L  # noqa: E402

RENDER = {"py": EC.render_py, "js": EC.render_js, "cs": EC.render_cs, "cpp": EC.render_cpp}
EXT = {"py": "py", "js": "js", "cs": "cs", "cpp": "h"}
LOCK = "contracts.lock.json"


def _runtime_name(cid: str, lang: str) -> str:
    return f"{cid}.gen.{EXT[lang]}"


def _existing_lock(path: Path) -> tuple[list[str], dict[str, dict], list[dict] | None]:
    if not path.is_file():
        return [], {}, None
    lock = json.loads(path.read_text(encoding="utf-8"))
    entries = {c["id"]: c for c in lock.get("creatures", []) if isinstance(c, dict) and "id" in c}
    ids = list(entries.keys())
    return ids, entries, lock.get("legacy_interfaces")


def _known(cid: str) -> bool:
    return (L.CREATURES / cid / "contract.json").is_file()


def adopt(repo: Path, creatures: list[str], langs: list[str], out_dir: Path, check: bool) -> int:
    lock_path = repo / LOCK
    have, existing_entries, legacy = _existing_lock(lock_path)
    for cid in creatures:
        if not _known(cid):
            print(f"adopt_creature: '{cid}' has no contract in {L.CREATURES} (R28): "
                  "stop and report it; do not invent one.")
            return 2
    retired = [cid for cid in have if not _known(cid)]
    preserved = {cid: existing_entries[cid] for cid in retired}
    if retired:
        print(f"adopt_creature: preserving already-locked retired creature(s) not in {L.CREATURES}: "
              f"{', '.join(retired)}")

    ids = list(dict.fromkeys([*have, *creatures]))
    if not ids:
        print(f"adopt_creature: nothing to do: no creature given and no {LOCK} in {repo}")
        return 2

    ok = EC.write_or_check(lock_path, EC.render_lock(ids, legacy, preserved), check)

    targets: list[tuple[str, str]] = [(cid, lang) for cid in creatures for lang in langs]
    if check:  # also every runtime already generated for a locked creature UNITE still owns
        for cid in ids:
            if not _known(cid):
                continue
            for lang in RENDER:
                if (out_dir / _runtime_name(cid, lang)).is_file():
                    targets.append((cid, lang))
    for cid, lang in dict.fromkeys(targets):
        ok &= EC.write_or_check(out_dir / _runtime_name(cid, lang), RENDER[lang](EC.load_contract(cid)), check)

    if not check:
        rel = lambda p: p.relative_to(repo) if p.is_relative_to(repo) else p  # noqa: E731
        print(f"\nAdopted {', '.join(creatures)} into {repo}")
        print(f"  lock:     {rel(lock_path)} ({len(ids)} creature(s))")
        for cid, lang in dict.fromkeys(targets):
            print(f"  runtime:  {rel(out_dir / _runtime_name(cid, lang))}")
        print("  physics:  read by path (R26), never copied (R27):")
        for cid in creatures:
            print(f"            <workspace>/PoPunkouterSoftware/docs/unite/creatures/{cid}/scene.xml")
        print(f"  CI guard: python <workspace>/PoPunkouterSoftware/docs/unite/tools/adopt_creature.py --check"
              f" --out-dir {rel(out_dir)}")
    return 0 if ok else 1


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("creatures", nargs="*", help="creature id(s) from docs/unite/creatures")
    ap.add_argument("--lang", nargs="+", choices=sorted(RENDER), default=["py"],
                    help="runtime language(s) to generate (default py)")
    ap.add_argument("--repo", type=Path, default=Path.cwd(), help="the app repo (default: current directory)")
    ap.add_argument("--out-dir", type=Path, help="where the generated runtimes go (default <repo>/unite)")
    ap.add_argument("--check", action="store_true", help="exit 1 when the lock or a generated runtime is stale")
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args()

    if a.selftest:
        return selftest()
    repo = a.repo.resolve()
    if repo == L.CREATURES.parent.resolve() or L.CREATURES.parent.resolve().is_relative_to(repo):
        ap.error("run this from an app repo, not from PoPunkouterSoftware (UNITE's own home)")
    out_dir = (a.out_dir if a.out_dir and a.out_dir.is_absolute() else repo / (a.out_dir or "unite")).resolve()
    if not a.check and not a.creatures:
        ap.error("name at least one creature (or pass --check)")
    return adopt(repo, a.creatures, a.lang, out_dir, a.check)


def selftest() -> int:
    import tempfile

    with tempfile.TemporaryDirectory() as tmp:
        repo = Path(tmp)
        first = sorted(p.name for p in L.CREATURES.iterdir() if (p / "contract.json").is_file())[:2]
        out = repo / "unite"
        assert adopt(repo, first[:1], ["py", "js"], out, check=False) == 0
        assert adopt(repo, first[1:], ["cs"], out, check=False) == 0
        lock = json.loads((repo / LOCK).read_text(encoding="utf-8"))
        assert [c["id"] for c in lock["creatures"]] == first, lock["creatures"]
        assert adopt(repo, [], ["py"], out, check=True) == 0  # fresh: clean
        (out / _runtime_name(first[0], "py")).write_text("# edited by hand\n", encoding="utf-8")
        assert adopt(repo, [], ["py"], out, check=True) == 1  # drift is caught
        assert adopt(repo, ["no_such_creature"], ["py"], out, check=False) == 2  # R28
        assert not any(p.suffix in (".xml", ".obj", ".stl") for p in repo.rglob("*"))  # R27: nothing copied
    print("adopt_creature selftest: OK")
    return 0


if __name__ == "__main__":
    sys.exit(main())
