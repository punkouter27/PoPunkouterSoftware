"""Refresh App_Data/global/cloud_credits.json from BigQuery billing export and live Colab CLI.

Reads the existing snapshot to preserve grant metadata (plan name, credit expiry dates, original amounts),
queries `po-rl-training-7106.billing_export` (`gcp_billing_export_v1_*`) via `bq` once Google populates it
(~24h after enabling export), and updates `colabSnapshotBalanceCu` from `scripts/gcp/colab_cli_bridge.py`.

Usage:
    python scripts/global/refresh_cloud_credits.py
    python scripts/global/refresh_cloud_credits.py --dry-run
    python scripts/global/refresh_cloud_credits.py --no-colab
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
SNAPSHOT = REPO / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global" / "cloud_credits.json"
COLAB_BRIDGE = REPO / "scripts" / "gcp" / "colab_cli_bridge.py"
DEFAULT_DATASET = "po-rl-training-7106.billing_export"


def find_bq() -> str | None:
    found = shutil.which("bq") or shutil.which("bq.cmd")
    if found:
        return found
    candidate = Path(os.environ.get("LOCALAPPDATA", "")) / "Google" / "Cloud SDK" / "google-cloud-sdk" / "bin" / "bq.cmd"
    return str(candidate) if candidate.is_file() else None


def find_billing_table(bq: str, project: str, dataset: str) -> str | None:
    cmd = [bq, "ls", "--format=json", f"{project}:{dataset}"]
    r = subprocess.run(cmd, capture_output=True, text=True, timeout=30)
    if r.returncode != 0 or not r.stdout.strip():
        return None
    try:
        tables = json.loads(r.stdout)
    except json.JSONDecodeError:
        return None
    # Prefer Standard usage cost table (gcp_billing_export_v1_*), not resource-level detailed table.
    std = [
        t["tableReference"]["tableId"]
        for t in tables
        if isinstance(t, dict)
        and str(t.get("tableReference", {}).get("tableId", "")).startswith("gcp_billing_export_v1_")
    ]
    return sorted(std)[0] if std else None


def bq_query(bq: str, project: str, sql: str) -> list[dict] | None:
    cmd = [bq, "query", f"--project_id={project}", "--use_legacy_sql=false", "--format=json", sql]
    r = subprocess.run(cmd, capture_output=True, text=True, timeout=60)
    if r.returncode != 0:
        print(f"bq query failed: {r.stderr.strip() or r.stdout.strip()}", file=sys.stderr)
        return None
    out = r.stdout.strip()
    if not out:
        return []
    try:
        return json.loads(out)
    except json.JSONDecodeError:
        return None


def month_bounds(now: dt.datetime) -> tuple[str, str, str, str]:
    cur_ym = now.strftime("%Y%m")
    cur_label = now.strftime("%b %Y")
    prev_dt = (now.replace(day=1) - dt.timedelta(days=1))
    prev_ym = prev_dt.strftime("%Y%m")
    prev_label = prev_dt.strftime("%b %Y")
    return cur_ym, cur_label, prev_ym, prev_label


def probe_colab_balance() -> float | None:
    if not COLAB_BRIDGE.is_file():
        return None
    try:
        r = subprocess.run(
            [sys.executable, str(COLAB_BRIDGE), "usage", "--json"],
            cwd=str(REPO),
            capture_output=True,
            text=True,
            timeout=20,
        )
    except (OSError, subprocess.SubprocessError):
        return None
    lines = [ln.strip() for ln in r.stdout.splitlines() if ln.strip().startswith("{")]
    if not lines:
        return None
    try:
        data = json.loads(lines[-1])
    except json.JSONDecodeError:
        return None
    if data.get("authenticated") and isinstance(data.get("balance_cu"), (int, float)):
        return round(float(data["balance_cu"]), 2)
    return None


def match_credit_name(existing_name: str, bq_credit_name: str) -> bool:
    en = existing_name.lower()
    bn = bq_credit_name.lower()
    if en in bn or bn in en:
        return True
    if "gdp" in en and "developer program" in bn:
        return True
    return False


def refresh(dry_run: bool = False, include_colab: bool = True) -> int:
    if not SNAPSHOT.is_file():
        print(f"Missing snapshot file: {SNAPSHOT}", file=sys.stderr)
        return 1

    data = json.loads(SNAPSHOT.read_text(encoding="utf-8"))
    ds_full = str(data.get("bigQueryDataset") or DEFAULT_DATASET)
    if "." not in ds_full:
        print(f"Invalid bigQueryDataset value: {ds_full}", file=sys.stderr)
        return 1
    project, dataset = ds_full.split(".", 1)

    now = dt.datetime.now(dt.timezone.utc)
    cur_ym, cur_label, prev_ym, prev_label = month_bounds(now)
    changed = False

    bq = find_bq()
    if not bq:
        print("bq CLI not found; skipping BigQuery refresh.", file=sys.stderr)
    else:
        table = find_billing_table(bq, project, dataset)
        if not table:
            print(
                f"No gcp_billing_export_v1_* table in {project}.{dataset} yet "
                "(Google populates it within ~24h after enabling export); keeping existing GCP numbers."
            )
        else:
            full_table = f"`{project}.{dataset}.{table}`"
            months_sql = (
                "SELECT invoice.month AS ym, "
                "ROUND(SUM(cost), 2) AS gross_usd, "
                "ROUND(SUM((SELECT IFNULL(SUM(c.amount), 0) FROM UNNEST(credits) c)), 2) AS credits_usd "
                f"FROM {full_table} "
                f"WHERE invoice.month IN ('{cur_ym}', '{prev_ym}') "
                "GROUP BY ym"
            )
            rows = bq_query(bq, project, months_sql)
            if rows is not None:
                by_ym = {str(r.get("ym")): r for r in rows}
                if cur_ym in by_ym:
                    gross = float(by_ym[cur_ym].get("gross_usd") or 0.0)
                    creds = float(by_ym[cur_ym].get("credits_usd") or 0.0)
                    data["monthLabel"] = cur_label
                    data["monthGrossUsd"] = round(gross, 2)
                    data["monthCreditsAppliedUsd"] = round(abs(creds), 2)
                    data["monthNetUsd"] = round(max(0.0, gross + creds), 2)
                    changed = True
                if prev_ym in by_ym:
                    gross_p = float(by_ym[prev_ym].get("gross_usd") or 0.0)
                    creds_p = float(by_ym[prev_ym].get("credits_usd") or 0.0)
                    data["previousMonthLabel"] = prev_label
                    data["previousMonthInvoiceUsd"] = round(max(0.0, gross_p + creds_p), 2)
                    changed = True

            credits_sql = (
                "SELECT c.name AS name, ROUND(ABS(SUM(c.amount)), 2) AS used_usd "
                f"FROM {full_table}, UNNEST(credits) c "
                "GROUP BY c.name"
            )
            crows = bq_query(bq, project, credits_sql)
            if crows:
                for entry in data.get("credits", []):
                    ename = str(entry.get("name") or "")
                    matched = sum(
                        float(r.get("used_usd") or 0.0)
                        for r in crows
                        if match_credit_name(ename, str(r.get("name") or ""))
                    )
                    if matched > 0:
                        orig = float(entry.get("originalUsd") or 0.0)
                        entry["usedUsd"] = round(min(orig, matched) if orig > 0 else matched, 2)
                        entry["remainingUsd"] = round(max(0.0, orig - entry["usedUsd"]), 2)
                        changed = True

            if changed:
                data["fetchedAt"] = now.strftime("%Y-%m-%dT%H:%M:%SZ")
                data["source"] = f"BigQuery ({project}.{dataset}.{table})"

    if include_colab:
        bal = probe_colab_balance()
        if bal is not None:
            data["colabSnapshotBalanceCu"] = bal
            changed = True
            print(f"Colab balance updated: {bal:.2f} CU")
        else:
            print("Colab balance probe unavailable; keeping existing snapshot value.")

    if not changed:
        print("No updates applied.")
        return 0

    rendered = json.dumps(data, indent=2) + "\n"
    if dry_run:
        print("--- DRY RUN ---")
        print(rendered, end="")
        return 0

    tmp = SNAPSHOT.with_suffix(".json.tmp")
    tmp.write_text(rendered, encoding="utf-8", newline="\n")
    tmp.replace(SNAPSHOT)
    print(f"Updated {SNAPSHOT.relative_to(REPO)}")
    return 0


def main() -> None:
    ap = argparse.ArgumentParser(description="Refresh cloud_credits.json from BigQuery export and Colab CLI.")
    ap.add_argument("--dry-run", action="store_true", help="Print updated JSON without writing.")
    ap.add_argument("--no-colab", action="store_true", help="Skip live Colab CU balance probe.")
    args = ap.parse_args()
    raise SystemExit(refresh(dry_run=args.dry_run, include_colab=not args.no_colab))


if __name__ == "__main__":
    main()
