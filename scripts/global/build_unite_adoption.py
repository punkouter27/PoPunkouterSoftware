"""The `adoption` crawler step: UNITE adoption per repo, written to App_Data/global/unite_adoption.json.

Owner rule (2026-12-01 / R52): UNITE applies only to the Unreal apps (repos ending in `Unreal`) and `PoRobotTrain`.
Unity apps (`PoFootball`, `PoSoccer`, `PoSumo`, `PoBox`, `PoOlympic`) and other Po apps do not use UNITE at all —
neither as trainers nor as consumers — and keep their own training. The checks follow docs/unite/RULES.md section 5
(Parts 1-5) and section 8 ("Done means"). Every sibling `Po*` folder in the workspace is read, never written; this repo
(the home of UNITE, it trains nothing) is left out.

Files are the repo's tracked files (`git ls-files`, git's own path casing); a folder that is not a git repo is
walked instead. Only source files (.py .cs .h .hpp .cpp .ps1, at most 2 MB, outside engine/vendor folders such as
Library, Plugins, Packages, ThirdParty, .venv) are read for content. A file "speaks UNITE" when it names
`docs/unite`, `contracts.lock.json` or `interface_sha256` (Interface Sha in C++/C#): a repo's own unrelated
`contract.json` (PoOlympic's Unity contract, say) does not count. Test files are paths with a `test`/`tests` folder
or a test_*.py / *_test.py / *Tests.cs / *Tests.cpp name.

The checks (each carries the file it found as `evidence`, or null, and a plain `detail`):

  lock             Part 1: `contracts.lock.json` at the repo root. ok only when every creature in it resolves to
                   docs/unite/creatures/<id>/contract.json and its interface, morphology and physics hashes equal that
                   contract's `hashes` (three lock shapes are read: v2 `creatures[].hashes`, `creatures[]` with flat
                   hash keys, and v1 `creature` + `hashes`).
  loader           Part 1: a non-test source file that reads `contract.json` or `contracts.lock.json` and speaks UNITE.
                   Files named like a loader (contract.py, *Contract*.h/.cs/.cpp), then generators (gen_constants.py,
                   pin_contract.py), are preferred as evidence; a guest-creature loader (r1_guest.py) also counts.
  export_guard     Part 2 step 5: a non-test file that exports ONNX (name contains `export`, or the text calls
                   `torch.onnx.export`) and runs `verify_policy` or `policy_guard`, or (export-named) compares
                   `interface_sha256` and aborts (raise / sys.exit / SystemExit). The heuristic sees the reference,
                   not that the abort really fires; the repo's own tests prove that.
  runtime_refusal  Part 3: a non-test source file that reads a sidecar, compares the interface hash and refuses
                   (`refus` / `incompatible` / `mismatch` in the text), plus a test file that names that file's stem
                   and also talks about refusal or mismatch. ok needs both; `extra` holds the test. A runtime file is
                   preferred over the contract loader module when both compare hashes.
  legacy_registry  Part 5 step 1: `agents/registry.json` tracked.
  r24_line         Part 5 step 3: a training entrypoint (the queue page's trainer names: train*.py, ppo.py, gpu_ppo.py,
                   queue runners) with a line tagged `R24`, a print/log of a `banner(`, or a print/log line naming
                   the contract and the interface and a sha/hash.

Brains: rows of docs/unite/brains.json whose `app` is the repo, and how many of them are portable (informational,
not a check).

Classes:
  no RL          not in UNITE scope and has no trainer, no tracked .onnx, no lock and no brains in the store.
  out of scope   Unity or other non-UNITE RL repo (not an `*Unreal` app and not `PoRobotTrain`; RULES.md §5 & R52).
                 All UNITE checks are "n/a" and the repo is not counted in UNITE adoption totals.
  UNITE native   in UNITE scope and every applicable check ok.
  adopting       in UNITE scope and at least one applicable check ok.
  not started    in UNITE scope and no check ok.
`on_unite` is true only for UNITE native repos.
"""

from __future__ import annotations

import datetime as dt
import json
import os
import re
import subprocess
from pathlib import Path

import station_common as sc

UNITE = sc.REPO / "docs" / "unite"
OUT_NAME = "unite_adoption.json"

