# /// script
# requires-python = "==3.12.*"
# dependencies = []
# ///
"""Static CUDA-graph / GPU->CPU sync linter for MuJoCo-Warp hot paths (Item #14).

Scans hot-path functions in `unite_warp_env.py` and `warp_managers.py` via Python AST to
catch accidental host-device synchronization stalls (`.item()`, `.tolist()`, `.cpu()`,
`.numpy()`, or `.nonzero()` inside branchless methods) before they regress training
throughput on RTX 5070 Ti or GCP L4 VMs.

Also validates `unite/speed/runs.jsonl` (when present) so speed ledger rows stay parseable.

    python unite/tools/check_warp_sync.py
"""

from __future__ import annotations

import ast
import json
import sys
from pathlib import Path

TOOLS = Path(__file__).resolve().parent
UNITE = TOOLS.parent
LEDGER = UNITE / "speed" / "runs.jsonl"
ENVELOPE = UNITE / "training-envelope.json"
REQUIRED_NOISE_CHANNELS = ("joint_pos_rel", "joint_vel", "base_ang_vel", "projected_gravity")
PRIVILEGED_FORBIDDEN_NAMES = frozenset({"noise_std", "gyro_bias", "joint_offset", "obs_noise"})

# Methods executed on every control step in WarpEnvPool / managers that must avoid host-device syncs
SYNC_FORBIDDEN_ATTRS = frozenset({"item", "tolist", "cpu", "numpy"})
HOT_PATH_TARGETS: dict[str, set[str]] = {
    "unite_warp_env.py": {"apply_action", "_push", "outcome", "build_obs", "privileged", "step_tensor"},
    "warp_managers.py": {"compute", "apply"},
}
# Subset of hot-path methods that must remain 100% branchless (no .nonzero() stream sync)
BRANCHLESS_TARGETS: dict[str, set[str]] = {
    "unite_warp_env.py": {"apply_action", "_push", "outcome", "build_obs", "privileged"},
    "warp_managers.py": {"compute", "apply"},
}
ALLOW_MARKER = "warp-sync-ok"


def scan_file(path: Path, hot_funcs: set[str], branchless_funcs: set[str]) -> list[str]:
    text = path.read_text(encoding="utf-8")
    lines = text.splitlines()
    tree = ast.parse(text, filename=str(path))
    findings: list[str] = []

    for node in ast.walk(tree):
        if not isinstance(node, ast.FunctionDef) or node.name not in hot_funcs:
            continue
        is_branchless = node.name in branchless_funcs
        for sub in ast.walk(node):
            if not isinstance(sub, ast.Call) or not isinstance(sub.func, ast.Attribute):
                continue
            attr = sub.func.attr
            lineno = getattr(sub, "lineno", 0)
            src_line = lines[lineno - 1] if 1 <= lineno <= len(lines) else ""
            if ALLOW_MARKER in src_line:
                continue
            if attr in SYNC_FORBIDDEN_ATTRS:
                findings.append(
                    f"{path.name}:{lineno} ({node.name}): forbidden host-device sync `.{attr}()` in Warp hot path"
                )
            elif is_branchless and attr == "nonzero":
                findings.append(
                    f"{path.name}:{lineno} ({node.name}): `.nonzero()` forces CUDA sync in branchless method "
                    f"(use torch.where mask instead)"
                )
    return findings


def check_speed_ledger() -> tuple[list[str], int]:
    if not LEDGER.is_file():
        return [], 0
    errs: list[str] = []
    count = 0
    for idx, raw in enumerate(LEDGER.read_text(encoding="utf-8").splitlines(), 1):
        line = raw.strip()
        if not line:
            continue
        try:
            row = json.loads(line)
        except ValueError as exc:
            errs.append(f"{LEDGER.name}:{idx}: invalid JSON ({exc})")
            continue
        if not isinstance(row, dict) or not row.get("run_id") or "steps_per_s" not in row:
            errs.append(f"{LEDGER.name}:{idx}: missing required keys (run_id, steps_per_s)")
            continue
        count += 1
    return errs, count


def check_privileged_channel_isolation() -> list[str]:
    """Item #11 contract guard: verify actor noise channels exist and never leak into critic privileged()."""
    errs: list[str] = []
    if ENVELOPE.is_file():
        env_def = json.loads(ENVELOPE.read_text(encoding="utf-8"))
        noise = env_def.get("obs_noise_min_std") or {}
        for ch in REQUIRED_NOISE_CHANNELS:
            if float(noise.get(ch, 0.0)) <= 0.0:
                errs.append(f"training-envelope.json: obs_noise_min_std.{ch} must be > 0")
        lat = (env_def.get("randomisation_min") or {}).get("action_latency_ms") or [0.0, 0.0]
        if float(lat[1]) < 20.0:
            errs.append(f"training-envelope.json: action_latency_ms max {lat[1]} < 20 ms")

    warp_path = TOOLS / "unite_warp_env.py"
    if not warp_path.is_file():
        return errs
    src = warp_path.read_text(encoding="utf-8")
    tree = ast.parse(src, filename=str(warp_path))
    funcs = {n.name: n for n in ast.walk(tree) if isinstance(n, ast.FunctionDef)}

    bo = funcs.get("build_obs")
    if bo is None:
        errs.append("unite_warp_env.py: missing build_obs()")
    else:
        bo_src = ast.get_source_segment(src, bo) or ""
        for ch in REQUIRED_NOISE_CHANNELS:
            if f'"{ch}"' not in bo_src and f"'{ch}'" not in bo_src:
                errs.append(f"unite_warp_env.py:build_obs missing noise channel '{ch}'")

    priv = funcs.get("privileged")
    if priv is None:
        errs.append("unite_warp_env.py: missing privileged()")
    else:
        for node in ast.walk(priv):
            if isinstance(node, ast.Name) and node.id in PRIVILEGED_FORBIDDEN_NAMES:
                errs.append(
                    f"unite_warp_env.py:{node.lineno} (privileged): noisy sensor symbol '{node.id}' "
                    f"must not contaminate clean critic privileged() channel"
                )
            elif isinstance(node, ast.Attribute) and node.attr in PRIVILEGED_FORBIDDEN_NAMES:
                errs.append(
                    f"unite_warp_env.py:{node.lineno} (privileged): noisy sensor attr '.{node.attr}' "
                    f"must not contaminate clean critic privileged() channel"
                )
    return errs


def main() -> int:
    all_findings: list[str] = []
    scanned = 0
    for fname, hot_funcs in HOT_PATH_TARGETS.items():
        fpath = TOOLS / fname
        if not fpath.is_file():
            all_findings.append(f"missing expected Warp module: {fpath}")
            continue
        scanned += 1
        all_findings.extend(scan_file(fpath, hot_funcs, BRANCHLESS_TARGETS.get(fname, set())))

    ledger_errs, ledger_rows = check_speed_ledger()
    all_findings.extend(ledger_errs)
    all_findings.extend(check_privileged_channel_isolation())

    if all_findings:
        for f in all_findings:
            print(f"FAIL {f}", file=sys.stderr)
        return 1
    print(
        f"WARP SYNC & PRIV-CHANNEL LINT OK "
        f"(scanned={scanned} modules, speed_ledger={ledger_rows} runs, 4/4 noisy actor channels isolated)"
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
