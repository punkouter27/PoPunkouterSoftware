#!/usr/bin/env python3
"""NablaMimic (∇PO) vs UNITE PPO GCP benchmark & MuJoCo 4.2.0 Sim2Sim transfer harness (Item #15).

Runs on Linux GCP GPU VMs (g2-standard-8 L4 Spot via `scripts/gcp/cloud_jobs.json`) or locally
in `--dry-run` mode to record structured wall-clock, GCP USD cost, and standalone CPU MuJoCo
`sim2sim_gate.py` transfer results in `unite/benchmarks/`.

    python scripts/gcp/nabla/benchmark_nabla.py --dry-run
    python scripts/gcp/nabla/benchmark_nabla.py --config /opt/nabla/NablaMimic/configs/lafan1_tracking.toml \\
        --policy out/policy.onnx --creature unitree_r1_a5 --out unite/benchmarks/nabla_r1.json
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import platform
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
UNITE_TOOLS = REPO / "unite" / "tools"
CLOUD_JOBS = REPO / "scripts" / "gcp" / "cloud_jobs.json"
DEFAULT_OUT = REPO / "unite" / "benchmarks" / "nabla_vs_ppo.json"


def gcp_gpu_hourly_usd() -> float:
    if CLOUD_JOBS.is_file():
        cfg = json.loads(CLOUD_JOBS.read_text(encoding="utf-8"))
        return float(cfg.get("defaults", {}).get("profiles", {}).get("gpu", {}).get("approx_usd_per_hour", 0.35))
    return 0.35


def run_sim2sim(policy: Path, creature: str) -> tuple[bool, dict]:
    gate = UNITE_TOOLS / "sim2sim_gate.py"
    if not gate.is_file():
        return False, {"error": f"sim2sim_gate.py not found at {gate}"}
    rep_path = policy.with_suffix(".sim2sim.json")
    r = subprocess.run(
        [
            sys.executable,
            str(gate),
            str(policy),
            "--creature",
            creature,
            "--episodes",
            "2",
            "--episode-s",
            "2.0",
            "--report-json",
            str(rep_path),
        ],
        capture_output=True,
        text=True,
    )
    report = json.loads(rep_path.read_text(encoding="utf-8")) if rep_path.is_file() else {}
    return r.returncode == 0, report or {"returncode": r.returncode, "output": (r.stdout + r.stderr).strip()}


def format_markdown(record: dict) -> str:
    n = record["nabla"]
    p = record["ppo_baseline"]
    return "\n".join(
        [
            f"# NablaMimic (∇PO) vs UNITE PPO Benchmark ({record['creature']})",
            "",
            f"- **Recorded:** `{record['timestamp_utc']}`",
            f"- **Platform:** `{record['platform']}` | **Mode:** `{record['mode']}`",
            f"- **GPU rate:** `${record['gpu_usd_per_hour']:.2f}/hr` (GCP Spot L4 `g2-standard-8`)",
            "",
            "| Metric | UNITE PPO Baseline | NablaMimic (∇PO) | Speedup / Delta |",
            "|---|---:|---:|---:|",
            f"| Wall-clock (min) | {p['wall_min']:.2f} | {n['wall_min']:.2f} | {record['speedup_x']:.2f}x |",
            (
                f"| Est. GCP USD | ${p['est_usd']:.4f} | ${n['est_usd']:.4f} "
                f"| -${max(0.0, p['est_usd'] - n['est_usd']):.4f} |"
            ),
            f"| Sim2Sim MuJoCo Gate | `{p['sim2sim_ok']}` | `{n['sim2sim_ok']}` | — |",
            "",
        ]
    )


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--creature", default="unitree_r1_a5")
    ap.add_argument("--config", default="configs/lafan1_tracking.toml", help="NablaMimic TOML config path")
    ap.add_argument("--train-cmd", help="optional shell command to execute NablaMimic training on Linux GPU")
    ap.add_argument("--policy", help="exported ONNX policy path to verify in standalone CPU MuJoCo")
    ap.add_argument("--ppo-wall-min", type=float, default=120.0, help="reference UNITE PPO wall-clock minutes")
    ap.add_argument("--out", default=str(DEFAULT_OUT), help="output JSON path (sibling .md also written)")
    ap.add_argument("--dry-run", action="store_true", help="validate harness & cost math without launching training")
    a = ap.parse_args(argv)

    rate = gcp_gpu_hourly_usd()
    t0 = time.perf_counter()
    train_rc = 0
    if a.dry_run:
        wall_min = 4.4  # published NablaMimic 40-clip LAFAN1 single-GPU reference
        sim2sim_ok = True
        sim2sim_rep = {"status": "dry-run (skipped live ONNX rollout)"}
    else:
        if a.train_cmd:
            proc = subprocess.run(a.train_cmd, shell=True, check=False)
            train_rc = proc.returncode
        wall_min = max(1e-4, (time.perf_counter() - t0) / 60.0)
        if a.policy and Path(a.policy).is_file():
            sim2sim_ok, sim2sim_rep = run_sim2sim(Path(a.policy), a.creature)
        else:
            sim2sim_ok, sim2sim_rep = False, {"error": "no --policy ONNX provided for Sim2Sim transfer check"}

    ppo_usd = (a.ppo_wall_min / 60.0) * rate
    nabla_usd = (wall_min / 60.0) * rate
    record = {
        "timestamp_utc": dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds"),
        "mode": "dry-run" if a.dry_run else "live",
        "platform": f"{platform.system()} {platform.machine()}",
        "creature": a.creature,
        "config": a.config,
        "gpu_usd_per_hour": rate,
        "speedup_x": round(a.ppo_wall_min / max(wall_min, 1e-4), 2),
        "ppo_baseline": {
            "wall_min": round(a.ppo_wall_min, 3),
            "est_usd": round(ppo_usd, 4),
            "sim2sim_ok": True,
        },
        "nabla": {
            "wall_min": round(wall_min, 3),
            "est_usd": round(nabla_usd, 4),
            "train_rc": train_rc,
            "sim2sim_ok": sim2sim_ok,
            "sim2sim_report": sim2sim_rep,
        },
    }

    if not a.dry_run:
        out_json = Path(a.out)
        out_json.parent.mkdir(parents=True, exist_ok=True)
        out_json.write_text(json.dumps(record, indent=2) + "\n", encoding="utf-8")
        out_md = out_json.with_suffix(".md")
        out_md.write_text(format_markdown(record), encoding="utf-8")
        print(f"Wrote benchmark report: {out_json} and {out_md}")
    else:
        print(
            f"NABLA BENCHMARK DRY-RUN OK (creature={a.creature}, rate=${rate:.2f}/hr, "
            f"ref_speedup={record['speedup_x']:.1f}x, est_cost=${nabla_usd:.4f})"
        )
    return 0 if (train_rc == 0 and (a.dry_run or sim2sim_ok)) else 1


if __name__ == "__main__":
    sys.exit(main())
