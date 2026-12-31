"""Input checks of the UNITE tools service (server.py). Standard library only, as CI runs it before any install."""

from __future__ import annotations

import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import server  # noqa: E402


class InputChecks(unittest.TestCase):
    def test_model_ids_match_what_the_live_player_serves(self) -> None:
        for good in ("spider6", "drawer_table", "w2"):
            self.assertRegex(good, server.ID_RE)
        for bad in ("Spider", "6legs", "a", "has-dash", "../x", "x" * 33):
            self.assertIsNone(server.ID_RE.match(bad), bad)

    def test_preset_args_are_built_from_known_kinds_only(self) -> None:
        self.assertEqual(server.preset_args({"kind": "spider", "legs": 6}), ["spider", "--legs", "6"])
        self.assertEqual(server.preset_args({"kind": "chair", "armrests": True}), ["chair", "--armrests"])
        self.assertEqual(
            server.preset_args({"kind": "chair", "armrests": True, "passive": True}),
            ["chair", "--armrests", "--passive"],
        )
        self.assertEqual(
            server.preset_args({"kind": "cabinet", "doors": 1, "passive": True}),
            ["cabinet", "--doors", "1", "--passive"],
        )
        with self.assertRaises(ValueError):
            server.preset_args({"kind": "--force"})
        with self.assertRaises(ValueError):
            server.preset_args({"kind": "worm", "segments": "3; rm"})

    def test_kind_and_category_fall_back_to_safe_values(self) -> None:
        self.assertEqual(server.safe_kind("quadruped"), "quadruped")
        self.assertEqual(server.safe_kind("humanoid"), "humanoid")
        self.assertEqual(server.safe_kind("--evil"), "free")
        self.assertEqual(server.safe_category("object"), "object")
        self.assertEqual(server.safe_category(None), "auto")
        # The smoke check refuses bad input before it touches the store or runs anything.
        ok = {"creature": "spider6", "skill": "gen_wave", "code": "x = 1", "spec": "{}"}
        for bad in ({"creature": "../etc"}, {"skill": "--force"}, {"code": ""}, {"spec": 3}):
            self.assertEqual(server.smoke_skill({**ok, **bad})[0], 400, bad)
        # Mark Complete takes only run files, from the GCS API, for a brain named <behaviour>_v<n>.
        gcs = "https://storage.googleapis.com/storage/v1/b/b/o/x?alt=media"
        pub = {
            "name": "spider_walk_v2",
            "sha": "a" * 64,
            "creature": "spider6",
            "token": "t",
            "files": {f: gcs for f in server.NEEDED_FILES},
        }
        self.assertIsNone(server.publish_problem(pub))
        for bad in (
            {"name": "../x_v1"},
            {"sha": "zz"},
            {"files": {"policy.onnx": gcs}},
            {"files": {**pub["files"], "../../etc/passwd": gcs}},
            {"files": {**pub["files"], "latest.pt": "https://evil.example/x"}},
            {"before": "file:///etc/passwd"},
            {"parent": "x"},
            {"token": ""},
        ):
            self.assertIsNotNone(server.publish_problem({**pub, **bad}), bad)
        az_url = server.AZURE_RUNS + "factory_colab_demo/policy.onnx?sv=x&sig=y"
        az_pub = {
            "name": "spider_walk_v3",
            "sha": "b" * 64,
            "creature": "spider6",
            "token": "",
            "files": {f: az_url for f in server.NEEDED_FILES},
        }
        self.assertIsNone(server.publish_problem(az_pub))
        self.assertIsNotNone(
            server.publish_problem({**az_pub, "files": {**az_pub["files"], "policy.onnx": "https://evil.example/x"}})
        )
        # Delete model unpublishes only removable models' brains: never unitree_r1_a5, never bad ids/shas.
        for bad in (
            {"creature": "unitree_r1_a5"},
            {"creature": "unitree_r1_a5", "allowBuiltIn": True},
            {"creature": "../x"},
            {"creature": ""},
            {"sha": "not-a-sha"},
            {"sha": ""},
            {},
        ):
            self.assertEqual(server.remove_brains(bad)[0], 400, bad)
        # An upload is fetched only from the site's staging container, with known importer options.
        up = {
            "url": server.UPLOAD_PREFIX + "abc/my_bot.glb?sv=x&sig=y",
            "ext": ".glb",
            "convention": "ue5",
            "forward": "+y",
            "heightM": 1.2,
            "massKg": None,
        }
        self.assertIsNone(server.upload_problem(up))
        for bad in (
            {"url": "https://evil.example/uploads/x.glb"},
            {"url": server.UPLOAD_PREFIX + "../x"},
            {"url": "file:///etc/passwd"},
            {"ext": ".exe"},
            {"convention": "--force"},
            {"forward": "up"},
            {"heightM": "1; rm"},
            {"massKg": -3},
            {"heightM": True},
        ):
            self.assertIsNotNone(server.upload_problem({**up, **bad}), bad)
        self.assertEqual(
            server.import_args(up, "my_bot", Path("/t/my_bot.glb"))[-4:], ["+y", "--keep-textures", "--height-m", "1.2"]
        )
        # Model pipeline steps include headless Blender skinning only when generateMesh is truthy.
        self.assertEqual(server.model_steps({"mode": "preset"}), server.DEFAULT_MODEL_STEPS)
        self.assertEqual(server.model_steps({"mode": "custom"}), server.DEFAULT_MODEL_STEPS)
        self.assertEqual(server.model_steps({"mode": "custom", "generateMesh": False}), server.DEFAULT_MODEL_STEPS)
        self.assertEqual(server.model_steps({"mode": "custom", "generateMesh": "false"}), server.DEFAULT_MODEL_STEPS)
        self.assertEqual(server.model_steps({"mode": "custom", "generateMesh": True}), server.CUSTOM_SKINNED_STEPS)
        self.assertEqual(server.model_steps({"mode": "refine"}), server.REFINE_MESH_STEPS)
        self.assertIn("unitree_r1_a5", server.OFFICIAL_MESH_MODELS)
        self.assertEqual(server.model_steps({"mode": "upload"}), server.UPLOAD_STEPS)

    def test_export_pack_validation_scrub_and_registry_upsert(self) -> None:
        base = {
            "owner": "punkouter27",
            "repo": "PoRaceUnreal",
            "modelId": "go2",
            "brains": ["go2_walk_v1"],
            "folder": "unite/brains",
            "index": "agents/registry.json",
            "runtimeLang": "cpp",
            "outDir": "unite",
            "githubToken": "ghp_supersecret123",
        }
        self.assertIsNone(server.export_pack_problem(base))
        for bad in (
            {"owner": "bad owner"},
            {"repo": "OtherRepo"},
            {"repo": "PoWebApp"},
            {"modelId": "../evil"},
            {"brains": []},
            {"brains": ["../bad"]},
            {"folder": "../escape"},
            {"index": "/abs/path.json"},
            {"outDir": "a/../b"},
            {"runtimeLang": "js"},
            {"githubToken": ""},
        ):
            self.assertIsNotNone(server.export_pack_problem({**base, **bad}), bad)

        self.assertEqual(server.scrub_secret("err ghp_supersecret123 ok", "ghp_supersecret123"), "err *** ok")

        added_json, outcome = server.upsert_registry_json(
            '{"policies": []}',
            "go2_walk_v1",
            "unite/brains/go2_walk_v1/policy.onnx",
            {"creature": "go2", "skill": "walk", "policy_sha256": "a" * 64, "portable": True},
        )
        self.assertEqual(outcome, "added")
        self.assertIn("go2_walk_v1", added_json)

        updated_json, outcome2 = server.upsert_registry_json(
            added_json,
            "go2_walk_v1",
            "unite/brains/go2_walk_v1/policy.onnx",
            {"creature": "go2", "skill": "walk", "policy_sha256": "b" * 64, "portable": True},
        )
        self.assertEqual(outcome2, "updated")
        self.assertIn("b" * 64, updated_json)

    def test_is_unite_app_repo_accepts_nested_uproject_and_manifest(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            self.assertFalse(server._is_unite_app_repo(root, "PoBasketballUnreal"))
            self.assertTrue(server._is_unite_app_repo(root, "PoRobotTrain"))

            nested = root / "unreal" / "PoBasketballUnreal"
            nested.mkdir(parents=True)
            (nested / "PoBasketballUnreal.uproject").write_text("{}", encoding="utf-8")
            self.assertTrue(server._is_unite_app_repo(root, "PoBasketballUnreal"))

        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "unite.app.json").write_text('{"repo": "PoBasketballUnreal"}', encoding="utf-8")
            self.assertTrue(server._is_unite_app_repo(root, "PoBasketballUnreal"))

    def test_delete_repo_model_validation(self) -> None:
        ok = {
            "owner": "punkouter27",
            "repo": "PoPunkouterSoftware",
            "modelId": "racing_cheetah",
            "githubToken": "ghp_supersecret123",
        }
        self.assertIsNone(server.delete_repo_model_problem(ok))
        self.assertEqual(server.delete_repo_model({**ok, "modelId": "unitree_r1_a5"})[0], 409)
        for bad in (
            {"owner": "bad owner"},
            {"repo": "PoRaceUnreal"},
            {"modelId": "../evil"},
            {"modelId": ""},
            {"githubToken": ""},
        ):
            self.assertEqual(server.delete_repo_model({**ok, **bad})[0], 400, bad)

    def test_az_shim_and_factory_job_helpers(self) -> None:
        import az_shim  # noqa: PLC0415
        import run_factory_job  # noqa: PLC0415

        words, opts = az_shim.parse(
            [
                "storage",
                "blob",
                "upload",
                "--account-name",
                "sttest",
                "--container-name",
                "unite-runs",
                "--name",
                "_factory/status.json",
                "--file",
                "status.json",
                "--overwrite",
                "--auth-mode",
                "login",
                "--only-show-errors",
                "--no-progress",
            ]
        )
        self.assertEqual(words, ["storage", "blob", "upload"])
        self.assertEqual(opts["--overwrite"], "true")
        self.assertEqual(opts["--container-name"], "unite-runs")

        w2, o2 = az_shim.parse(
            ["account", "get-access-token", "--resource", "https://storage.azure.com/", "--query", "accessToken", "-o", "tsv"]
        )
        self.assertEqual(w2, ["account", "get-access-token"])
        self.assertEqual(o2["--resource"], "https://storage.azure.com/")

        self.assertEqual(run_factory_job._scrub("err super_secret_key ok", "super_secret_key"), "err *** ok")

    def test_last_json_line_is_the_tool_summary(self) -> None:
        self.assertEqual(server.last_json('STEP: physics\n{"ok": true}\nnot json\n'), {"ok": True})
        self.assertIsNone(server.last_json("no summary here"))
        self.assertEqual(server.content_type("test_bball_worm.webp"), "image/webp")
        rels = server.gallery_rel_paths("test_bball_worm")
        self.assertIn("test_bball_worm.webp", rels)
        self.assertIn("runtime/test_bball_worm.gen.js", rels)


if __name__ == "__main__":
    unittest.main()