SOURCE_EXT = {".py", ".cs", ".h", ".hpp", ".cpp", ".ps1"}
MAX_BYTES = 2 * 1024 * 1024
SKIP_PARTS = {
    ".git", ".venv", "venv", "node_modules", "__pycache__", "site-packages", "Library", "Temp", "obj", "Obj", "bin",
    "Binaries", "Intermediate", "Saved", "DerivedDataCache", "Plugins", "Packages", "ThirdParty", "third_party",
    "vendor", "external", "Logs", "UserSettings", "Build", "Builds", ".pytest_cache", ".ruff_cache",
}
WALK_DEPTH = 8

CHECKS = (
    ("lock", "Lock file", "Part 1", "contracts.lock.json at the root, hashes equal the current contract"),
    ("loader", "Contract loader", "Part 1", "one module reads the UNITE contract"),
    ("export_guard", "Export guard", "Part 2", "the ONNX export runs verify_policy / the policy guard"),
    ("runtime_refusal", "Runtime refusal", "Part 3", "the loader refuses a sidecar mismatch, with a test"),
    ("legacy_registry", "Legacy registry", "Part 5", "agents/registry.json lists the old brains"),
    ("r24_line", "R24 line", "Part 5", "training prints the contract and interface hash"),
)
HASH_KEYS = ("interface_sha256", "morphology_sha256", "physics_sha256")

_UNITE_TOKENS = ("docs/unite", "contracts.lock.json", "interface_sha256", "interfacesha")
_LOADER_NAME = re.compile(r"^contracts?(_loader)?\.py$|contract.*\.(h|hpp|cs|cpp)$", re.I)
_GENERATOR_NAME = re.compile(r"^gen_constants\.py$|^pin_contract\.py$|^gen_unite\w*\.py$", re.I)
_REFUSE = re.compile(r"refus|incompatible|mismatch", re.I)
_ABORT = re.compile(r"\braise\b|sys\.exit|SystemExit", re.I)
_PRINT = re.compile(r"\b(print|log|logger\.\w+|logging\.\w+|Write-Host|echo|UE_LOG)\b", re.I)
_R24 = re.compile(r"\bR24\b")


# ─── Files ─────────────────────────────────────────────────────────────────


def repo_files(repo_dir: Path) -> list[str]:
    """Tracked files, git's casing; a depth-limited walk when the folder is not a git repo."""
    try:
        out = subprocess.run(["git", "-C", str(repo_dir), "ls-files"], capture_output=True, text=True,
                             encoding="utf-8", errors="replace", timeout=120)
        if out.returncode == 0 and (repo_dir / ".git").exists():
            return [line for line in out.stdout.splitlines() if line]
    except (OSError, subprocess.SubprocessError):
        pass
    files = []
    for root, dirs, names in os.walk(repo_dir):
        rel_root = Path(root).relative_to(repo_dir)
        # Packages stays: a Unity repo's Packages/com.unity.ml-agents is the ML-Agents signal.
        dirs[:] = [] if len(rel_root.parts) >= WALK_DEPTH else [
            d for d in dirs if d not in SKIP_PARTS or d == "Packages"]
        files += [(rel_root / name).as_posix() for name in names]
    return files


def is_test(rel: str) -> bool:
    parts = rel.lower().split("/")
    name = parts[-1]
    return (any(p in ("test", "tests") or p.endswith(".tests") for p in parts[:-1])
            or name.startswith("test_") or name.endswith("_test.py")
            or name.endswith("tests.cs") or name.endswith("tests.cpp") or name.endswith("test.cpp"))


class Repo:
    """One repo's tracked files and a lazy, cached reader for its source files."""

    def __init__(self, path: Path, files: list[str] | None = None):
        self.path = path
        self.name = path.name
        self.files = files if files is not None else repo_files(path)
        self._text: dict[str, str] = {}
        self.sources = [f for f in self.files if Path(f).suffix.lower() in SOURCE_EXT
                        and not SKIP_PARTS.intersection(f.split("/")[:-1])]

    def text(self, rel: str) -> str:
        if rel not in self._text:
            path = self.path / rel
            try:
                self._text[rel] = path.read_text(encoding="utf-8", errors="replace") \
                    if path.stat().st_size <= MAX_BYTES else ""
            except OSError:
                self._text[rel] = ""
        return self._text[rel]

    def find(self, name: str) -> str | None:
        """A tracked file by repo-relative path, ignoring case (Windows folders are case-insensitive)."""
        low = name.lower()
        return next((f for f in self.files if f.lower() == low), None)


