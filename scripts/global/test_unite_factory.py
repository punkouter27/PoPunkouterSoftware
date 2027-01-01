"""Unit tests for scripts/global/unite_factory.py's pure helpers (no cloud, no site)."""

from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import unite_factory as F

SUMMARY = """
job        : unite_r1_guarded_walk_cpu
run        : unite_r1_guarded_walk_cpu_20261214_191612
command    : mkdir -p x && .venv/bin/python -u unite_train.py --skill walk --iters 3000
status     : finished
exit code  : 0
started    : 2026-12-15T00:16:33Z
ended      : 2026-12-15T01:20:22Z
seconds    : 3824
--- last 40 progress lines ---
[00:16:33] job: something : with colons
"""


class FactoryHelpers(unittest.TestCase):
    def test_summary_env_and_trainer_command_are_read(self):
        s = F.parse_summary(SUMMARY)
        self.assertEqual((s["exit_code"], s["seconds"], s["ended"]), ("0", "3824", "2026-12-15T01:20:22Z"))
        self.assertNotIn("[00", " ".join(s))
        command = "x --out ../cloud_runs/r/walk && echo 'hi'"
        lines = ["JOB_ID='a'", f"COMMAND={F.Q.sh_quote(command)}", "bad line"]  # as gcp_queue writes job.env
        env = F.parse_env("\n".join(lines))
        self.assertEqual(env["COMMAND"], command)
        t = F.trainer_args(
            "mkdir -p a && .venv/bin/python -u unite_train.py --creature unitree_r1_a5 --skill walk_slow "
            "--iters 3000 --out ../cloud_runs/r/r1_walk_slow 2>&1 | tee x.log"
        )
        self.assertEqual(
            t, {"creature": "unitree_r1_a5", "skill": "walk_slow", "iters": 3000, "out": "../cloud_runs/r/r1_walk_slow"}
        )
        self.assertIsNone(F.trainer_args("a/unite_train.py --skill stand & b/unite_train.py --skill walk"))

    def test_run_times_progress_and_cost(self):
        started = F.run_started("unite_r1_walk_slow_cpu_20261214_205631")
        self.assertEqual((started.hour, started.minute), (20, 56))
        self.assertIsNotNone(started.tzinfo)
        self.assertIsNone(F.run_started("worm5_crawl_cloud"))
        it, n, line = F.last_iter_line(
            "x\n  iter  300/3000 [full_earth] ret=1\n  iter  600/3000 [full_earth] ret=2\nDONE"
        )
        self.assertEqual((it, n), (600, 3000))
        self.assertIn("ret=2", line)
        budget = {"cpu_usd_per_hour": 0.08, "gpu_usd_per_hour": 0.35}
        self.assertAlmostEqual(F.run_cost(3600, "cpu", budget), 0.08)
        self.assertAlmostEqual(F.run_cost(1800, "gpu", budget), 0.175)
        self.assertEqual(F.run_cost(3600, "colab_gpu", budget), 0.0)
        self.assertEqual(F.run_cost(3600, "laptop_gpu", budget), 0.0)
        self.assertEqual(F.run_cost(3600, "laptop_cpu", budget), 0.0)
        self.assertEqual(F.run_cost(-5, "cpu", budget), 0.0)

        # Fastest-first selection: Colab GPU > Laptop NVIDIA GPU > GCP Spot GPU > GCP Spot CPU > Laptop CPU.
        ch = {"devices": ["colab_gpu", "laptop_gpu", "gpu", "cpu", "laptop_cpu"], "budget": budget}
        bud = {"day_usd": 0.0, "day_cap_usd": 20.0, "month_usd": 0.0, "month_cap_usd": 30.0}
        self.assertEqual(
            F.pick_fastest_device(
                ch, bud, 2.0, laptop_gpu_ready=True, colab_ready=True, gcp_gpu_ready=True, gcp_cpu_ready=True
            )[0],
            "colab_gpu",
        )
        self.assertEqual(
            F.pick_fastest_device(
                ch, bud, 2.0, laptop_gpu_ready=True, colab_ready=False, gcp_gpu_ready=True, gcp_cpu_ready=True
            )[0],
            "laptop_gpu",
        )
        self.assertEqual(
            F.pick_fastest_device(
                ch, bud, 2.0, laptop_gpu_ready=False, colab_ready=False, gcp_gpu_ready=True, gcp_cpu_ready=True
            )[0],
            "gpu",
        )
        self.assertEqual(
            F.pick_fastest_device(
                ch, bud, 2.0, laptop_gpu_ready=False, colab_ready=False, gcp_gpu_ready=False, gcp_cpu_ready=True
            )[0],
            "cpu",
        )
        self.assertEqual(
            F.pick_fastest_device(
                ch,
                bud,
                2.0,
                laptop_gpu_ready=False,
                colab_ready=False,
                gcp_gpu_ready=False,
                gcp_cpu_ready=False,
                laptop_cpu_ready=True,
            )[0],
            "laptop_cpu",
        )
        self.assertIsNone(
            F.pick_fastest_device(
                ch,
                bud,
                2.0,
                laptop_gpu_ready=False,
                colab_ready=False,
                gcp_gpu_ready=False,
                gcp_cpu_ready=False,
                laptop_cpu_ready=False,
            )[0]
        )
        dev, why = F.pick_fastest_device(
            {"devices": ["colab_gpu", "gpu", "cpu"], "budget": budget},
            bud,
            2.0,
            colab_ready=False,
            gcp_gpu_ready=False,
            gcp_cpu_ready=False,
            gcp_cli_ready=False,
        )
        self.assertIsNone(dev)
        self.assertIn("GCP CLI (gcloud) not authenticated", why)
        self.assertNotIn("GCP CPU VM busy", why)

        dev2, why2 = F.pick_fastest_device(
            {"devices": ["cpu"], "budget": budget},
            bud,
            2.0,
            gcp_cpu_ready=False,
            gcp_cli_ready=True,
            gcp_cpu_reason="GCP CPU check failed (gcloud auth/network)",
        )
        self.assertIsNone(dev2)
        self.assertEqual(why2, "GCP CPU check failed (gcloud auth/network)")

    def test_models_added_on_home_are_taken_over_and_close_their_request(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            state = F.State(root / "state")
            charter = {**F.load_charter(), "requests": [
                {"id": "mesh-kim", "kind": "asset", "title": "Kim", "app": "PoOlympicUnreal"},
                {"id": "mesh-any", "kind": "asset", "title": "Any", "keep_open": True},
            ]}  # fmt: skip
            f = root / "characters.json"
            self.assertEqual(F.site_characters(f), {}, "no file yet")
            f.write_text(json.dumps({"characters": {
                "kim": {"file": "Kim.fbx", "request": "mesh-kim", "train": True, "at": "t1"},
                "ninja": {"file": "Ninja.glb", "request": "mesh-any", "train": False, "at": "t1"},
                "ghost": {"file": "Ghost.glb", "request": None, "train": True, "at": "t1"},
                "../evil": {"train": True},
            }}), encoding="utf-8")  # fmt: skip
            added = F.site_characters(f)
            self.assertEqual(sorted(added), ["ghost", "kim", "ninja"])
            for built in ("kim", "ninja"):
                (root / "creatures" / built).mkdir(parents=True)
            F.adopt_characters(state, charter, added, root / "creatures")
            F.adopt_characters(state, charter, added, root / "creatures")
            self.assertEqual(sorted(state.data["characters"]), ["kim", "ninja"], "a model that was deleted is left out")
            self.assertEqual(len(state.new_events), 2, "each one is announced once")
            by_id = {r["id"]: r for r in F.requests(state, charter)}
            self.assertEqual((by_id["mesh-kim"]["status"], by_id["mesh-kim"]["characters"]), ("done", ["kim"]))
            self.assertEqual((by_id["mesh-any"]["status"], by_id["mesh-any"]["characters"]), ("open", ["ninja"]))
            work = [w for w in F.work_items(state, charter, {}, []) if w["kind"] == "character"]
            self.assertEqual([w["id"] for w in work], ["character:kim-stand", "character:kim-walk"])
            self.assertEqual([w["status"] for w in work], ["queued", "blocked"], "walk waits for stand")

    def test_verdict_and_rehearsal_chips(self):
        self.assertEqual(F.verdict_of(10, 10, True, True), "promote")
        self.assertEqual(F.verdict_of(10, 10, True, False), "retry")
        self.assertEqual(F.verdict_of(8, 10, False, False, attempts=3, max_attempts=3), "give_up")
        with tempfile.TemporaryDirectory() as d:
            st = F.State(Path(d))
            seed = Path(d) / "latest.pt"
            self.assertTrue(F.should_update_seed(st, "grandma", "stand", False, 7, seed))
            seed.write_bytes(b"v1")
            self.assertFalse(F.should_update_seed(st, "grandma", "stand", False, 5, seed), "never regress seed")
            self.assertTrue(F.should_update_seed(st, "grandma", "stand", False, 9, seed))
            st.event("info", "one")
            st.save()
            st.save()
            self.assertEqual(len(st.recent()), 1, "repeated save() in one cycle never duplicates events")
        chips = F.rehearsal_chips(
            {
                "rehearsal": {
                    "ok": False,
                    "stages": {
                        "gantry": {"ok": False, "problems": ["guard 45%"]},
                        "free": {"ok": True, "problems": []},
                    },
                }
            }
        )
        self.assertEqual(chips, {"gantry": "fail: guard 45%", "free": "pass"})
        self.assertEqual(F.rehearsal_chips({"rehearsal": "skipped"}), {})

    def test_the_charter_is_complete(self):
        c = F.load_charter()
        self.assertEqual(
            c["devices"],
            ["colab_gpu", "gpu", "cpu"],
            "cloud-only fastest-first backend order when managed by Azure (2026-12-30)",
        )
        ids = [r["id"] for r in c["requests"]]
        self.assertEqual(len(ids), len(set(ids)))
        for r in c["requests"]:
            self.assertRegex(r["id"], F.REQUEST_ID)
            self.assertIn(r["kind"], ("asset", "decision", "hardware", "access"))
        self.assertTrue(any(r["id"].startswith("mesh-") for r in c["requests"]), "skinned-mesh requests for the owner")
        self.assertGreater(c["budget"]["usd_per_day"], 0)
        props = F.proposals(c, {"stand": {}})
        self.assertEqual(props, sorted(props, key=lambda p: -p["score"]), "best proposal first")
        self.assertTrue(any(p["skill"].startswith("audience:") for p in props), "audience members are proposed")
        self.assertTrue(any(r["kind"] == "decision" for r in c["requests"]))
        self.assertEqual(F.azure_blob_account(), "stpopunkoutersoftware2")


class WorkListAndRecipes(unittest.TestCase):
    def setUp(self):
        self.d = tempfile.TemporaryDirectory()
        self.state = F.State(Path(self.d.name))
        self.charter = F.load_charter()
        self._orig_controls = F.owner_controls.__defaults__
        F.owner_controls.__defaults__ = (Path(self.d.name) / "controls.json",)

    def tearDown(self):
        F.owner_controls.__defaults__ = self._orig_controls
        self.d.cleanup()

    def test_owner_order_wins_then_score_and_blocked_items_are_not_launched(self):
        behaviours = {
            "unitree_r1_a5/walk_slow": {
                "id": "unitree_r1_a5_walk_slow",
                "creature": "unitree_r1_a5",
                "skill": "walk_slow",
                "importance": 8,
                "title": "Walk slowly",
            }
        }
        prio = Path(self.d.name) / "priorities.json"
        prio.write_text('{"order": ["audience:audience_worm3", "bad id!"]}', encoding="utf-8")
        orig = F.PRIORITIES
        try:
            F.owner_order.__defaults__ = (prio,)
            work = F.work_items(self.state, self.charter, behaviours, [])
        finally:
            F.owner_order.__defaults__ = (orig,)
        self.assertEqual(work[0]["id"], "audience:audience_worm3")
        self.assertEqual(work[0]["owner_rank"], 1)
        # Priority aliases keep owner rank even when an item transitions between behaviour:* and proposal:*/audience:*
        prio.write_text('{"order": ["behaviour:unitree_r1_a5_hold_centre"]}', encoding="utf-8")
        try:
            F.owner_order.__defaults__ = (prio,)
            work_offline = F.work_items(self.state, self.charter, {}, [])
        finally:
            F.owner_order.__defaults__ = (orig,)
        self.assertEqual(work_offline[0]["id"], "proposal:hold_centre")
        self.assertEqual(work_offline[0]["owner_rank"], 1)
        rest = [w for w in work if w["owner_rank"] is None]
        self.assertEqual(rest, sorted(rest, key=lambda w: -w["score"]))
        get_up = next(w for w in work if w["id"] == "proposal:get_up")
        self.assertEqual(get_up["status"], "blocked", "get_up needs new skill code before it can train")
        busy = F.work_items(self.state, self.charter, behaviours, [{"creature": "unitree_r1_a5", "skill": "walk_slow"}])
        self.assertEqual(next(w for w in busy if w["skill"] == "walk_slow")["status"], "training")
        # Legacy rows without "queued" stay queued; manual rows with "queued": False stay out until Start (or active).
        manual_behaviours = {
            "unitree_r1_a5/walk_slow": {
                "id": "unitree_r1_a5_walk_slow",
                "creature": "unitree_r1_a5",
                "skill": "walk_slow",
                "importance": 8,
                "title": "Walk slowly",
                "queued": False,
            },
            "unitree_r1_a5/footwork": {
                "id": "unitree_r1_a5_footwork",
                "creature": "unitree_r1_a5",
                "skill": "footwork",
                "importance": 7,
                "title": "Footwork",
                "queued": True,
            },
        }
        manual_work = F.work_items(self.state, self.charter, manual_behaviours, [])
        self.assertIsNone(next((w for w in manual_work if w["id"] == "behaviour:unitree_r1_a5_walk_slow"), None))
        self.assertIsNotNone(next((w for w in manual_work if w["id"] == "behaviour:unitree_r1_a5_footwork"), None))
        manual_busy = F.work_items(
            self.state, self.charter, manual_behaviours, [{"creature": "unitree_r1_a5", "skill": "walk_slow"}]
        )
        self.assertEqual(next(w for w in manual_busy if w["skill"] == "walk_slow")["status"], "training")
        # Owner 2026-12-15: the app scan ranks the work; skills two apps need join it; every creature gets get_up.
        scan = Path(self.d.name) / "app_scan.json"
        scan.write_text(
            json.dumps(
                {
                    "scannedAt": "2026-12-15T00:00:00Z",
                    "apps": [
                        {"repo": "A", "creatures": [{"title": "worm"}]},
                        {"repo": "B"},
                        {"repo": "C", "error": "GitHub 500"},
                    ],
                    "needs": [
                        {"skill": "hold_centre", "apps": ["A", "B"], "score": 20, "known": True, "title": "Hold"},
                        {"skill": "jump_shot", "apps": ["A", "B"], "score": 16, "known": False, "title": "Jump shot"},
                        {"skill": "waist_twist", "apps": ["A"], "score": 9, "known": True, "title": "Twist"},
                    ],
                }
            ),
            encoding="utf-8",
        )
        orig_scan = F.APP_SCAN
        try:
            F.app_scan_ranking.__defaults__ = (scan,)
            ranked = {w["id"]: w for w in F.work_items(self.state, self.charter, {}, [])}
        finally:
            F.app_scan_ranking.__defaults__ = (orig_scan,)
        self.assertEqual(ranked["proposal:hold_centre"]["score"], 10.0, "2/2 readable apps at importance 10")
        self.assertEqual(ranked["scan:jump_shot"]["status"], "blocked", "a new skill needs code before it trains")
        self.assertNotIn("scan:waist_twist", ranked, "one app is not enough to queue a skill by itself")
        self.assertEqual(ranked["audience:audience_worm3"]["score"], 2.5, "a creature idea in 1/2 apps")
        self.assertEqual(ranked["every:audience_worm3-get_up"]["status"], "blocked")

        # Verify auto_generate_blocked_skills, auto_tune_failed_skills, and custom AI build_audience.
        with mock.patch.object(F.site_runs, "post", return_value={"ok": True}) as post:
            blocked = [{"status": "blocked", "behaviour": "grandma_get_up", "skill": "get_up"}]
            self.assertTrue(F.auto_generate_blocked_skills(blocked, self.state))
            self.assertEqual(post.call_args.args[0], "/api/global/behaviours/grandma_get_up/generate-skill")
        self.state.data["runs"]["run_fail_1"] = {
            "result": {
                "run_id": "run_fail_1",
                "behaviour": "grandma_box",
                "skill": "box",
                "verdict": "give_up",
                "failing": ["nominal"],
                "summary": "0/5 conditions",
                "not_ready_reasons": ["task_guard low"],
            }
        }
        behs = {"grandma/box": {"id": "grandma_box", "creature": "grandma", "skill": "box", "isGeneratedSkill": True}}
        with mock.patch.object(F.site_runs, "post", return_value={"ok": True}) as post:
            self.assertTrue(F.auto_tune_failed_skills(self.state, behs))
            self.assertIn("nominal", post.call_args.args[1]["feedback"])
            self.assertEqual(self.state.data["attempt_resets"]["grandma__box"], 1)
            self.assertFalse(F.auto_tune_failed_skills(self.state, behs), "tunes once per give_up run")
        with tempfile.TemporaryDirectory() as tmp_c:
            orig_creatures = F.CREATURES
            try:
                F.CREATURES = Path(tmp_c)
                with (
                    mock.patch.object(
                        F.site_runs,
                        "post",
                        side_effect=[
                            {"ok": True, "mjcf": "<mujoco/>", "kind": "free", "category": "object"},
                            {"id": "job1"},
                        ],
                    ),
                    mock.patch.object(
                        F, "_poll_model_import", side_effect=lambda _: (F.CREATURES / "lamp_test").mkdir()
                    ),
                ):
                    self.assertTrue(
                        F.build_audience({"id": "lamp_test", "preset": "custom", "title": "Lamp"}, self.state)
                    )
            finally:
                F.CREATURES = orig_creatures

        # Verify 1-model / 5-behavior focus loop and hard queue caps.
        with tempfile.TemporaryDirectory() as tmp_f:
            froot = Path(tmp_f)
            cdir = froot / "creatures"
            for cid, kind in (("model_done", "quadruped"), ("model_focus", "quadruped")):
                (cdir / cid).mkdir(parents=True)
                (cdir / cid / "contract.json").write_text(json.dumps({"kind": kind}), encoding="utf-8")
            brains_file = froot / "brains.json"
            brains_file.write_text(
                json.dumps(
                    {
                        "brains": [{"creature": "model_done", "skill": f"s{i}"} for i in range(5)]
                        + [{"creature": "model_focus", "skill": "stand"}]
                    }
                ),
                encoding="utf-8",
            )
            fstate = F.State(froot / "state")
            fcharter = {
                **self.charter,
                "model_focus": {
                    **self.charter["model_focus"],
                    "enabled": True,
                    "target_behaviors_per_model": 5,
                    "max_queued_models": 1,
                    "max_queued_behaviors": 5,
                },
            }
            focus, done, target = F.select_focus_model(
                fstate, fcharter, {}, creatures_dir=cdir, brains_path=brains_file
            )
            self.assertEqual((focus, done, target), ("model_focus", 1, 5))
            with mock.patch.object(F, "build_audience", return_value=True) as mock_build:
                focus2, done2, _ = F.ensure_focus_model(
                    fstate, fcharter, {}, creatures_dir=cdir, brains_path=brains_file
                )
                self.assertEqual((focus2, done2), ("model_focus", 1))
                mock_build.assert_not_called()
            added_skills = []
            with mock.patch.object(
                F, "add_behaviour", side_effect=lambda it, _: added_skills.append(it["skill"]) or it["skill"]
            ):
                self.assertTrue(
                    F.ensure_focus_behaviours(
                        "model_focus", fstate, fcharter, {}, creatures_dir=cdir, brains_path=brains_file
                    )
                )
            self.assertEqual(len(added_skills), 4, "1 complete + 4 added = 5 target")
            self.assertNotIn("stand", added_skills)
            # Never add behaviors for a 2nd model while another model already has active queued work.
            other_queued = {
                "other_model/walk": {
                    "id": "other_model_walk",
                    "creature": "other_model",
                    "skill": "walk",
                    "status": "not-trained",
                    "queued": True,
                }
            }
            other_added = []
            with mock.patch.object(
                F, "add_behaviour", side_effect=lambda it, _: other_added.append(it["skill"]) or it["skill"]
            ):
                self.assertFalse(
                    F.ensure_focus_behaviours(
                        "model_focus", fstate, fcharter, other_queued, creatures_dir=cdir, brains_path=brains_file
                    )
                )
            self.assertEqual(other_added, [])
            # select_focus_model stays on an already-queued model instead of switching to a 2nd model.
            (cdir / "other_model").mkdir(parents=True)
            (cdir / "other_model" / "contract.json").write_text(json.dumps({"kind": "quadruped"}), encoding="utf-8")
            stay_focus, _, _ = F.select_focus_model(
                fstate, fcharter, other_queued, creatures_dir=cdir, brains_path=brains_file
            )
            self.assertEqual(stay_focus, "other_model")
            fstate.data["focus_model"] = "model_focus"
            # cap_work_queue trims a 2-model, 7-item queue to 1 model and 5 items (preserving active training).
            raw_queue = [
                {"id": f"m1_{i}", "creature": "model_focus", "status": "training" if i == 6 else "queued"}
                for i in range(7)
            ] + [{"id": "m2_0", "creature": "other_model", "status": "queued"}]
            capped = F.cap_work_queue(raw_queue, fcharter)
            self.assertEqual(len(capped), 5)
            self.assertEqual({it["creature"] for it in capped}, {"model_focus"})
            self.assertTrue(any(it["id"] == "m1_6" and it["status"] == "training" for it in capped))
            # work_items pins focus_model to the front and suppresses non-focus proposals/audience.
            fbeh = {
                "model_focus/hold_centre": {
                    "id": "model_focus_hold_centre",
                    "creature": "model_focus",
                    "skill": "hold_centre",
                    "importance": 5,
                    "title": "Hold",
                },
                "model_done/extra": {
                    "id": "model_done_extra",
                    "creature": "model_done",
                    "skill": "walk",
                    "importance": 10,
                    "title": "Extra",
                },
            }
            fwork = F.work_items(fstate, fcharter, fbeh, [])
            self.assertEqual(fwork[0]["creature"], "model_focus")
            self.assertFalse(
                any(w["kind"] in ("proposal", "audience", "every") and w["creature"] != "model_focus" for w in fwork)
            )
            # maybe_launch refuses to launch non-focus queued work when focus_model is blocked on skill gen.
            blocked_focus_work = [
                {
                    "id": "b1",
                    "creature": "model_focus",
                    "skill": "sit_down",
                    "status": "blocked",
                    "kind": "behaviour",
                    "title": "Sit",
                },
                {
                    "id": "b2",
                    "creature": "model_done",
                    "skill": "walk",
                    "status": "queued",
                    "kind": "behaviour",
                    "title": "Walk",
                },
            ]
            why = F.maybe_launch(
                None,
                fstate,
                fcharter,
                blocked_focus_work,
                fbeh,
                {"day_usd": 0.0, "day_cap_usd": 20.0, "month_usd": 0.0, "month_cap_usd": 30.0},
                site_up=True,
            )
            self.assertIn("model_focus", why or "")
            # Once every model reaches 5 complete behaviors (and queue is empty), ensure_focus_model creates a new one.
            brains_file.write_text(
                json.dumps(
                    {
                        "brains": [{"creature": "model_done", "skill": f"s{i}"} for i in range(5)]
                        + [{"creature": "model_focus", "skill": f"s{i}"} for i in range(5)]
                        + [{"creature": "other_model", "skill": f"s{i}"} for i in range(5)]
                    }
                ),
                encoding="utf-8",
            )
            with mock.patch.object(F, "build_audience", return_value=True) as mock_build:
                held_focus, _, _ = F.ensure_focus_model(
                    fstate, fcharter, other_queued, creatures_dir=cdir, brains_path=brains_file
                )
                self.assertEqual(held_focus, "other_model")
                mock_build.assert_not_called()
            ext_queued = {
                "ext_model/walk": {
                    "id": "ext_model_walk",
                    "creature": "ext_model",
                    "skill": "walk",
                    "status": "not-trained",
                    "queued": True,
                }
            }
            with mock.patch.object(F, "build_audience", return_value=True) as mock_build:
                blocked_focus, _, _ = F.ensure_focus_model(
                    fstate, fcharter, ext_queued, creatures_dir=cdir, brains_path=brains_file
                )
                self.assertIsNone(blocked_focus)
                mock_build.assert_not_called()
            with mock.patch.object(F, "build_audience", return_value=True) as mock_build:
                next_focus, next_done, next_target = F.ensure_focus_model(
                    fstate, fcharter, {}, creatures_dir=cdir, brains_path=brains_file
                )
                mock_build.assert_called_once()
                self.assertEqual((next_done, next_target), (0, 5))
                self.assertEqual(fstate.data["focus_model"], next_focus)
            # prune_completed_priorities drops completed/passing items while keeping incomplete ones.
            prune_path = froot / "priorities.json"
            prune_path.write_text(
                json.dumps(
                    {
                        "order": ["behaviour:spider_stand", "behaviour:grandma_box"],
                        "labels": {"behaviour:spider_stand": "Spider", "behaviour:grandma_box": "Box"},
                    }
                ),
                encoding="utf-8",
            )
            prune_behaviours = {
                "spider/stand": {
                    "id": "spider_stand",
                    "creature": "spider",
                    "skill": "stand",
                    "status": "in-progress",
                    "best": {"cornersPassed": 5, "cornersTotal": 5},
                },
                "grandma/box": {"id": "grandma_box", "creature": "grandma", "skill": "box", "status": "in-progress"},
            }
            self.assertTrue(F.prune_completed_priorities(prune_behaviours, prune_path))
            pruned_data = json.loads(prune_path.read_text(encoding="utf-8"))
            self.assertEqual(pruned_data["order"], ["behaviour:grandma_box"])
            self.assertNotIn("behaviour:spider_stand", pruned_data["labels"])
            # every_creature skips skills whose bodyTypes exclude the creature's contract kind.
            for cid, kind in (("audience_spider8", "arachnid"), ("go2", "quadruped")):
                (cdir / cid).mkdir(parents=True, exist_ok=True)
                (cdir / cid / "contract.json").write_text(json.dumps({"kind": kind}), encoding="utf-8")
            bt_state = F.State(froot / "bt_state.json")
            bt_state.data["skill_body_types_cache"] = {"get_up": ["quadruped"]}
            bt_charter = {
                "creature": "unitree_r1_a5",
                "max_attempts": 3,
                "model_focus": {"enabled": False},
                "app_scan": {"rank": False},
                "every_creature": {"skills": [{"skill": "get_up", "score": 6, "title": "Get up"}]},
                "audience": {
                    "members": [
                        {"id": "audience_spider8", "title": "Spider", "skill": "walk"},
                        {"id": "go2", "title": "Go2", "skill": "walk"},
                    ]
                },
            }
            bt_ids = {it["id"] for it in F.work_items(bt_state, bt_charter, {}, [], creatures_dir=cdir)}
            self.assertNotIn("every:audience_spider8-get_up", bt_ids)
            self.assertIn("every:go2-get_up", bt_ids)
            # app_scan_ranking exposes per-creature repo needs and ensure_focus_behaviours prefers them over templates.
            scan_path = froot / "app_scan.json"
            scan_path.write_text(
                json.dumps(
                    {
                        "owner": "punkouter27",
                        "scannedAt": "2026-12-27T00:00:00Z",
                        "apps": [
                            {
                                "repo": "PoRaceUnreal",
                                "locked_creatures": ["go2"],
                                "moves": [
                                    {"skill": "banked_turn", "title": "Banked turn", "importance": 9, "known": False}
                                ],
                            }
                        ],
                        "needs": [
                            {
                                "skill": "banked_turn",
                                "title": "Banked turn",
                                "known": False,
                                "apps": ["PoRaceUnreal"],
                                "creatures": ["go2"],
                                "score": 9,
                                "why": "PoRaceUnreal: banked turns",
                            }
                        ],
                    }
                ),
                encoding="utf-8",
            )
            ranked = F.app_scan_ranking(scan_path)
            self.assertEqual(ranked["by_creature"]["go2"][0]["skill"], "banked_turn")
            focus_bt_charter = {
                "max_attempts": 3,
                "model_focus": {
                    "enabled": True,
                    "target_behaviors_per_model": 1,
                    "max_queued_models": 1,
                    "max_queued_behaviors": 5,
                    "behavior_templates": {"quadruped": [{"skill": "hop_in_place", "title": "Hop"}]},
                },
            }
            with mock.patch.object(F, "add_behaviour", return_value="go2_banked_turn") as mock_add:
                self.assertTrue(
                    F.ensure_focus_behaviours(
                        "go2",
                        bt_state,
                        focus_bt_charter,
                        {},
                        creatures_dir=cdir,
                        brains_path=brains_file,
                        app_scan_path=scan_path,
                    )
                )
                self.assertEqual(mock_add.call_args[0][0]["skill"], "banked_turn")

    def test_recipes_adjust_after_a_failed_attempt_and_jobs_are_one_brain(self):
        item = {
            "id": "behaviour:x",
            "title": "Walk slowly",
            "creature": "unitree_r1_a5",
            "skill": "walk_slow",
            "importance": 8,
        }
        plan = F.recipe(item, self.state, self.charter)
        self.assertIn("--cpu", plan["flags"])
        self.state.data["runs"]["r"] = {
            "plan": {"creature": "unitree_r1_a5", "skill": "walk_slow"},
            "result": {
                "run_id": "r",
                "skill": "walk_slow",
                "failing": ["push"],
                "rehearsal": {"free": "fail: trip"},
                "finished_at": "x",
            },
        }
        again = F.recipe(item, self.state, self.charter)
        rs = again["flags"][again["flags"].index("--reward-scale") + 1]
        self.assertIn("fall=80", rs)
        self.assertIn("action_rate=1", rs)
        self.assertEqual(again["flags"][again["flags"].index("--push-on-prob") + 1], "0.99")
        job = F.job_for(item, again, self.charter)
        self.assertEqual(F.trainer_args(job["command"].replace("{run_id}", "r"))["skill"], "walk_slow")
        with mock.patch.object(F, "_creature_kind", side_effect=lambda c: "arachnid" if "spider" in c else "free"):
            spider = F.recipe({"creature": "audience_spider8", "skill": "stand"}, self.state, self.charter)
        srs = spider["flags"][spider["flags"].index("--reward-scale") + 1]
        self.assertIn("alive=3", srs)
        self.assertIn("action_l2=0.25", srs)
        self.assertEqual(spider["flags"][spider["flags"].index("--init-std") + 1], "0.5")
        worm = F.recipe({"creature": "audience_worm3", "skill": "crawl_patrol"}, self.state, self.charter)
        wrs = worm["flags"][worm["flags"].index("--reward-scale") + 1]
        self.assertIn("track_lin_vel_xy=5", wrs)
        self.assertIn("action_l2=0.05", wrs)
        self.assertEqual(worm["flags"][worm["flags"].index("--init-std") + 1], "1.5")
        # Non-R1 adapts on failed retry; app_scene (dribble) avoids R1 push-heavy balance flags
        self.state.data["runs"]["g1"] = {
            "plan": {"creature": "grandma", "skill": "stand"},
            "result": {"run_id": "g1", "skill": "stand", "failing": ["push"], "verdict": "retry", "finished_at": "x"},
        }
        g_retry = F.recipe({"creature": "grandma", "skill": "stand"}, self.state, self.charter)
        self.assertIn("--push-on-prob", g_retry["flags"])
        self.assertEqual(g_retry["hours"], 4.0)
        dribble = F.recipe({"creature": "unitree_r1_a5", "skill": "dribble"}, self.state, self.charter)
        self.assertNotIn("--push-on-prob", dribble["flags"])
        # All 8 RL Matrix (_mx_*) behaviours sharing (creature, skill) stay distinct in work_items and cap_work_queue.
        matrix_behs = {}
        combos = [
            ("ppo", False, False, False), ("amp", False, False, True),
            ("lora", False, True, False), ("lora_amp", False, True, True),
            ("sm", True, False, False), ("sm_amp", True, False, True),
            ("sm_lora", True, True, False), ("all3", True, True, True),
        ]
        for slug, sm, lora, amp in combos:
            bid = f"unitree_r1_a5_walk_mx_{slug}"
            matrix_behs[F._behaviour_dict_key("unitree_r1_a5", "walk", bid)] = {
                "id": bid, "creature": "unitree_r1_a5", "skill": "walk",
                "title": f"Walk [{slug}]", "importance": 6, "status": "not-trained",
                "queued": True, "useSuperMimic": sm, "useLoRaPeft": lora, "useAmpStyle": amp,
            }
        with mock.patch.object(F, "owner_controls", return_value={"paused": False, "auto_create": False}):
            mx_items = F.cap_work_queue(F.work_items(self.state, self.charter, matrix_behs, []), self.charter)
        self.assertEqual(len(mx_items), 8)
        mx_by_id = {it["behaviour"]: F.recipe(it, self.state, self.charter)["flags"] for it in mx_items}
        self.assertNotIn("--algo", mx_by_id["unitree_r1_a5_walk_mx_ppo"])
        self.assertIn("--algo", mx_by_id["unitree_r1_a5_walk_mx_all3"])
        self.assertIn("--peft-rank", mx_by_id["unitree_r1_a5_walk_mx_all3"])
        self.assertIn("--amp-motions", mx_by_id["unitree_r1_a5_walk_mx_all3"])
        # Per-job tarball excludes prune unrelated creatures and seed folders
        with tempfile.TemporaryDirectory() as td:
            root = Path(td)
            (root / "creatures" / "grandma").mkdir(parents=True)
            (root / "creatures" / "unitree_r1_a5").mkdir(parents=True)
            (root / "guard_seeds" / "r1_stand_guarded_1").mkdir(parents=True)
            (root / "factory_seeds" / "grandma__stand").mkdir(parents=True)
            (root / "factory_seeds" / "other__walk").mkdir(parents=True)
            seed = root / "factory_seeds" / "grandma__stand" / "latest.pt"
            seed.write_bytes(b"pt")
            ex = F.job_excludes(
                {"creature": "grandma", "seed": seed},
                root / "creatures",
                root / "guard_seeds",
                root / "factory_seeds",
            )
            self.assertIn("PoPunkouterSoftware/unite/creatures/unitree_r1_a5", ex)
            self.assertNotIn("PoPunkouterSoftware/unite/creatures/grandma", ex)
            self.assertIn("PoPunkouterSoftware/unite/guard_seeds", ex)
            self.assertIn("PoPunkouterSoftware/unite/factory_seeds/other__walk", ex)
            self.assertNotIn("PoPunkouterSoftware/unite/factory_seeds/grandma__stand", ex)

    def test_recipes_use_staged_curriculum_unseeded_reset_optimizer_and_accumulate_fixes(self):
        # Unseeded creature starts with staged curriculum (not full_earth from iter 1)
        orig_seeds = F.SEEDS
        try:
            F.SEEDS = Path(self.d.name) / "empty_seeds"
            worm = F.recipe({"creature": "audience_worm3", "skill": "crawl_patrol"}, self.state, self.charter)
        finally:
            F.SEEDS = orig_seeds
        self.assertEqual(worm["flags"][worm["flags"].index("--curriculum") + 1], "staged")
        self.assertNotIn("--reset-optimizer", worm["flags"])

        # Seeded R1 run uses full curriculum + --reset-optimizer so decayed checkpoint lr is not inherited
        with tempfile.TemporaryDirectory() as td:
            seeds = Path(td) / "factory_seeds"
            seed_file = seeds / "unitree_r1_a5__hold_centre" / "latest.pt"
            seed_file.parent.mkdir(parents=True)
            seed_file.write_bytes(b"pt")
            orig_seeds = F.SEEDS
            orig_repo = F.REPO
            try:
                F.SEEDS = seeds
                # Point REPO so relative_to(REPO / "unite") resolves cleanly
                fake_repo = Path(td)
                (fake_repo / "unite").mkdir(exist_ok=True)
                seed_in_unite = fake_repo / "unite" / "factory_seeds" / "unitree_r1_a5__hold_centre" / "latest.pt"
                seed_in_unite.parent.mkdir(parents=True)
                seed_in_unite.write_bytes(b"pt")
                F.REPO = fake_repo
                F.SEEDS = fake_repo / "unite" / "factory_seeds"

                # Attempt 1 failed motor_weak + push; attempt 2 fixed motor_weak but still failed push
                self.state.data["runs"]["h1"] = {
                    "plan": {"creature": "unitree_r1_a5", "skill": "hold_centre"},
                    "result": {
                        "run_id": "h1",
                        "skill": "hold_centre",
                        "failing": ["motor_weak", "push"],
                        "rehearsal": {},
                        "verdict": "retry",
                        "finished_at": "2026-12-15T10:00:00Z",
                    },
                }
                self.state.data["runs"]["h2"] = {
                    "plan": {"creature": "unitree_r1_a5", "skill": "hold_centre"},
                    "result": {
                        "run_id": "h2",
                        "skill": "hold_centre",
                        "failing": ["push"],
                        "rehearsal": {},
                        "verdict": "retry",
                        "finished_at": "2026-12-15T12:00:00Z",
                    },
                }
                h3 = F.recipe({"creature": "unitree_r1_a5", "skill": "hold_centre"}, self.state, self.charter)
            finally:
                F.SEEDS = orig_seeds
                F.REPO = orig_repo

        self.assertEqual(h3["flags"][h3["flags"].index("--curriculum") + 1], "full")
        self.assertIn("--reset-optimizer", h3["flags"])
        self.assertEqual(h3["flags"][h3["flags"].index("--iters") + 1], "3000")
        rs = h3["flags"][h3["flags"].index("--reward-scale") + 1]
        # Cumulative: keeps motor_weak torque_l2 bump from h1 (3 + 1.5 = 4.5)
        # and escalates fall for 2 push fails (80 + 40 = 120)
        self.assertIn("torque_l2=4.5", rs)
        self.assertIn("fall=120", rs)

        # Non-R1 (grandma) escalates push + slope fixes across retries
        self.state.data["runs"]["g1"] = {
            "plan": {"creature": "grandma", "skill": "stand"},
            "result": {
                "run_id": "g1",
                "skill": "stand",
                "failing": ["push", "slope"],
                "verdict": "retry",
                "finished_at": "t1",
            },
        }
        self.state.data["runs"]["g2"] = {
            "plan": {"creature": "grandma", "skill": "stand"},
            "result": {
                "run_id": "g2",
                "skill": "stand",
                "failing": ["push", "slope"],
                "verdict": "retry",
                "finished_at": "t2",
            },
        }
        g3 = F.recipe({"creature": "grandma", "skill": "stand"}, self.state, self.charter)
        grs = g3["flags"][g3["flags"].index("--reward-scale") + 1]
        self.assertEqual(g3["flags"][g3["flags"].index("--iters") + 1], "3000")
        self.assertEqual(g3["flags"][g3["flags"].index("--push-on-prob") + 1], "0.95")
        self.assertEqual(g3["flags"][g3["flags"].index("--slope-on-prob") + 1], "0.95")
        self.assertIn("fall=40", grs)
        self.assertIn("upright=2.5", grs)
        # Locomotion slope retries also boost track_lin_vel_xy so policies keep pace uphill.
        self.state.data["runs"]["sp1"] = {
            "plan": {"creature": "audience_spider8", "skill": "walk"},
            "result": {"run_id": "sp1", "skill": "walk", "failing": ["slope"], "verdict": "retry", "finished_at": "t1"},
        }
        self.state.data["runs"]["sp2"] = {
            "plan": {"creature": "audience_spider8", "skill": "walk"},
            "result": {"run_id": "sp2", "skill": "walk", "failing": ["slope"], "verdict": "retry", "finished_at": "t2"},
        }
        sp3 = F.recipe({"creature": "audience_spider8", "skill": "walk"}, self.state, self.charter)
        sprs = sp3["flags"][sp3["flags"].index("--reward-scale") + 1]
        self.assertIn("upright=2.5", sprs)
        self.assertIn("track_lin_vel_xy=2.5", sprs)
        self.assertIn("fall=20", sprs)
        # Base-skill warm start, nominal-fail velocity boost, scratch-only get_up, and ensure_base_seed.
        import hashlib
        import subprocess

        self.assertIsNone(F._base_skill_of("get_up"))
        self.assertEqual(
            F._base_behaviours_for("go2", "trotting_pace", "--resume-from ../factory_seeds/go2__walk/latest.pt"),
            ["Stand", "Walk"],
        )
        with tempfile.TemporaryDirectory() as td:
            fake_repo = Path(td)
            seed_file = fake_repo / "unite" / "factory_seeds" / "go2__walk" / "latest.pt"
            seed_file.parent.mkdir(parents=True)
            seed_file.write_bytes(b"pt")
            other_seed = fake_repo / "unite" / "factory_seeds" / "go2__sit_down" / "latest.pt"
            other_seed.parent.mkdir(parents=True)
            other_seed.write_bytes(b"pt")
            gen_dir = fake_repo / "unite" / "skills" / "generated"
            gen_dir.mkdir(parents=True)
            (gen_dir / "trotting_pace.json").write_text(
                json.dumps({"id": "trotting_pace", "base": "walk"}), encoding="utf-8"
            )
            st = F.State(fake_repo / "state")
            st.data["runs"]["t1"] = {
                "plan": {"creature": "go2", "skill": "trotting_pace"},
                "result": {
                    "run_id": "t1",
                    "skill": "trotting_pace",
                    "corners_total": 5,
                    "failing": ["nominal", "friction_lo", "push", "slope", "rough"],
                    "verdict": "retry",
                    "finished_at": "2026-12-28T03:38:35Z",
                },
            }
            orig_repo, orig_seeds, orig_gen = F.REPO, F.SEEDS, F.GENERATED
            try:
                F.REPO = fake_repo
                F.SEEDS = fake_repo / "unite" / "factory_seeds"
                F.GENERATED = gen_dir
                plan = F.recipe({"creature": "go2", "skill": "trotting_pace"}, st, self.charter)
                self.assertEqual(plan["seed"], seed_file)
                self.assertEqual(plan["flags"][plan["flags"].index("--curriculum") + 1], "full")
                self.assertEqual(
                    plan["flags"][plan["flags"].index("--resume-from") + 1],
                    "../factory_seeds/go2__walk/latest.pt",
                )
                self.assertIn("--reset-optimizer", plan["flags"])
                rs = plan["flags"][plan["flags"].index("--reward-scale") + 1]
                self.assertIn("track_lin_vel_xy=2.5", rs)
                self.assertNotIn("fall=", rs)
                self.assertNotIn("upright=", rs)
                self.assertNotIn("joint_limit=", rs)
                ex = F.job_excludes(
                    {"creature": "go2", "seed": seed_file},
                    fake_repo / "unite" / "creatures",
                    fake_repo / "unite" / "guard_seeds",
                    fake_repo / "unite" / "factory_seeds",
                )
                self.assertIn("PoPunkouterSoftware/unite/factory_seeds/go2__sit_down", ex)
                self.assertNotIn("PoPunkouterSoftware/unite/factory_seeds/go2__walk", ex)
            finally:
                F.REPO, F.SEEDS, F.GENERATED = orig_repo, orig_seeds, orig_gen

            payload = b"fake-ckpt-bytes"
            sha = hashlib.sha256(payload).hexdigest()
            brains_path = fake_repo / "brains.json"
            brains_path.write_text(
                json.dumps(
                    {
                        "brains": [
                            {
                                "name": "go2_walk_v1",
                                "creature": "go2",
                                "skill": "walk",
                                "status": "release",
                                "ready": True,
                                "policy_sha256": "abc123",
                                "blob": "stpobrains/brains/go2/abc123/",
                                "files": ["policy.onnx", "latest.pt"],
                                "checkpoint": "latest.pt",
                                "checkpoint_sha256": sha,
                                "published": "2026-12-22",
                            }
                        ]
                    }
                ),
                encoding="utf-8",
            )
            seeds_dir = fake_repo / "seeds"
            cache_root = fake_repo / "cache"
            cached = cache_root / "go2" / "abc123" / "latest.pt"
            cached.parent.mkdir(parents=True)
            cached.write_bytes(payload)
            got = F.ensure_base_seed("go2", "walk", seeds_dir=seeds_dir, brains_path=brains_path, cache_root=cache_root)
            self.assertEqual(got, seeds_dir / "go2__walk" / "latest.pt")
            self.assertEqual(got.read_bytes(), payload)

            seeds_dir2 = fake_repo / "seeds2"
            cache_root2 = fake_repo / "cache2"

            def fake_run(argv, **_kw):
                out_file = Path(argv[argv.index("--file") + 1])
                out_file.write_bytes(payload)
                return subprocess.CompletedProcess(argv, 0, "", "")

            orig_find_az, orig_run = F._find_az, F.subprocess.run
            try:
                F._find_az = lambda: "az"
                F.subprocess.run = fake_run
                got2 = F.ensure_base_seed(
                    "go2", "walk", seeds_dir=seeds_dir2, brains_path=brains_path, cache_root=cache_root2
                )
            finally:
                F._find_az, F.subprocess.run = orig_find_az, orig_run
            self.assertEqual(got2, seeds_dir2 / "go2__walk" / "latest.pt")
            self.assertEqual(got2.read_bytes(), payload)
        # GCP GPU jobs use Warp backend + CUDA setup and run_info preserves explicit gpu device.
        gpu_job = F.job_for(
            {"title": "Get up"},
            {
                "creature": "go2",
                "skill": "get_up",
                "hours": 3.5,
                "flags": [
                    "--creature",
                    "go2",
                    "--skill",
                    "get_up",
                    "--cpu",
                    "--resume-from",
                    "../seed.pt",
                    "--skill-spec",
                    "../skills/generated/get_up.json",
                ],
            },
            self.charter,
            device="gpu",
        )
        self.assertEqual(gpu_job["id"], "factory_go2_get_up_gpu")
        self.assertEqual(gpu_job["device"], "gpu")
        self.assertIn("--backend warp", gpu_job["command"])
        self.assertNotIn("--cpu", gpu_job["command"])
        self.assertIn("--resume-from ../seed.pt", gpu_job["command"])
        self.assertIn("--skill-spec ../skills/generated/get_up.json", gpu_job["command"])
        self.assertIn("mujoco-warp", gpu_job["setup"])
        self.state.data["runs"]["r_gpu_explicit"] = {
            "device": "gpu",
            "env": {"JOB_ID": "factory_go2_get_up", "COMMAND": "", "SETUP": ""},
        }
        self.assertEqual(F.run_info(None, self.state, "r_gpu_explicit")["device"], "gpu")

    def test_posture_skills_train_like_the_posture_pipelines_and_retries_continue(self):
        self.assertTrue({"arm_reach", "cheer", "supine_glute_bridge"} <= F.posture_skills())
        self.assertFalse({"stand", "walk"} & F.posture_skills())
        item = {"creature": "unitree_r1_a5", "skill": "cheer"}
        orig_seeds, orig_repo = F.SEEDS, F.REPO
        try:
            F.REPO = Path(self.d.name)
            F.SEEDS = F.REPO / "unite" / "factory_seeds"
            new = F.recipe(item, self.state, self.charter)
            seed = F.SEEDS / "unitree_r1_a5__cheer" / "latest.pt"
            seed.parent.mkdir(parents=True)
            seed.write_bytes(b"pt")
            retry = F.recipe(item, self.state, self.charter)
        finally:
            F.SEEDS, F.REPO = orig_seeds, orig_repo
        for plan in (new, retry):
            for flag in ("--reward-scale", "--push-on-prob", "--cpu", "--reset-optimizer"):
                self.assertNotIn(flag, plan["flags"])
            self.assertEqual(plan["flags"][plan["flags"].index("--init-std") + 1], "0.2")
            self.assertEqual(plan["warp_iters"], 1500)
        self.assertEqual(new["flags"][new["flags"].index("--reference-warmup") + 1], "150")
        self.assertIsNone(new["seed"])
        self.assertNotIn("--reference-warmup", retry["flags"])
        self.assertEqual(retry["seed"], seed)
        self.assertIn("../factory_seeds/unitree_r1_a5__cheer/latest.pt", retry["flags"])


class StartPlan(unittest.TestCase):
    """When each queued item should start (owner, 2026-12-16: the Training page shows when and where)."""

    NOW = F.parse_iso("2026-12-17T04:00:00Z")

    def setUp(self):
        self.d = tempfile.TemporaryDirectory()
        self.addCleanup(self.d.cleanup)
        self.state = F.State(Path(self.d.name))
        self.charter = {**F.load_charter(), "cycle_minutes": 15}
        # Colab runs cheer by hand (just started: a typical 40 min), Google Cloud is 80% through Kim's stand.
        self.training = [
            {"device": "colab_gpu", "owner": "manual", "creature": "unitree_r1_a5", "skill": "cheer", "elapsed_s": 300,
             "iter": 0, "iters": 1500},
            {"device": "cpu", "owner": "factory", "creature": "kim", "skill": "stand", "elapsed_s": 4000,
             "iter": 2400, "iters": 3000},
        ]  # fmt: skip

    def plan(self, work, **kw):
        args = {"now": self.NOW, "next_cycle": F.parse_iso("2026-12-17T04:10:00Z"),
                "lanes_on": {"colab_gpu": True, "cloud": True}, "launching": True, **kw}  # fmt: skip
        return F.plan_starts(work, self.training, self.state, self.charter, **args)

    @staticmethod
    def item(skill, status="queued", creature="unitree_r1_a5"):
        return {"id": f"behaviour:{creature}_{skill}", "creature": creature, "skill": skill, "status": status}

    def test_each_item_starts_at_a_check_on_the_first_free_lane_in_list_order(self):
        kick = self.item("kick", creature="kim")
        cheer = self.item("cheer")
        blocked = self.item("walk", "blocked")
        hold = self.item("hold_centre")
        out = self.plan([kick, cheer, blocked, hold])
        # Google Cloud frees at 04:16:40 -> the 04:25 check; Colab frees at 04:35 but waits 15 min after a hand run.
        self.assertEqual((kick["starts_at"], kick["lane"]), ("2026-12-17T04:25:00Z", "cloud"))
        self.assertEqual(
            (cheer["starts_at"], cheer["lane"]), ("2026-12-17T04:55:00Z", "colab_gpu"), "stand skills: Colab only"
        )
        self.assertIsNone(blocked["starts_at"])
        # hold_centre never runs on Colab: after Kick's typical 90 min on Google Cloud.
        self.assertEqual((hold["starts_at"], hold["lane"]), ("2026-12-17T05:55:00Z", "cloud"))
        colab = next(lane for lane in out["lanes"] if lane["id"] == "colab_gpu")
        self.assertEqual(
            (colab["busy_until"], colab["manual"], colab["skill"]), ("2026-12-17T04:35:00Z", True, "cheer")
        )

    def test_nothing_is_planned_while_paused_or_with_no_lane_for_it(self):
        kick = self.item("kick", creature="kim")
        self.plan([kick], launching=False)
        self.assertIsNone(kick["starts_at"])
        cheer = self.item("cheer")
        self.plan([cheer], lanes_on={"colab_gpu": False, "cloud": True})
        self.assertIsNone(cheer["starts_at"], "a stand skill never starts on Google Cloud")

        merged = F.merge_controls(
            {
                "paused": False,
                "paused_at": "2026-12-15T04:00:00Z",
                "auto_create": False,
                "auto_create_at": "2026-12-15T06:00:00Z",
                "answers": {"q1": {"text": "old", "at": "2026-12-15T03:00:00Z"}},
            },
            {
                "paused": True,
                "paused_at": "2026-12-15T05:00:00Z",
                "auto_create": True,
                "auto_create_at": "2026-12-15T04:00:00Z",
                "answers": {
                    "q1": {"text": "new", "at": "2026-12-15T05:00:00Z"},
                    "q2": {"text": "cloud", "at": "2026-12-15T05:00:00Z"},
                },
            },
        )
        self.assertTrue(merged["paused"])
        self.assertFalse(merged["auto_create"])
        self.assertEqual(merged["answers"]["q1"]["text"], "new")
        self.assertEqual(merged["answers"]["q2"]["text"], "cloud")

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            controls = root / "controls.json"
            controls.write_text(json.dumps({"paused": True, "paused_at": "2026-12-15T05:00:00Z"}), encoding="utf-8")
            old_dir = root / "runs" / "colab_old"
            new_dir = root / "runs" / "colab_new"
            old_dir.mkdir(parents=True)
            new_dir.mkdir(parents=True)
            (old_dir / "colab_status.json").write_text(
                json.dumps({"run_id": "colab_old", "status": "running", "started_at": "2026-12-15T04:00:00Z"}),
                encoding="utf-8",
            )
            (new_dir / "colab_status.json").write_text(
                json.dumps({"run_id": "colab_new", "status": "running", "started_at": "2026-12-15T06:00:00Z"}),
                encoding="utf-8",
            )
            with mock.patch.object(F.COLAB, "stop_run") as stop_run:
                stopped = F.stop_colab_runs_if_paused(controls, root / "runs")
            self.assertEqual(stopped, 1)
            stop_run.assert_called_once_with("colab_old")
            old_st = json.loads((old_dir / "colab_status.json").read_text(encoding="utf-8"))
            new_st = json.loads((new_dir / "colab_status.json").read_text(encoding="utf-8"))
            self.assertEqual(old_st["status"], "finished")
            self.assertEqual(new_st["status"], "running")

            charter_p = root / "unite_factory.json"
            charter_p.write_text(json.dumps({"requests": [{"id": "mesh-existing"}]}), encoding="utf-8")
            cloud_payload = {
                "requests": [
                    {"id": "mesh-existing", "kind": "asset", "title": "Existing"},
                    {"id": "mesh-cloud-new", "kind": "asset", "title": "Cloud Robot"},
                ]
            }
            with mock.patch.object(F, "_azure_download_factory_doc", return_value=(True, cloud_payload)):
                self.assertEqual(F.sync_requests_from_azure(charter_p), 1)
                self.assertEqual(F.sync_requests_from_azure(charter_p), 0)
            saved_ids = [r["id"] for r in json.loads(charter_p.read_text(encoding="utf-8"))["requests"]]
            self.assertEqual(saved_ids, ["mesh-existing", "mesh-cloud-new"])

        runner_src = F.COLAB.build_remote_runner_py(
            "factory_colab_test_1",
            "audience_spider8_walk",
            ["--creature", "audience_spider8", "--skill", "walk"],
            status_template={"run_id": "factory_colab_test_1", "creature": "audience_spider8", "skill": "walk"},
        )
        compile(runner_src, "colab_runner.py", "exec")
        self.assertIn("x-ms-blob-type", runner_src)
        self.assertIn("colab_status.json", runner_src)
        self.assertIn("policy.training.json", runner_src)
        self.assertIn("AZURE_CFG_PATH.unlink()", runner_src)
        self.assertIn("runtime.unassign()", runner_src)


class LaunchChoice(unittest.TestCase):
    """Which queued item starts, with every cloud call replaced."""

    def setUp(self):
        self.d = tempfile.TemporaryDirectory()
        self.addCleanup(self.d.cleanup)
        self.state = F.State(Path(self.d.name))
        self.charter = {**F.load_charter(), "launching": True, "devices": ["colab_gpu", "cpu"]}
        self.budget = {"day_usd": 0, "day_cap_usd": 100, "month_usd": 0, "month_cap_usd": 100}
        self.work = [
            {"id": f"behaviour:{s}", "kind": "behaviour", "title": s, "creature": "unitree_r1_a5", "skill": s,
             "status": "queued", "behaviour": s, "importance": 5} for s in ("cheer", "walk_slow")]  # fmt: skip
        self.cloud = mock.Mock(**{"cpu_vm_busy.return_value": False})

    def launch(self, *, colab_ready=True, devices=None, work=None, **lanes):
        with (
            mock.patch.object(F, "owner_controls", return_value={"paused": False, "devices": devices}),
            mock.patch.object(F, "Q") as q,
            mock.patch.object(F.COLAB, "is_colab_ready", return_value=(colab_ready, "test", None)),
            mock.patch.object(F.COLAB, "launch_detached_run") as colab,
        ):
            q.load_jobs.return_value = {
                "defaults": {},
                "jobs": [
                    {
                        "id": self.charter.get("job_template", "unite_r1_walk_slow_cpu"),
                        "source": "PoPunkouterSoftware",
                    }
                ],
            }
            why = F.maybe_launch(self.cloud, self.state, self.charter, work or self.work, {}, self.budget, **lanes)
        return why, colab, q.launch

    def test_a_posture_skill_goes_to_colab_with_its_own_length(self):
        why, colab, gcp = self.launch()
        self.assertIsNone(why)
        self.assertEqual((colab.call_args.kwargs["skill"], colab.call_args.kwargs["warp_iters"]), ("cheer", 1500))
        gcp.assert_not_called()

    def test_standing_retry_gets_longer_colab_gpu_run(self):
        self.state.data["runs"]["w1"] = {
            "plan": {"creature": "unitree_r1_a5", "skill": "walk_slow"},
            "result": {"run_id": "w1", "skill": "walk_slow", "failing": ["push"], "verdict": "retry"},
        }
        why, colab, gcp = self.launch(work=self.work[1:])
        self.assertIsNone(why)
        self.assertEqual((colab.call_args.kwargs["skill"], colab.call_args.kwargs["warp_iters"]), ("walk_slow", 2000))
        gcp.assert_not_called()

    def test_a_posture_skill_waits_for_colab_without_holding_up_google_cloud(self):
        for case in ({"colab_busy": True}, {"colab_ready": False}, {"devices": ["cpu"]}):
            with self.subTest(case):
                why, colab, gcp = self.launch(**case)
                self.assertIsNone(why)
                colab.assert_not_called()
                self.assertIn("--skill walk_slow", gcp.call_args.args[1]["command"])

    def test_a_posture_skill_never_starts_on_a_cpu(self):
        why, colab, gcp = self.launch(colab_busy=True, work=self.work[:1])
        self.assertIn("GPU only", why)
        colab.assert_not_called()
        gcp.assert_not_called()

        # When cloud credits/budget are exhausted and laptop_cpu is enabled, maybe_launch falls back to local laptop.
        over_budget = {"day_usd": 20, "day_cap_usd": 20, "month_usd": 30, "month_cap_usd": 30}
        fb_controls = {"paused": False, "devices": ["colab_gpu", "cpu", "laptop_cpu"]}
        with (
            mock.patch.object(F, "owner_controls", return_value=fb_controls),
            mock.patch.object(F, "Q") as q,
            mock.patch.object(F.COLAB, "is_colab_ready", return_value=(False, "out of CU", None)),
            mock.patch.object(F, "has_local_nvidia_gpu", return_value=False),
            mock.patch.object(F.site_runs, "post", return_value={"runId": "local_fallback_1"}) as post,
        ):
            q.load_jobs.return_value = {"defaults": {}, "jobs": []}
            why_fb = F.maybe_launch(self.cloud, self.state, self.charter, self.work[1:], {}, over_budget, site_up=True)
        self.assertIsNone(why_fb)
        post.assert_called_once_with("/api/global/behaviours/walk_slow/train", {"target": "laptop"}, timeout=30.0)


class ColabCliBridgeTests(unittest.TestCase):
    def test_uploaded_trainer_files_replace_the_cloned_ones_before_training(self):
        runner = F.COLAB.build_remote_runner_py("r", "s", ["--skill", "cheer"], ["unite_train.py"])
        compile(runner, "runner", "exec")
        self.assertIn('TOOL_FILES = ["unite_train.py"]', runner)
        self.assertLess(runner.index("git clone"), runner.index("for name in TOOL_FILES"))
        self.assertLess(runner.index("for name in TOOL_FILES"), runner.index("sh(train_cmd"))
        self.assertIn("TOOL_FILES = []", F.COLAB.build_remote_runner_py("r", "s", []))
        sk_runner = F.COLAB.build_remote_runner_py(
            "r", "s", ["--skill", "get_up"], skill_files=["get_up.json", "get_up.py"]
        )
        compile(sk_runner, "sk_runner", "exec")
        self.assertIn('SKILL_FILES = ["get_up.json", "get_up.py"]', sk_runner)
        self.assertIn("/content/gen_skill_", sk_runner)
        self.assertIn('REPO_DIR / "unite" / "skills" / "generated"', sk_runner)
        self.assertLess(sk_runner.index("git clone"), sk_runner.index("if SKILL_FILES:"))
        self.assertLess(sk_runner.index("if SKILL_FILES:"), sk_runner.index("sh(train_cmd"))

    def test_parse_usage_output_and_warp_flags(self):
        parsed = F.COLAB.parse_usage_output(
            "Current balance: 1241.55 compute units\nUsage rate: 9.70/hr\nActive assignments: 1\n"
        )
        self.assertEqual(parsed, {"balance_cu": 1241.55, "rate_cu_per_hr": 9.7, "active_assignments": 1})
        self.assertIsNone(F.COLAB.parse_usage_output("not signed in"))

        cpu_flags = [
            "--creature",
            "kim",
            "--skill",
            "stand",
            "--app",
            "UNITE",
            "--cpu",
            "--workers",
            "8",
            "--torch-threads",
            "2",
            "--steps",
            "64",
            "--num-envs",
            "128",
            "--iters",
            "2000",
            "--curriculum",
            "full",
            "--resume-from",
            "../factory_seeds/kim__stand/latest.pt",
            "--reset-optimizer",
        ]
        wf = F.COLAB.warp_flags_from_plan(cpu_flags, warp_iters=1200, remote_seed="/content/seed_latest.pt")
        self.assertNotIn("--cpu", wf)
        self.assertNotIn("--workers", wf)
        self.assertIn("--backend", wf)
        self.assertEqual(wf[wf.index("--backend") + 1], "warp")
        self.assertEqual(wf[wf.index("--num-envs") + 1], "4096")
        self.assertEqual(wf[wf.index("--iters") + 1], "1200")
        self.assertEqual(wf[wf.index("--resume-from") + 1], "/content/seed_latest.pt")
        self.assertIn("--reset-optimizer", wf)
        self.assertTrue(F.COLAB.warp_supported_skill("stand"))
        self.assertTrue(F.COLAB.warp_supported_skill("dribble"))
        self.assertFalse(F.COLAB.warp_supported_skill("hold_centre"))

    def test_judge_finished_colab_promotes_and_updates_seed(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            st = F.State(root / "state")
            charter = F.load_charter()
            runs_root = root / "cloud_runs"
            rid = "factory_colab_kim_stand_20261216_150000"
            run_dir = runs_root / rid
            brain_dir = run_dir / "kim_stand"
            brain_dir.mkdir(parents=True)
            eval_json = json.dumps({"flat": {"pass": True}, "slope": {"pass": True}})
            (brain_dir / "eval.json").write_text(eval_json, encoding="utf-8")
            (brain_dir / "policy.json").write_text(json.dumps({"ready": True}), encoding="utf-8")
            (brain_dir / "latest.pt").write_bytes(b"ckpt")
            summary_txt = "exit code : 0\nseconds : 600\nended : 2026-12-16T15:10:00Z\n"
            (run_dir / "SUMMARY.txt").write_text(summary_txt, encoding="utf-8")
            (run_dir / "colab_status.json").write_text(
                json.dumps(
                    {
                        "run_id": rid,
                        "slug": "kim_stand",
                        "creature": "kim",
                        "skill": "stand",
                        "behaviour": "kim_stand",
                        "status": "finished",
                        "exit_code": 0,
                        "started_at": "2026-12-16T15:00:00Z",
                        "ended_at": "2026-12-16T15:10:00Z",
                    }
                ),
                encoding="utf-8",
            )
            orig_seeds = F.SEEDS
            try:
                F.SEEDS = root / "seeds"
                F.judge_finished_colab(st, charter, {}, F.parse_iso("2026-12-16T00:00:00Z"), runs_root=runs_root)
            finally:
                F.SEEDS = orig_seeds
            res = st.data["runs"][rid]["result"]
            self.assertEqual(res["verdict"], "promote")
            self.assertEqual((res["corners_passed"], res["corners_total"]), (2, 2))
            self.assertTrue((root / "seeds" / "kim__stand" / "latest.pt").is_file())
            bud = F.spend(st, charter, [], now=F.parse_iso("2026-12-16T15:15:00Z"))
            self.assertEqual(bud["day_usd"], 0.0, "Colab GPU runs never bill GCP dollars")

            # Verify judge_finished_laptop promotes a 5/5 local run and rejects an exit_code=1 run.
            lruns = root / "behaviour_runs"
            lrid = "audience_spider8_stand_20261222_161901"
            l_dir = lruns / lrid
            l_dir.mkdir(parents=True)
            (l_dir / "eval.json").write_text(json.dumps({"flat": {"pass": True}}), encoding="utf-8")
            (l_dir / "policy.json").write_text(
                json.dumps(
                    {
                        "creature": "audience_spider8",
                        "skill": "stand",
                        "ready": True,
                        "policy_sha256": "abc123",
                    }
                ),
                encoding="utf-8",
            )
            (l_dir / "latest.pt").write_bytes(b"ckpt-l")
            (l_dir / "exit_code.txt").write_text("0", encoding="utf-8")
            f_rid = "grandma_kneel_20261222_014904"
            f_dir = lruns / f_rid
            f_dir.mkdir(parents=True)
            (f_dir / "launch.txt").write_text("unite_train.py --creature grandma --skill kneel", encoding="utf-8")
            (f_dir / "exit_code.txt").write_text("1", encoding="utf-8")
            try:
                F.SEEDS = root / "seeds"
                F.judge_finished_laptop(
                    st,
                    charter,
                    {"audience_spider8/stand": {"id": "audience_spider8_stand"}},
                    F.parse_iso("2026-12-20T00:00:00Z"),
                    runs_root=lruns,
                )
            finally:
                F.SEEDS = orig_seeds
            l_res = st.data["runs"][lrid]["result"]
            self.assertEqual(l_res["verdict"], "promote")
            self.assertEqual(l_res["policy_sha256"], "abc123")
            self.assertTrue((root / "seeds" / "audience_spider8__stand" / "latest.pt").is_file())
            self.assertTrue(st.data["pending_adopt"])
            self.assertEqual(st.data["runs"][f_rid]["result"]["verdict"], "retry")

            # Verify direct-Azure auto-publish fallback runs whenever unpaused (both Queue-Only and GO), not when paused.
            beh_map = {
                "audience_spider8/stand": {
                    "id": "audience_spider8_stand",
                    "creature": "audience_spider8",
                    "skill": "stand",
                    "status": "in-progress",
                }
            }
            # Prevent kim_stand (which has no policy_sha256 here) from interfering; test spider8.
            l_res["brain_dir"] = str(l_dir)
            # Promoted behavior must not be re-queued by work_items even while cached status is still in-progress.
            self.assertEqual(
                [w["id"] for w in F.work_items(st, charter, beh_map, []) if w.get("behaviour") == "audience_spider8_stand"],
                [],
            )
            with (
                mock.patch.object(F, "owner_controls", return_value={"paused": True, "auto_create": False}),
                mock.patch.object(F, "_azure_complete_behaviour", return_value="audience_spider8_stand_v1") as az_pub,
            ):
                self.assertFalse(F.auto_publish_promoted(st, beh_map, site_up=False))
                az_pub.assert_not_called()
            with (
                mock.patch.object(F, "owner_controls", return_value={"paused": False, "auto_create": False}),
                mock.patch.object(F, "_azure_complete_behaviour", return_value="audience_spider8_stand_v1") as az_pub,
            ):
                self.assertTrue(F.auto_publish_promoted(st, beh_map, site_up=False))
                az_pub.assert_called_once()
                self.assertTrue(l_res["auto_published"])
                self.assertEqual(beh_map["audience_spider8/stand"]["status"], "complete")
                self.assertTrue(
                    any(
                        e.get("kind") == "published" and e.get("behaviour") == "audience_spider8_stand"
                        for e in st.new_events
                    )
                )

            # Verify cloud-queued benchmark executes once, persists history, deletes request blob, and deduplicates.
            bench_hist = root / "benchmarks" / "history.json"
            bench_req = {
                "id": "breq1",
                "model_id": "go2",
                "model_name": "Go2",
                "behaviour_id": "go2_stand",
                "behaviour_title": "Stand",
                "skill": "stand",
                "methods": ["laptop_cpu"],
                "duration_seconds": 30,
            }
            fake_proc = mock.Mock(
                returncode=0,
                stdout='BENCHMARK_JSON:{"status":"ok","hardware":"x64","duration_seconds":30,"steps_completed":60000,"steps_per_second":2000,"iterations_completed":10,"projected_full_steps":10000000,"projected_full_minutes":83.3,"cost_per_hour_usd":0.0,"projected_full_cost_usd":0.0}\n',
                stderr="",
            )
            with (
                mock.patch.object(F, "_azure_download_json", return_value=(True, bench_req)),
                mock.patch.object(F, "_azure_delete_blob", return_value=True) as del_blob,
                mock.patch.object(F, "_azure_upload_file", return_value=True) as up_blob,
                mock.patch.object(F.subprocess, "run", return_value=fake_proc),
            ):
                self.assertTrue(F.run_pending_cloud_benchmark(st, history_path=bench_hist))
                del_blob.assert_called_once_with("_factory/benchmark_request.json")
                up_blob.assert_called_once_with("_factory/benchmark_history.json", bench_hist)
                saved = json.loads(bench_hist.read_text(encoding="utf-8"))
                self.assertEqual((len(saved), saved[0]["status"], saved[0]["stepsPerSecond"]), (1, "ok", 2000.0))
                self.assertFalse(F.run_pending_cloud_benchmark(st, history_path=bench_hist))

    def test_colab_allocation_refusal_does_not_burn_retry_attempt(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            st = F.State(root / "state")
            charter = F.load_charter()
            runs_root = root / "cloud_runs"
            rid = "factory_colab_audience_spider8_stand_20261218_104008"
            (runs_root / rid).mkdir(parents=True)
            (runs_root / rid / "colab_status.json").write_text(
                json.dumps(
                    {
                        "run_id": rid,
                        "slug": "audience_spider8_stand",
                        "creature": "audience_spider8",
                        "skill": "stand",
                        "behaviour": "audience_spider8_stand",
                        "device": "colab_gpu",
                        "status": "finished",
                        "exit_code": 1,
                        "gpu": None,
                        "started_at": "2026-12-18T15:40:08Z",
                        "ended_at": "2026-12-18T15:40:20Z",
                        "last_line": "Error: Could not allocate a Colab L4, A100, or T4 GPU runtime.",
                    }
                ),
                encoding="utf-8",
            )
            st.data["launched"].append(rid)
            st.data["runs"][rid] = {"device": "colab_gpu", "plan": {"creature": "audience_spider8", "skill": "stand"}}
            F.judge_finished_colab(st, charter, {}, F.parse_iso("2026-12-18T00:00:00Z"), runs_root=runs_root)
            rec = st.data["runs"][rid]["result"]
            self.assertTrue(rec.get("infra_fail"))
            self.assertEqual(rec["verdict"], "retry")
            self.assertEqual(F.attempts_of(st, "audience_spider8", "stand"), 0)

            # Startup websocket disconnect at iter 0 also counts as infra_fail (never burns a retry).
            rid2 = "factory_colab_audience_spider8_stand_20261218_105412"
            (runs_root / rid2).mkdir(parents=True)
            (runs_root / rid2 / "colab_status.json").write_text(
                json.dumps(
                    {
                        "run_id": rid2,
                        "slug": "audience_spider8_stand",
                        "creature": "audience_spider8",
                        "skill": "stand",
                        "behaviour": "audience_spider8_stand",
                        "device": "colab_gpu",
                        "status": "finished",
                        "exit_code": 1,
                        "gpu": "Colab T4",
                        "iter": 0,
                        "iters": 2000,
                        "started_at": "2026-12-18T15:54:12Z",
                        "ended_at": "2026-12-18T15:55:43Z",
                        "last_line": "Error: Colab websocket connection lost.",
                    }
                ),
                encoding="utf-8",
            )
            st.data["launched"].append(rid2)
            st.data["runs"][rid2] = {"device": "colab_gpu", "plan": {"creature": "audience_spider8", "skill": "stand"}}
            F.judge_finished_colab(st, charter, {}, F.parse_iso("2026-12-18T00:00:00Z"), runs_root=runs_root)
            self.assertTrue(st.data["runs"][rid2]["result"].get("infra_fail"))
            self.assertEqual(F.attempts_of(st, "audience_spider8", "stand"), 0)
            # An allocated GPU exiting 1 at iter 0 from a real trainer/skill crash is NOT an allocation refusal.
            self.assertFalse(
                F.is_colab_alloc_failure(
                    {
                        "gpu": "Tesla T4, 15360 MiB",
                        "iter": 0,
                        "exit_code": 1,
                        "last_line": "Downloading trained brain and eval artifacts...",
                    }
                )
            )

            # Arachnid stand recipe applies positive stay-alive balance and light per-motor penalties.
            with mock.patch.object(F, "_creature_kind", side_effect=lambda c: "arachnid" if "spider" in c else "free"):
                spider_plan = F.recipe(
                    {"creature": "audience_spider8", "skill": "stand", "title": "Spider stand"}, st, charter
                )
            spider_cmd = " ".join(spider_plan["flags"])
            self.assertIn("alive=3", spider_cmd)
            self.assertIn("action_l2=0.25", spider_cmd)
            self.assertIn("--init-std 0.5", spider_cmd)

            # Colab runner script streams child stdout through sys.stdout and _stream_colab_exec flushes live iters.
            runner_src = F.COLAB.build_remote_runner_py(rid2, "audience_spider8_stand", ["--iters", "2000"])
            self.assertIn("subprocess.Popen", runner_src)
            self.assertIn("PYTHONUNBUFFERED", runner_src)
            self.assertIn("COLAB_PHASE:", runner_src)

            import io

            class _FakeProc:
                def __init__(self, lines):
                    self.pid = 0
                    self.stdout = io.StringIO("".join(lines))
                    self.returncode = 0

                def poll(self):
                    return 0

                def wait(self, timeout=None):
                    return 0

            live_path = root / "live_colab_status.json"
            live_status = {"iter": 0, "iters": 2000, "gpu": "Colab T4", "last_line": "Starting..."}
            live_meta = {}
            logs = []
            rc, conn_lost, stalled = F.COLAB._stream_colab_exec(
                _FakeProc(
                    [
                        "COLAB_GPU: Tesla T4, 15360 MiB\n",
                        "COLAB_PHASE: Launching MuJoCo Warp trainer...\n",
                        "  iter   25/2000 [full_earth] steps=1228800 ret=3.40\n",
                    ]
                ),
                meta=live_meta,
                status=live_status,
                status_path=live_path,
                log_line=logs.append,
                flush_interval_s=0.0,
            )
            self.assertEqual((rc, conn_lost, stalled), (0, False, False))
            flushed = json.loads(live_path.read_text(encoding="utf-8"))
            self.assertEqual(flushed["iter"], 25)
            self.assertEqual(flushed["iters"], 2000)
            self.assertEqual(flushed["gpu"], "Tesla T4, 15360 MiB")

            rc2, conn_lost2, _ = F.COLAB._stream_colab_exec(
                _FakeProc(["RuntimeError: Connection was lost.\n"]),
                meta={},
                status={"iter": 0, "iters": 2000, "last_line": ""},
                status_path=live_path,
                log_line=logs.append,
                flush_interval_s=0.0,
            )
            self.assertTrue(conn_lost2)

            # Detached Colab runner + heartbeat poller survives transient websocket drops and completes cleanly.
            self.assertIn("colab_done.json", runner_src)
            self.assertIn("start_new_session=True", F.COLAB.build_detached_launcher_py())
            self.assertIn("COLAB_POLL_JSON:", F.COLAB.build_poll_snippet_py(0, 1234))
            poll_seq = iter(
                [
                    {
                        "offset": 64,
                        "eof": True,
                        "text": "COLAB_GPU: NVIDIA L4, 23034 MiB\n  iter  500/2000 [mild_dr] ret=400.0\n",
                        "done": False,
                        "exit_code": None,
                        "error": None,
                        "alive": True,
                    },
                    RuntimeError("RuntimeError: Connection was lost."),
                    {
                        "offset": 128,
                        "eof": True,
                        "text": "  iter 2000/2000 [full_earth] ret=3200.0\nCOLAB_EXIT_CODE: 0\n",
                        "done": True,
                        "exit_code": 0,
                        "error": None,
                        "alive": False,
                    },
                ]
            )

            def _fake_poll(offset, pid):
                nxt = next(poll_seq)
                if isinstance(nxt, BaseException):
                    raise nxt
                return nxt

            det_status = {"iter": 0, "iters": 2000, "gpu": "Colab L4", "last_line": "Starting..."}
            det_meta = {}
            det_rc, det_stalled = F.COLAB._poll_detached_colab(
                _fake_poll,
                remote_pid=1234,
                meta=det_meta,
                status=det_status,
                status_path=live_path,
                log_line=logs.append,
                poll_interval_s=0.0,
                sleep_fn=lambda _s: None,
            )
            self.assertEqual((det_rc, det_stalled), (0, False))
            det_flushed = json.loads(live_path.read_text(encoding="utf-8"))
            self.assertEqual(det_flushed["iter"], 2000)
            self.assertEqual(det_flushed["gpu"], "NVIDIA L4, 23034 MiB")

            # Stale cycle.lock: fresh live holder blocks; >20-min live holder is killed and lock is reclaimed.
            import os

            lock = root / "cycle.lock"
            lock.write_text("999999", encoding="utf-8")
            killed = []
            orig_alive, orig_kill = F.COLAB._pid_alive, F.COLAB._kill_process_tree
            try:
                F.COLAB._pid_alive = lambda pid: pid == 999999
                F.COLAB._kill_process_tree = killed.append
                self.assertFalse(F.acquire_cycle_lock(lock, max_age_minutes=20.0))
                self.assertEqual(killed, [])
                old_ts = (F.now_utc() - F.dt.timedelta(minutes=25)).timestamp()
                os.utime(lock, (old_ts, old_ts))
                self.assertTrue(F.acquire_cycle_lock(lock, max_age_minutes=20.0))
                self.assertEqual(killed, [999999])
                self.assertEqual(lock.read_text(encoding="utf-8"), str(os.getpid()))
            finally:
                F.COLAB._pid_alive, F.COLAB._kill_process_tree = orig_alive, orig_kill

    def test_watch_colab_reattaches_instead_of_stopping_live_session(self):
        with tempfile.TemporaryDirectory() as d:
            root = Path(d)
            run_dir = root / "factory_colab_demo_20261225_120000"
            run_dir.mkdir()
            (run_dir / "colab_status.json").write_text(
                json.dumps(
                    {
                        "run_id": run_dir.name,
                        "creature": "audience_spider8",
                        "skill": "walk",
                        "behaviour": "audience_spider8_walk_forward",
                        "status": "running",
                        "pid": 999999,
                        "started_at": "2026-12-25T12:00:00Z",
                        "iter": 320,
                        "iters": 2000,
                    }
                ),
                encoding="utf-8",
            )
            st = F.State(root / "state")
            stopped, reattached = [], []
            orig_alive = F.COLAB._pid_alive
            orig_stop = F.COLAB.stop_run
            orig_reattach = F.COLAB.reattach_detached_run
            try:
                F.COLAB._pid_alive = lambda _pid: False
                F.COLAB.stop_run = stopped.append
                F.COLAB.reattach_detached_run = lambda rid: (reattached.append(rid) or {"pid": 4242})
                active = F.watch_colab_training(st, {}, {}, runs_root=root)
            finally:
                F.COLAB._pid_alive = orig_alive
                F.COLAB.stop_run = orig_stop
                F.COLAB.reattach_detached_run = orig_reattach
            self.assertEqual(reattached, [run_dir.name])
            self.assertEqual(stopped, [])
            self.assertEqual(len(active), 1)
            self.assertEqual(active[0]["iter"], 320)


if __name__ == "__main__":
    unittest.main()
