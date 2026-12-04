# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "azure-data-tables>=12.6.0",
#   "azure-identity>=1.19.0",
# ]
# ///
"""Cloud Azure Table Storage sync for UNITE training runs (NO Azurite / NO local emulator).

Always writes to https://stpopunkoutersoftware2.table.core.windows.net (table `UniteBehaviours`)
using Azure CLI / DefaultAzureCredential so every laptop and the live PoPunkouterSoftware site
share the exact same UNITE training history.

Usage:
    uv run docs/unite/tools/unite_cloud_table.py sync docs/unite/behaviour_runs/r1_walk_v6_portable
    uv run docs/unite/tools/unite_cloud_table.py list [--creature unitree_r1_a5]
    uv run docs/unite/tools/unite_cloud_table.py --selftest
"""

from __future__ import annotations

import argparse
import csv
import json
import os
import platform
import re
import sys
from datetime import UTC, datetime
from pathlib import Path

DEFAULT_ENDPOINT = "https://stpopunkoutersoftware2.table.core.windows.net"
DEFAULT_TABLE = "UniteBehaviours"
EMULATOR_MARKERS = ("usedevelopmentstorage=true", "devstoreaccount1", "127.0.0.1", "localhost", "[::1]")


def validate_cloud_endpoint(endpoint: str) -> str:
    """Refuse Azurite / localhost / non-HTTPS endpoints for UNITE training."""
    ep = (endpoint or "").strip().rstrip("/")
    low = ep.lower()
    if not ep:
        raise ValueError("Cloud Table Storage endpoint cannot be empty.")
    if any(m in low for m in EMULATOR_MARKERS):
        raise ValueError(
            f"Refusing local Azurite/emulator endpoint '{ep}': "
            f"UNITE training must use cloud Azure Table Storage ({DEFAULT_ENDPOINT})."
        )
    if not low.startswith("https://") or ".table.core.windows.net" not in low:
        raise ValueError(
            f"Invalid Azure Table Storage cloud endpoint '{ep}' "
            "(expected https://<account>.table.core.windows.net)."
        )
    return ep


def _sanitize_key(raw: str) -> str:
    # Azure Table Storage keys disallow '/', '\\', '#', '?' and control chars.
    return re.sub(r"[/\\#?\x00-\x1f\x7f-\x9f]+", "_", raw).strip() or "unknown"


def _behaviour_partition(creature: str, skill: str) -> str:
    short = "r1" if creature == "unitree_r1_a5" else creature
    return _sanitize_key(f"{short}_{skill}")


def _last_train_log_metrics(log_path: Path) -> tuple[float, float]:
    if not log_path.is_file():
        return 0.0, 0.0
    last = None
    with log_path.open("r", encoding="utf-8", newline="") as fh:
        for row in csv.DictReader(fh):
            last = row
    if not last:
        return 0.0, 0.0
    return float(last.get("mean_return") or 0.0), float(last.get("mean_ep_len_s") or 0.0)


def build_run_entity(run_dir: Path) -> dict[str, object]:
    run_dir = Path(run_dir).resolve()
    card_path = run_dir / "policy.training.json"
    sidecar_path = run_dir / "policy.json"
    if not card_path.is_file() or not sidecar_path.is_file():
        raise FileNotFoundError(f"Run folder {run_dir} must contain policy.training.json and policy.json")

    card = json.loads(card_path.read_text(encoding="utf-8"))
    sidecar = json.loads(sidecar_path.read_text(encoding="utf-8"))
    creature = str(card["creature"])
    skill_obj = card.get("skill") or {}
    skill = str(skill_obj.get("name") or "walk")
    app = str(skill_obj.get("app") or "UNITE")
    corners = (card.get("eval") or {}).get("corners") or {}
    passed = sum(1 for v in corners.values() if isinstance(v, dict) and v.get("pass") is True)
    total = len(corners)
    push = corners.get("push") or {}
    mean_ret, mean_ep_s = _last_train_log_metrics(run_dir / "train_log.csv")
    trainer = card.get("trainer") or {}
    backend = trainer.get("backend") or {}

    return {
        "PartitionKey": _behaviour_partition(creature, skill),
        "RowKey": _sanitize_key(f"run-{run_dir.name}"),
        "Kind": "unite_training_run",
        "RunId": run_dir.name,
        "Creature": creature,
        "Skill": skill,
        "App": app,
        "Tier": str(card.get("tier") or "smoke"),
        "Portable": bool(sidecar.get("portable", False)),
        "AllCornersPass": bool(total > 0 and passed == total),
        "PassedCorners": int(passed),
        "TotalCorners": int(total),
        "EnvSteps": int(trainer.get("env_steps") or 0),
        "WallSec": float(trainer.get("wall_s") or 0.0),
        "Backend": str(backend.get("name") or "cpu"),
        "Gpu": str(backend.get("gpu") or ""),
        "Mujoco": str(trainer.get("mujoco") or ""),
        "PolicySha256": str(sidecar.get("policy_sha256") or ""),
        "InterfaceSha256": str(sidecar.get("interface_sha256") or ""),
        "MorphologySha256": str(sidecar.get("morphology_sha256") or ""),
        "PhysicsSha256": str(sidecar.get("physics_sha256") or ""),
        "MeanReturn": round(mean_ret, 3),
        "MeanEpLenSec": round(mean_ep_s, 3),
        "PushFallsPerMin": float(push.get("falls_per_min", -1.0)),
        "PushTorqueFrac": float(push.get("peak_torque_frac", -1.0)),
        "PushLimitHitsPerMin": float(push.get("joint_limit_hits_per_min", -1.0)),
        "Machine": platform.node(),
        "RunPath": str(run_dir),
        "UpdatedUtc": datetime.now(UTC).isoformat(),
    }


