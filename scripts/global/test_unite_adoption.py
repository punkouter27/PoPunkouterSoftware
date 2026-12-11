"""Tests for the `adoption` crawler step (build_unite_adoption.py): fake Po repos in a temporary workspace, one per
class, and the lock shapes and heuristics the module docstring promises.

Run:  python -m pytest -q scripts/global/test_unite_adoption.py
"""

from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import build_unite_adoption as ua  # noqa: E402

HASHES = {"interface_sha256": "i" * 64, "morphology_sha256": "m" * 64, "physics_sha256": "p" * 64,
          "interface_sha256_16": "i" * 16}

CONTRACT_PY = '''CONTRACT = ROOT.parent / "PoPunkouterSoftware" / "docs/unite/creatures/r1/contract.json"
LOCK = ROOT / "contracts.lock.json"
'''
EXPORT_PY = '''import subprocess
torch.onnx.export(model, x, out)
if subprocess.run(["python", "verify_policy.py", out, "--check"]).returncode:
    raise SystemExit("export guard FAILED")
'''
RUNTIME_PY = '''def load(onnx, sidecar, contract):
    if sidecar["interface_sha256"] != contract["hashes"]["interface_sha256"]:
        raise PolicyIncompatible("refused: sidecar interface mismatch")
'''
REFUSAL_TEST = '''import brain_loader
def test_refuses_a_corrupt_sidecar():
    with pytest.raises(brain_loader.PolicyIncompatible):  # refused
        brain_loader.load(...)
'''
TRAIN_PY = '''print(contract.banner(iface), flush=True)  # R24
'''


def _write(path: Path, content) -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(content if isinstance(content, str) else json.dumps(content), encoding="utf-8")
    return path


def _brain(app: str, portable: bool) -> dict:
    return {"name": "b", "app": app, "creature": "r1", "status": "dev", "portable": portable}


