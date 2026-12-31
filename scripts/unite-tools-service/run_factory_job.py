#!/usr/bin/env python3
"""Entrypoint for the Azure Container Apps Scheduled Job (caj-unite-factory).

Runs one cloud-only UNITE Software Factory cycle (Google Colab GPU + Google Cloud Spot GPU/CPU):
  1. Materializes GCP service account JSON (GCP_SERVICE_ACCOUNT_JSON) for `gcloud` / `gcp_queue.py`.
  2. Materializes optional Google Colab ADC JSON (COLAB_ADC_JSON) for `google-colab-cli`.
  3. Restores persistent factory state (`_factory/state.json`) from Azure Blob Storage before the cycle
     and uploads it back afterwards so run history, spend totals, and retry counters survive container restarts.
  4. Executes `python scripts/global/unite_factory.py cycle` with UNITE_CLOUD_ONLY=1.
"""

from __future__ import annotations

import os
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(os.environ.get("UNITE_REPO", "/app")).resolve()
FACTORY_SCRIPT = REPO / "scripts" / "global" / "unite_factory.py"
STATE_DIR = REPO / "scripts" / "global" / ".local" / "unite_factory"
STATE_PATH = STATE_DIR / "state.json"
STATE_BLOB = "_factory/state.json"


def _scrub(text: str, *secrets: str) -> str:
    out = text
    for s in secrets:
        if s and len(s) >= 8:
            out = out.replace(s, "***")
    return out


def setup_gcp_auth(tmp_dir: Path) -> str | None:
    """Activate GCP service account when GCP_SERVICE_ACCOUNT_JSON is set; returns key path or None."""
    sa_json = (os.environ.get("GCP_SERVICE_ACCOUNT_JSON") or "").strip()
    project_id = (os.environ.get("GCP_PROJECT_ID") or "").strip()
    if not sa_json:
        print("[factory-job] GCP_SERVICE_ACCOUNT_JSON not set; GCP Spot GPU/CPU disabled.", flush=True)
        return None
    key_path = tmp_dir / "gcp-sa.json"
    key_path.write_text(sa_json, encoding="utf-8")
    os.chmod(key_path, 0o600)
    r = subprocess.run(
        ["gcloud", "auth", "activate-service-account", f"--key-file={key_path}", "--quiet"],
        capture_output=True,
        text=True,
        timeout=60,
    )
    if r.returncode != 0:
        msg = _scrub((r.stderr or r.stdout).strip()[-300:], sa_json)
        print(f"[factory-job] Warning: gcloud activate-service-account failed ({r.returncode}): {msg}", flush=True)
        return None
    if project_id:
        subprocess.run(["gcloud", "config", "set", "project", project_id, "--quiet"], capture_output=True, timeout=30)
    print(f"[factory-job] GCP service account activated (project={project_id or 'default'}).", flush=True)
    return str(key_path)


def setup_colab_auth() -> str | None:
    """Materialize Google Colab ADC JSON when COLAB_ADC_JSON is set; returns path or None."""
    adc_json = (os.environ.get("COLAB_ADC_JSON") or "").strip()
    if not adc_json:
        print(
            "[factory-job] COLAB_ADC_JSON not set; running GCP Spot GPU/CPU only "
            "(add secret PoPunkouterSoftware--Colab--AdcJson in kv-poshared2 to enable Colab GPU).",
            flush=True,
        )
        return None
    adc_path = Path.home() / ".config" / "gcloud" / "application_default_credentials.json"
    adc_path.parent.mkdir(parents=True, exist_ok=True)
    adc_path.write_text(adc_json, encoding="utf-8")
    os.chmod(adc_path, 0o600)
    print("[factory-job] Google Colab ADC credentials configured.", flush=True)
    return str(adc_path)


def sync_state(account: str, direction: str) -> None:
    """Download or upload _factory/state.json via the container's `az` shim (managed identity)."""
    STATE_DIR.mkdir(parents=True, exist_ok=True)
    if direction == "download":
        r = subprocess.run(
            [
                "az",
                "storage",
                "blob",
                "download",
                "--account-name",
                account,
                "--container-name",
                "unite-runs",
                "--name",
                STATE_BLOB,
                "--file",
                str(STATE_PATH),
                "--auth-mode",
                "login",
                "--only-show-errors",
            ],
            capture_output=True,
            text=True,
            timeout=60,
        )
        if r.returncode == 0:
            print("[factory-job] Restored _factory/state.json from Azure Blob.", flush=True)
        else:
            print("[factory-job] Starting with fresh state.json (no prior cloud state).", flush=True)
    elif direction == "upload" and STATE_PATH.is_file():
        r = subprocess.run(
            [
                "az",
                "storage",
                "blob",
                "upload",
                "--account-name",
                account,
                "--container-name",
                "unite-runs",
                "--name",
                STATE_BLOB,
                "--file",
                str(STATE_PATH),
                "--overwrite",
                "--auth-mode",
                "login",
                "--only-show-errors",
            ],
            capture_output=True,
            text=True,
            timeout=60,
        )
        if r.returncode == 0:
            print("[factory-job] Saved _factory/state.json to Azure Blob.", flush=True)
        else:
            print(f"[factory-job] Warning: could not upload state.json: {(r.stderr or r.stdout).strip()[:200]}", flush=True)


def main() -> int:
    account = (os.environ.get("UNITE_AZURE_STORAGE_ACCOUNT") or "stpopunkoutersoftware2").strip()
    os.environ["UNITE_CLOUD_ONLY"] = "1"
    os.environ["UNITE_AZURE_STORAGE_ACCOUNT"] = account
    os.environ.setdefault("UNITE_FACTORY_HOST", "azure-caj-unite-factory")

    with tempfile.TemporaryDirectory(prefix="unite-factory-auth-") as tmp:
        setup_gcp_auth(Path(tmp))
        adc_path = setup_colab_auth()
        if adc_path:
            os.environ["GOOGLE_APPLICATION_CREDENTIALS"] = adc_path

        sync_state(account, "download")
        try:
            proc = subprocess.run(
                [sys.executable, "-X", "utf8", str(FACTORY_SCRIPT), "cycle"],
                cwd=REPO,
                env=os.environ.copy(),
            )
            return proc.returncode
        finally:
            sync_state(account, "upload")


if __name__ == "__main__":
    raise SystemExit(main())