def speaks_unite(text: str) -> bool:
    low = text.lower().replace("\\", "/")
    return any(token in low for token in _UNITE_TOKENS)


# ─── Checks ────────────────────────────────────────────────────────────────


def _check(cid: str, ok: bool, evidence: str | None, detail: str, extra: list[str] | None = None,
           applies: bool = True) -> dict:
    label, part, meaning = next((lb, p, m) for c, lb, p, m in CHECKS if c == cid)
    return {"id": cid, "label": label, "part": part, "meaning": meaning, "applies": applies, "ok": bool(ok and applies),
            "evidence": evidence, "extra": extra or [], "detail": detail}


def _lock_entries(lock: dict) -> list[dict]:
    """[{id, hashes}] from any of the three lock shapes."""
    rows = []
    if isinstance(lock.get("creatures"), list):
        for c in lock["creatures"]:
            if isinstance(c, dict):
                hashes = c.get("hashes") if isinstance(c.get("hashes"), dict) else c
                rows.append({"id": str(c.get("id") or ""), "hashes": hashes})
    elif lock.get("creature"):
        hashes = lock.get("hashes") if isinstance(lock.get("hashes"), dict) else lock
        rows.append({"id": str(lock["creature"]), "hashes": hashes})
    return rows


def check_lock(repo: Repo, unite_dir: Path) -> dict:
    rel = repo.find("contracts.lock.json")
    if rel is None:
        return _check("lock", False, None, "no contracts.lock.json at the repo root")
    try:
        lock = json.loads((repo.path / rel).read_text(encoding="utf-8-sig"))
    except (OSError, ValueError) as error:
        return _check("lock", False, rel, f"present but unreadable: {error}")
    entries = _lock_entries(lock) if isinstance(lock, dict) else []
    if not entries:
        return _check("lock", False, rel, "present but names no creature")
    notes, ok = [], True
    for entry in entries:
        contract = sc.load_json(unite_dir / "creatures" / entry["id"] / "contract.json", None)
        current = (contract or {}).get("hashes") if isinstance(contract, dict) else None
        if not isinstance(current, dict):
            ok = False
            notes.append(f"{entry['id'] or '?'}: no UNITE contract")
            continue
        stale = [k.removesuffix("_sha256") for k in HASH_KEYS if entry["hashes"].get(k) != current.get(k)]
        if stale:
            ok = False
            notes.append(f"{entry['id']}: {', '.join(stale)} differ (stale lock)")
        else:
            notes.append(f"{entry['id']}: matches")
    return _check("lock", ok, rel, "; ".join(notes))


def _loader_rank(rel: str) -> int:
    name = rel.rsplit("/", 1)[-1]
    return 0 if _LOADER_NAME.search(name) else 1 if _GENERATOR_NAME.search(name) else 2


def check_loader(repo: Repo) -> dict:
    found = []
    for rel in repo.sources:
        if is_test(rel):
            continue
        text = repo.text(rel)
        if ("contract.json" in text or "contracts.lock.json" in text) and speaks_unite(text):
            found.append(rel)
    if not found:
        return _check("loader", False, None, "no source file reads the UNITE contract")
    found.sort(key=lambda r: (_loader_rank(r), len(r), r))
    others = len(found) - 1
    return _check("loader", True, found[0], "reads the UNITE contract" + (f" (+{others} more)" if others else ""))


def check_export_guard(repo: Repo) -> dict:
    found = []
    for rel in repo.sources:
        if is_test(rel) or rel.lower().endswith("policy_guard.py") or rel.lower().endswith("verify_policy.py"):
            continue
        name = rel.rsplit("/", 1)[-1].lower()
        text = repo.text(rel)
        exports = "export" in name or "torch.onnx.export" in text
        if not exports:
            continue
        if "verify_policy" in text or "policy_guard" in text:
            found.append((0 if "export" in name else 1, rel, "export runs verify_policy / the policy guard"))
        elif "export" in name and "interface_sha256" in text and _ABORT.search(text):
            found.append((2, rel, "export compares interface_sha256 and can abort"))
    if not found:
        return _check("export_guard", False, None, "no ONNX export that runs verify_policy or a policy guard")
    found.sort()
    return _check("export_guard", True, found[0][1], found[0][2])