class AdoptionWorkspace(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        root = Path(self._tmp.name)
        self.ws = root / "ws"
        self.unite = root / "unite"
        _write(self.unite / "creatures" / "r1" / "contract.json", {"hashes": HASHES})

        native = self.ws / "PoNativeUnreal"
        _write(native / "contracts.lock.json", {"lock_version": 2, "creatures": [{"id": "r1", "hashes": HASHES}]})
        _write(native / "training" / "contract.py", CONTRACT_PY)
        _write(native / "training" / "export.py", EXPORT_PY)
        _write(native / "runtime" / "brain_loader.py", RUNTIME_PY)
        _write(native / "tests" / "test_brain_loader.py", REFUSAL_TEST)
        _write(native / "agents" / "registry.json", {"policies": [{"name": "old"}, {"name": "older"}]})
        _write(native / "training" / "train.py", TRAIN_PY)

        stale = self.ws / "PoStaleUnreal"
        _write(stale / "contracts.lock.json",
               {"creature": "r1", "hashes": {**HASHES, "physics_sha256": "x" * 64}})  # v1 shape, physics moved on
        _write(stale / "training" / "contract.py", CONTRACT_PY)
        _write(stale / "training" / "train.py", "print('training')\n")
        _write(stale / "runtime" / "brain_loader.py", RUNTIME_PY)  # refuses, but nothing tests it

        ml = self.ws / "PoSumo"
        _write(ml / "Packages" / "com.unity.ml-agents" / "package.json", "{}")
        _write(ml / "Tools" / "r1_guest.py", CONTRACT_PY + RUNTIME_PY)
        _write(ml / "tests" / "test_r1_guest.py", "import r1_guest\n# a mismatched sidecar is refused\n")

        own = self.ws / "PoOwnContractUnreal"  # its own contract.json, nothing UNITE
        _write(own / "Training" / "contract.py", 'CONTRACT_JSON = ROOT / "contract.json"\n')
        _write(own / "Training" / "train.py", "print('contract v3, interface frozen')\n")

        _write(self.ws / "PoWeb" / "src" / "Program.cs", "var app = WebApplication.Create();\n")
        _write(self.ws / "PoPunkouterSoftware" / "docs" / "unite" / "tools" / "train.py", TRAIN_PY)
        _write(self.ws / "NotPo" / "train.py", TRAIN_PY)

        self.index = {
            "brains": [_brain("PoNativeUnreal", True), _brain("PoNativeUnreal", False), _brain("UNITE", True)],
        }
        self.payload = ua.build(self.ws, self.unite, {"repos": {}}, self.index, skip="PoPunkouterSoftware")
        self.rows = {r["name"]: r for r in self.payload["repos"]}

    def tearDown(self):
        self._tmp.cleanup()

    def check(self, repo: str, cid: str) -> dict:
        return next(c for c in self.rows[repo]["checks"] if c["id"] == cid)

    def test_only_po_repos_and_not_the_unite_home(self):
        self.assertEqual(set(self.rows), {"PoNativeUnreal", "PoStaleUnreal", "PoSumo", "PoOwnContractUnreal", "PoWeb"})

    def test_native_repo_passes_every_check_with_its_evidence(self):
        row = self.rows["PoNativeUnreal"]
        self.assertEqual(row["class"], "UNITE native")
        self.assertTrue(row["on_unite"])
        self.assertEqual((row["passed"], row["applicable"]), (6, 6))
        self.assertEqual(self.check("PoNativeUnreal", "lock")["evidence"], "contracts.lock.json")
        self.assertEqual(self.check("PoNativeUnreal", "loader")["evidence"], "training/contract.py")
        self.assertEqual(self.check("PoNativeUnreal", "export_guard")["evidence"], "training/export.py")
        refusal = self.check("PoNativeUnreal", "runtime_refusal")
        self.assertEqual(refusal["evidence"], "runtime/brain_loader.py")
        self.assertEqual(refusal["extra"], ["tests/test_brain_loader.py"])
        self.assertIn("2 policies", self.check("PoNativeUnreal", "legacy_registry")["detail"])
        self.assertEqual(self.check("PoNativeUnreal", "r24_line")["evidence"], "training/train.py")

    def test_brains_count_this_repos_rows_and_portable_ones(self):
        self.assertEqual(self.rows["PoNativeUnreal"]["brains"], {"total": 2, "portable": 1})
        self.assertEqual(self.rows["PoStaleUnreal"]["brains"], {"total": 0, "portable": 0})

    def test_stale_lock_is_present_but_not_ok_and_names_the_moved_hash(self):
        lock = self.check("PoStaleUnreal", "lock")
        self.assertFalse(lock["ok"])
        self.assertEqual(lock["evidence"], "contracts.lock.json")
        self.assertIn("physics", lock["detail"])
        self.assertNotIn("interface", lock["detail"])
        self.assertEqual(self.rows["PoStaleUnreal"]["class"], "adopting")

    def test_refusal_without_a_test_is_not_ok_but_keeps_the_file(self):
        refusal = self.check("PoStaleUnreal", "runtime_refusal")
        self.assertFalse(refusal["ok"])
        self.assertEqual(refusal["evidence"], "runtime/brain_loader.py")
        self.assertIn("no test", refusal["detail"])

    def test_missing_checks_carry_null_evidence(self):
        for cid in ("export_guard", "legacy_registry", "r24_line"):
            check = self.check("PoStaleUnreal", cid)
            self.assertFalse(check["ok"], cid)
            self.assertIsNone(check["evidence"], cid)

    def test_unity_ml_agents_repo_is_out_of_unite_scope(self):
        row = self.rows["PoSumo"]
        self.assertEqual(row["class"], "out of scope")
        self.assertEqual(row["applicable"], 0)
        self.assertEqual(row["passed"], 0)
        self.assertFalse(row["on_unite"])
        self.assertTrue(all(not c["applies"] for c in row["checks"]))

    def test_a_repos_own_contract_is_not_a_unite_loader(self):
        row = self.rows["PoOwnContractUnreal"]
        self.assertFalse(self.check("PoOwnContractUnreal", "loader")["ok"])
        self.assertFalse(self.check("PoOwnContractUnreal", "r24_line")["ok"], "'contract' without the R24 line shape")
        self.assertEqual(row["class"], "not started")
        self.assertIn("trainer", row["reason"])

    def test_web_app_is_no_rl(self):
        self.assertEqual(self.rows["PoWeb"]["class"], "no RL")

    def test_summary_counts_unite_scoped_repos_and_excludes_unity(self):
        summary = self.payload["summary"]
        self.assertEqual(summary["rl_repos"], 3)
        self.assertEqual(summary["on_unite"], 1)
        self.assertEqual(summary["no_rl"], 1)
        self.assertEqual(summary["out_of_scope"], 1)
        self.assertEqual(summary["consumer_only"], 0)
        self.assertEqual(self.payload["repos"][0]["name"], "PoNativeUnreal", "native repos lead")

    def test_non_unite_fleet_flag_is_out_of_scope(self):
        payload = ua.build(self.ws, self.unite, {"repos": {"PoWeb": {"is_rl": True}}}, self.index,
                           skip="PoPunkouterSoftware")
        row = next(r for r in payload["repos"] if r["name"] == "PoWeb")
        self.assertEqual(row["class"], "out of scope")
        self.assertEqual(row["applicable"], 0)

    def test_payload_is_json(self):
        text = json.dumps(self.payload)
        self.assertIn('"unite_native": 1', text)


class LockShapes(unittest.TestCase):
    def test_three_lock_shapes(self):
        v2 = {"creatures": [{"id": "a", "hashes": {"interface_sha256": "1"}}]}
        flat = {"creatures": [{"id": "b", "interface_sha256": "2"}]}
        v1 = {"creature": "c", "hashes": {"interface_sha256": "3"}}
        self.assertEqual(ua._lock_entries(v2), [{"id": "a", "hashes": {"interface_sha256": "1"}}])
        self.assertEqual(ua._lock_entries(flat)[0]["hashes"]["interface_sha256"], "2")
        self.assertEqual(ua._lock_entries(v1), [{"id": "c", "hashes": {"interface_sha256": "3"}}])
        self.assertEqual(ua._lock_entries({}), [])

    def test_unknown_creature_fails_the_lock(self):
        with tempfile.TemporaryDirectory() as tmp:
            repo_dir = Path(tmp) / "PoX"
            _write(repo_dir / "contracts.lock.json", {"creatures": [{"id": "ghost", "hashes": HASHES}]})
            check = ua.check_lock(ua.Repo(repo_dir), Path(tmp) / "unite")
            self.assertFalse(check["ok"])
            self.assertIn("ghost: no UNITE contract", check["detail"])

    def test_test_paths(self):
        self.assertTrue(ua.is_test("tests/test_x.py"))
        self.assertTrue(ua.is_test("Source/Box/BoxTests.cpp"))
        self.assertTrue(ua.is_test("Training/tests/helpers.py"))
        self.assertFalse(ua.is_test("training/contract.py"))


if __name__ == "__main__":
    unittest.main()
