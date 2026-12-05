"""Automated audit guardrails for safe-cleanup, security hardening, and footprint budgets."""

from __future__ import annotations

import json
import pathlib
import re
import shutil
import sys
import tempfile
import unittest

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))

import prune_audit  # noqa: E402

REPO = prune_audit.REPO


class PruneAndAllowlistTest(unittest.TestCase):
    def test_allowlist_protects_active_runs_and_security_pins(self):
        al = prune_audit.load_allowlist()
        self.assertTrue(prune_audit.is_allowlisted("docs/unite/behaviour_runs/r1_arm_wave_v10/latest.pt", al))
        self.assertTrue(prune_audit.is_allowlisted("docs/unite/behaviour_runs/r1_arm_wave_v10/checkpoint.pt", al))
        self.assertTrue(prune_audit.is_allowlisted("docs/unite/creatures/unitree_r1_a5/contract.json", al))
        self.assertTrue(prune_audit.is_allowlisted("docs/unite/tools/unite_train.py", al))
        self.assertFalse(prune_audit.is_allowlisted("docs/unite/behaviour_runs/old_smoke_run", al))
        self.assertIn("Microsoft.OpenApi", al["protectedNuGetTransitivePins"])
        self.assertIn("Microsoft.AspNetCore.SignalR.Common", al["protectedNuGetTransitivePins"])

    def test_quarantine_writes_rollback_manifest_with_sha256(self):
        tmp = pathlib.Path(tempfile.mkdtemp(prefix="po-audit-test-"))
        try:
            dead = tmp / "SCREENSHOTS" / "261201-old.html"
            dead.parent.mkdir(parents=True, exist_ok=True)
            dead.write_text("<html>old</html>", encoding="utf-8")
            al = {"protectedPaths": [], "protectedGlobs": []}
            candidates = prune_audit.discover_candidates(tmp, al)
            self.assertEqual(len(candidates), 1)
            manifest_path = prune_audit.quarantine_candidates(candidates, tmp)
            self.assertFalse(dead.exists())
            manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
            self.assertEqual(manifest["count"], 1)
            self.assertEqual(len(manifest["items"][0]["sha256"]), 64)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_repo_has_zero_git_tracked_dead_candidates(self):
        al = prune_audit.load_allowlist()
        tracked_dead = [c for c in prune_audit.discover_candidates(REPO, al) if c["gitTracked"]]
        self.assertEqual(tracked_dead, [], f"git-tracked dead candidates remain: {tracked_dead}")


class SecurityAndFootprintGuardrailsTest(unittest.TestCase):
    def test_base_config_fails_closed_and_production_pins_allowed_hosts(self):
        base = json.loads((REPO / "src/PoPunkouterSoftware.Api/appsettings.json").read_text(encoding="utf-8"))
        self.assertFalse(base["FeatureFlags"]["EnableManagementActions"])
        prod_path = REPO / "src/PoPunkouterSoftware.Api/appsettings.Production.json"
        prod = json.loads(prod_path.read_text(encoding="utf-8"))
        self.assertNotEqual(prod["AllowedHosts"], "*")
        self.assertIn("app-popunkoutersoftware2.azurewebsites.net", prod["AllowedHosts"])

    def test_security_headers_and_observability_hardened(self):
        sec = (REPO / "src/PoPunkouterSoftware.Api/Host/SecurityHeaders.cs").read_text(encoding="utf-8")
        self.assertNotIn("127.0.0.1:5050", sec)
        self.assertIn("Cross-Origin-Resource-Policy", sec)
        self.assertIn("X-Permitted-Cross-Domain-Policies", sec)

        obs = (REPO / "src/PoPunkouterSoftware.Api/Host/Observability.cs").read_text(encoding="utf-8")
        self.assertIn("fileSizeLimitBytes:", obs)
        self.assertIn("rollOnFileSizeLimit: true", obs)

        prog = (REPO / "src/PoPunkouterSoftware.Api/Program.cs").read_text(encoding="utf-8")
        self.assertIn("UseForwardedHeaders()", prog)
        self.assertIn("HubRateLimitFilter", prog)

    def test_zero_raw_css_hex_literals_outside_tokens(self):
        css_dir = REPO / "src/PoPunkouterSoftware.Client/wwwroot/css"
        offenders = []
        for css in css_dir.glob("*.css"):
            if css.name == "po-tokens.css":
                continue
            hits = re.findall(r"#[0-9a-fA-F]{3,8}\b", css.read_text(encoding="utf-8"))
            if hits:
                offenders.append((css.name, hits))
        self.assertEqual(offenders, [])

    def test_cloud_jobs_excludes_heavy_dirs_and_contains_only_unite_jobs(self):
        cfg = json.loads((REPO / "scripts/gcp/cloud_jobs.json").read_text(encoding="utf-8"))
        excludes = set(cfg["common_excludes"])
        required_excludes = (
            "docs/unite/tasks",
            "docs/unite/reports",
            "docs/unite/behaviour_runs",
            "scripts/global/.local",
            ".quarantine",
        )
        for req in required_excludes:
            self.assertIn(req, excludes)
        for job in cfg["jobs"]:
            self.assertEqual(job["repo"], "PoPunkouterSoftware")
            self.assertEqual(job["device"], "cpu")


if __name__ == "__main__":
    unittest.main()