def check_runtime_refusal(repo: Repo) -> dict:
    runtimes = []
    for rel in repo.sources:
        if is_test(rel):
            continue
        text = repo.text(rel)
        low = text.lower()
        if "sidecar" in low and _REFUSE.search(text) and ("interface_sha256" in low or "interfacesha" in low):
            runtimes.append(rel)
    if not runtimes:
        return _check("runtime_refusal", False, None, "no loader that refuses a sidecar mismatch")
    tests = [rel for rel in repo.sources if is_test(rel)]
    # The runtime loader proper before the contract module that also happens to compare hashes.
    for rel in sorted(runtimes, key=lambda r: (_loader_rank(r) < 2, len(r), r)):
        stem = Path(rel).stem.lower()
        for test in tests:
            text = repo.text(test)
            if stem in text.lower() and _REFUSE.search(text):
                return _check("runtime_refusal", True, rel, "refuses a sidecar mismatch; tested", [test])
    return _check("runtime_refusal", False, runtimes[0], "refuses a mismatch, but no test exercises the refusal")


def check_registry(repo: Repo) -> dict:
    rel = repo.find("agents/registry.json")
    if rel is None:
        return _check("legacy_registry", False, None, "no agents/registry.json")
    data = sc.load_json(repo.path / rel, None)
    policies = data.get("policies") if isinstance(data, dict) else None
    count = len(policies) if isinstance(policies, list) else None
    return _check("legacy_registry", True, rel, f"{count} polic{'y' if count == 1 else 'ies'} registered"
                  if count is not None else "present")


def _is_trainer(rel: str) -> bool:
    import build_global_data as bgd  # lazy: build_global_data imports this module

    return bgd._trainer_kind(rel.rsplit("/", 1)[-1]) in ("trainer", "queue runner")


def check_r24(repo: Repo) -> dict:
    trainers = [rel for rel in repo.sources if not is_test(rel) and _is_trainer(rel)]
    for rel in sorted(trainers, key=lambda r: (len(r), r)):
        for line in repo.text(rel).splitlines():
            low = line.lower()
            names_it = "contract" in low and "interface" in low and ("sha" in low or "hash" in low)
            if _R24.search(line) or (_PRINT.search(line) and ("banner(" in low or names_it)):
                return _check("r24_line", True, rel, "the trainer prints the contract / interface line")
    detail = "no trainer prints the contract / interface line" if trainers else "no training entrypoint found"
    return _check("r24_line", False, None, detail)


# ─── Classification ────────────────────────────────────────────────────────


def is_unite_scope(repo_name: str) -> bool:
    """Owner rule (2026-12-01 / R52): only Unreal apps and PoRobotTrain use UNITE."""
    return repo_name == "PoRobotTrain" or repo_name.endswith("Unreal")


def ml_agents_signal(repo: Repo, fleet_repo: dict) -> str | None:
    if any(f.lower().startswith("packages/com.unity.ml-agents/") for f in repo.files):
        return "Packages/com.unity.ml-agents"
    manifest = repo.find("Packages/manifest.json")
    if manifest and "com.unity.ml-agents" in repo.text(manifest):
        return manifest
    if "ml-agents" in str(fleet_repo.get("rl_stack") or "").lower():
        return "fleet crawl: rl_stack"
    return None


def rl_signal(repo: Repo, fleet_repo: dict, brains: dict) -> str | None:
    if fleet_repo.get("is_rl"):
        return "fleet crawl marks it RL"
    if brains["total"]:
        return "brains in the UNITE store"
    if repo.find("contracts.lock.json"):
        return "contracts.lock.json"
    onnx = next((f for f in repo.files if f.lower().endswith(".onnx")), None)
    if onnx:
        return f"tracked {onnx}"
    trainer = next((f for f in repo.sources if not is_test(f) and _is_trainer(f)), None)
    if trainer:
        return f"trainer {trainer}"
    return None