def _table_client(endpoint: str, table_name: str):
    from azure.data.tables import TableServiceClient
    from azure.identity import DefaultAzureCredential

    ep = validate_cloud_endpoint(endpoint)
    svc = TableServiceClient(endpoint=ep, credential=DefaultAzureCredential())
    tc = svc.get_table_client(table_name)
    svc.create_table_if_not_exists(table_name)
    return tc


def sync_run(run_dir: Path, *, endpoint: str = DEFAULT_ENDPOINT, table_name: str = DEFAULT_TABLE) -> dict[str, object]:
    entity = build_run_entity(run_dir)
    tc = _table_client(endpoint, table_name)
    tc.upsert_entity(entity=entity)
    print(
        f"[UNITE CLOUD TABLE] synced {entity['PartitionKey']}/{entity['RowKey']} -> "
        f"{validate_cloud_endpoint(endpoint)}/{table_name} "
        f"(tier={entity['Tier']}, corners={entity['PassedCorners']}/{entity['TotalCorners']}, "
        f"portable={entity['Portable']})"
    )
    return entity


def list_runs(
    *, creature: str | None = None, endpoint: str = DEFAULT_ENDPOINT, table_name: str = DEFAULT_TABLE
) -> list[dict]:
    tc = _table_client(endpoint, table_name)
    rows = []
    for ent in tc.query_entities("Kind eq 'unite_training_run'"):
        if creature and ent.get("Creature") != creature:
            continue
        rows.append(dict(ent))
    rows.sort(key=lambda r: (str(r.get("Creature")), str(r.get("UpdatedUtc"))), reverse=True)
    for r in rows:
        print(
            f"{r.get('PartitionKey'):<16} {r.get('RowKey'):<32} tier={r.get('Tier'):<7} "
            f"corners={r.get('PassedCorners')}/{r.get('TotalCorners')} portable={r.get('Portable')} "
            f"push_falls={r.get('PushFallsPerMin')} machine={r.get('Machine')}"
        )
    print(f"TOTAL_CLOUD_RUNS={len(rows)}")
    return rows


def selftest() -> int:
    for bad in (
        "UseDevelopmentStorage=true",
        "http://127.0.0.1:10002/devstoreaccount1",
        "http://localhost:10002/devstoreaccount1",
        "https://localhost/UniteBehaviours",
        "",
    ):
        try:
            validate_cloud_endpoint(bad)
        except ValueError:
            continue
        raise AssertionError(f"Expected emulator endpoint to be rejected: {bad!r}")
    assert validate_cloud_endpoint(DEFAULT_ENDPOINT + "/") == DEFAULT_ENDPOINT
    print("UNITE_CLOUD_TABLE_SELFTEST_OK")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--endpoint", default=os.environ.get("UNITE_TABLE_ENDPOINT", DEFAULT_ENDPOINT))
    ap.add_argument("--table", default=os.environ.get("UNITE_TABLE_NAME", DEFAULT_TABLE))
    ap.add_argument("--selftest", action="store_true")
    sub = ap.add_subparsers(dest="cmd")

    p_sync = sub.add_parser("sync", help="Upsert one or more behaviour_runs folders into cloud Table Storage")
    p_sync.add_argument("run_dirs", nargs="+", type=Path)

    p_list = sub.add_parser("list", help="List UNITE training runs stored in cloud Table Storage")
    p_list.add_argument("--creature", default=None)

    args = ap.parse_args()
    if args.selftest:
        return selftest()
    if args.cmd == "sync":
        for d in args.run_dirs:
            sync_run(d, endpoint=args.endpoint, table_name=args.table)
        return 0
    if args.cmd == "list":
        list_runs(creature=args.creature, endpoint=args.endpoint, table_name=args.table)
        return 0
    ap.print_help()
    return 2


if __name__ == "__main__":
    sys.exit(main())