def brain_counts(index: dict, repo: str) -> dict:
    rows = [b for b in (index.get("brains") or []) if isinstance(b, dict) and b.get("app") == repo]
    return {"total": len(rows), "portable": sum(1 for b in rows if b.get("portable"))}


def assess(repo: Repo, unite_dir: Path, fleet_repo: dict, index: dict) -> dict:
    brains = brain_counts(index, repo.name)
    ml_agents = ml_agents_signal(repo, fleet_repo)
    rl = rl_signal(repo, fleet_repo, brains)
    in_scope = is_unite_scope(repo.name)
    checks = [check_lock(repo, unite_dir), check_loader(repo), check_export_guard(repo),
              check_runtime_refusal(repo), check_registry(repo), check_r24(repo)]
    if not in_scope:
        for check in checks:
            check["applies"], check["ok"] = False, False
            check["detail"] = "n/a: Unity / non-Unreal apps do not use UNITE (owner rule)"
    applicable = [c for c in checks if c["applies"]]
    passed = sum(1 for c in applicable if c["ok"])
    if not in_scope:
        if ml_agents:
            klass, reason = "out of scope", f"Unity ML-Agents ({ml_agents}); Unity apps do not use UNITE"
        elif rl is not None:
            klass, reason = "out of scope", f"non-UNITE RL ({rl}); only Unreal apps and PoRobotTrain use UNITE"
        else:
            klass, reason = "no RL", "no trainer, no tracked .onnx, no lock, no brains"
    elif passed == len(applicable):
        klass, reason = "UNITE native", rl or "UNITE app"
    elif passed:
        klass, reason = "adopting", rl or "UNITE app"
    else:
        klass, reason = "not started", rl or "UNITE app"
    return {
        "name": repo.name,
        "class": klass,
        "reason": reason,
        "rl_stack": str(fleet_repo.get("rl_stack") or ""),
        "passed": passed,
        "applicable": len(applicable),
        "on_unite": klass == "UNITE native",
        "brains": brains,
        "checks": checks,
    }


ORDER = {"UNITE native": 0, "adopting": 1, "not started": 2, "out of scope": 3, "no RL": 4}


def build(workspace: Path, unite_dir: Path, fleet: dict, index: dict, skip: str | None = sc.REPO.name) -> dict:
    fleet_repos = fleet.get("repos") if isinstance(fleet.get("repos"), dict) else {}
    rows = []
    for repo_dir in sorted(p for p in workspace.iterdir() if p.is_dir() and p.name.startswith("Po")):
        if repo_dir.name == skip:
            continue
        rows.append(assess(Repo(repo_dir), unite_dir, fleet_repos.get(repo_dir.name) or {}, index))
    rows.sort(key=lambda r: (ORDER[r["class"]], -r["passed"], r["name"].lower()))
    unite_rows = [r for r in rows if r["class"] not in ("no RL", "out of scope")]
    summary = {"rl_repos": len(unite_rows), "on_unite": sum(1 for r in unite_rows if r["on_unite"]), "consumer_only": 0}
    for klass in ORDER:
        summary[klass.replace(" ", "_").lower()] = sum(1 for r in rows if r["class"] == klass)
    return {
        "generated": dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds"),
        "rules": "docs/unite/RULES.md sections 5 and 8",
        "checks": [{"id": c, "label": lb, "part": p, "meaning": m} for c, lb, p, m in CHECKS],
        "summary": summary,
        "repos": rows,
    }


def write(out_dir: Path = sc.OUT) -> Path:
    fleet = sc.load_json(sc.OUT / "fleet.json", {})
    index = sc.load_json(UNITE / "brains.json", {})
    payload = build(sc.WORKSPACE, UNITE, fleet if isinstance(fleet, dict) else {},
                    index if isinstance(index, dict) else {})
    out = out_dir / OUT_NAME
    out.write_text(json.dumps(payload, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    s = payload["summary"]
    print(f"adoption: {s['on_unite']} of {s['rl_repos']} RL repos on UNITE -> {out}")
    for row in payload["repos"]:
        ticks = " ".join(("Y" if c["ok"] else "-" if c["applies"] else ".") for c in row["checks"])
        print(f"  {row['name']:<20} {row['class']:<14} {ticks}  brains {row['brains']['total']}"
              f"/{row['brains']['portable']} portable")
    return out


if __name__ == "__main__":
    write()
