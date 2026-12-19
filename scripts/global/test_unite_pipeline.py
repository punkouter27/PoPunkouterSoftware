"""Offline tests for unite_pipeline.py: a fake trainer stands in for the repo's UNITE trainer."""

from __future__ import annotations

import http.server
import json
import os
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parent))

import site_runs  # noqa: E402
import unite_pipeline as up  # noqa: E402

CORNERS = [
    "nominal",
    "friction_lo",
    "friction_hi",
    "payload_hi",
    "motor_weak",
    "latency_max",
    "push",
    "slope",
    "rough",
    "sensor_noise",
]

# Writes eval.json + sidecar for the iteration it is asked to train to. PASSES maps iteration -> corners passed.
FAKE_TRAINER = """
import json, sys
from pathlib import Path
a = sys.argv[1:]
out = Path(a[a.index("--out") + 1]); it = int(a[a.index("--iters") + 1])
passes = json.loads(Path(__file__).with_name("passes.json").read_text())
n = passes.get(str(it), passes["default"])
corners = {CORNERS}
out.mkdir(parents=True, exist_ok=True)
ev = {c: {"pass": i < n, "falls_per_min": 0.0 if i < n else 2.0} for i, c in enumerate(corners)}
(out / "eval.json").write_text(json.dumps(ev))
(out / "policy.json").write_text(json.dumps({"portable": n == 10, "tier": "release"}))
(out / "policy.onnx").write_bytes(b"onnx")
(out / "policy.training.json").write_text("{}")
(out / "args.log").open("a").write(" ".join(a) + "\\n")
""".replace("{CORNERS}", repr(CORNERS))


class ScoreTest(unittest.TestCase):
    def test_more_corners_then_fewer_falls_is_better(self):
        self.assertTrue(up.better((8, 3.0), (7, 0.0)))
        self.assertTrue(up.better((7, 1.0), (7, 2.0)))
        self.assertFalse(up.better((7, 2.0), (7, 2.0)))
        self.assertTrue(up.better((0, 9.0), None))
        self.assertFalse(up.better(None, (1, 0.0)))

    def test_score_counts_passes_and_sums_falls(self):
        ev = {"a": {"pass": True, "falls_per_min": 0.5}, "b": {"pass": False, "falls_per_min": 2.0}}
        self.assertEqual(up.score(ev), (1, 2.5))


class StopConditionTest(unittest.TestCase):
    def test_ready_stops_a_v4_sidecar_and_v3_flags_still_work(self):
        self.assertTrue(up.is_portable({"scope": "posture", "ready": True, "portable": False}))
        self.assertFalse(up.is_portable({"scope": "portable", "ready": False, "portable": False}))
        self.assertTrue(up.is_portable({"portable": True}))
        self.assertTrue(up.is_portable({"posture": "gantry", "posture_portable": True}))
        self.assertFalse(up.is_portable({"posture": "gantry"}))


class WarmStartTest(unittest.TestCase):
    def test_missing_checkpoint_fails_loudly_and_present_one_passes(self):
        with tempfile.TemporaryDirectory() as tmp:
            (Path(tmp) / "have.pt").write_bytes(b"x")
            with self.assertRaises(SystemExit) as stop:
                up.require_warm_start(["py", "--resume-from", "gone.pt", "--curriculum", "full"], Path(tmp))
            self.assertIn("gone.pt", str(stop.exception))
            up.require_warm_start(["py", "--resume-from", "have.pt"], Path(tmp))

    def test_committed_stand_jobs_use_the_full_curriculum_and_postures_one_init_std(self):
        jobs = up.load_jobs()
        for job_id in ("r1_stand", "r1_stand_hard"):
            self.assertIn("full", jobs[job_id]["train"], job_id)
        for skill in ("supine_hold", "arm_wave"):
            train = up.dynamic_job("unitree_r1_a5", skill)["train"]
            self.assertEqual(train[train.index("--init-std") + 1], "0.2", skill)


class ConfigurationTest(unittest.TestCase):
    def test_queue_and_r1_pipelines_use_the_same_python(self):
        config = up.REPO / "src" / "PoPunkouterSoftware.Api" / "App_Data" / "global" / "config" / "train_jobs.json"
        jobs = json.loads(config.read_text(encoding="utf-8"))["jobs"]
        queue_job = next(job for job in jobs if job["id"] == "r1_stand_pipeline")
        required = {(up.WORKSPACE / path).resolve() for path in queue_job["requires"]}
        for job_id in ("r1_stand", "r1_stand_hard"):
            job = up.load_jobs()[job_id]
            self.assertIn((up.WORKSPACE / job["repo"] / job["python"]).resolve(), required)
            # UNITE trains only with this repo's reference trainer (RULES.md, AGENTS.md), never an app's own.
            self.assertEqual(job["repo"], "PoPunkouterSoftware")
            self.assertIn("unite/tools/unite_train.py", job["train"])
            self.assertTrue((up.REPO / "unite" / "tools" / "unite_train.py").is_file())
            self.assertEqual(up.repo_dir(job), up.REPO)


class PipelineTest(unittest.TestCase):
    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp())
        repo = self.tmp / "PoFake"
        repo.mkdir()
        (repo / "trainer.py").write_text(FAKE_TRAINER, encoding="utf-8")
        self.repo = repo
        self.job = {
            "id": "fake",
            "label": "fake",
            "creature": "unitree_r1_a5",
            "skill": "stand",
            "repo": "PoFake",
            "cwd": ".",
            "python": sys.executable,
            "train": [str(repo / "trainer.py")],
            "out_flag": "--out",
            "iters_flag": "--iters",
            "resume_flag": "--resume",
            "out": "runs/{run}",
            "first_iters": 100,
            "chunk_iters": 50,
            "max_iters": 400,
            "patience": 2,
            "device": "cpu",
            "app": "PoFake",
            "files": {
                "onnx": "policy.onnx",
                "sidecar": "policy.json",
                "card": "policy.training.json",
                "eval": "eval.json",
            },
            "consumers": [],
        }
        self.saved = (up.WORKSPACE, up.STATE, up.notify)
        up.WORKSPACE, up.STATE = self.tmp, self.tmp / "state"
        self.notes = []
        up.notify = lambda title, text: self.notes.append(title)
        up.DRY = False

    def tearDown(self):
        up.WORKSPACE, up.STATE, up.notify = self.saved

    def run_with(self, passes: dict) -> tuple[int, dict]:
        (self.repo / "passes.json").write_text(json.dumps(passes))
        args = SimpleNamespace(max_iters=None, cool_temp=80.0, no_publish=True, no_accept=True)
        rc = up.pipeline(self.job, "r1", args)
        return rc, json.loads((self.tmp / "state" / "r1" / "status.json").read_text())

    def test_stops_when_portable_and_resumes_between_chunks(self):
        rc, st = self.run_with({"100": 7, "150": 9, "200": 10, "default": 0})
        self.assertEqual(rc, 0)
        self.assertEqual(st["state"], "portable")
        self.assertEqual([c["iter"] for c in st["chunks"]], [100, 150, 200])
        self.assertEqual(st["best"]["iter"], 200)
        self.assertTrue((self.repo / "runs" / "r1" / "chunks" / "it200" / "policy.onnx").exists())
        calls = (self.repo / "runs" / "r1" / "args.log").read_text().splitlines()
        self.assertNotIn("--resume", calls[0])
        self.assertIn("--resume", calls[1])
        self.assertIn("UNITE r1: portable", self.notes)

    def test_plateau_keeps_the_best_chunk(self):
        rc, st = self.run_with({"100": 8, "150": 7, "200": 8, "default": 0})
        self.assertEqual(rc, 3)
        self.assertEqual(st["state"], "plateau")
        self.assertEqual(st["best"]["iter"], 100)
        self.assertEqual(len(st["chunks"]), 3)
        # the run folder the site reads holds the best round's brain (8/10 at 100), not the last one (8/10 at 200)
        ev = json.loads((self.repo / "runs" / "r1" / "eval.json").read_text())
        self.assertEqual(sum(1 for c in ev.values() if c["pass"]), 8)
        self.assertEqual(json.loads((self.repo / "runs" / "r1" / "chunks" / "it100" / "eval.json").read_text()), ev)
        self.assertEqual((st["max_iters"], st["patience"], st["first_iters"], st["chunk_iters"]), (400, 2, 100, 50))

    def test_budget_restores_a_better_earlier_round(self):
        self.job["patience"] = 99
        self.job["max_iters"] = 200
        rc, st = self.run_with({"100": 6, "150": 4, "200": 3, "default": 0})
        self.assertEqual((rc, st["state"], st["best"]["iter"]), (3, "budget", 100))
        ev = json.loads((self.repo / "runs" / "r1" / "eval.json").read_text())
        self.assertEqual(sum(1 for c in ev.values() if c["pass"]), 6, "the best round, not the last (3/10)")

    def test_continues_a_run_it_did_not_start(self):
        out = self.repo / "runs" / "r1"
        out.mkdir(parents=True)
        (out / "train_log.csv").write_text("iter,x\n199,0\n200,0\n")
        ev = {c: {"pass": i < 7, "falls_per_min": 0.0} for i, c in enumerate(CORNERS)}
        (out / "eval.json").write_text(json.dumps(ev))
        (out / "policy.json").write_text(json.dumps({"portable": False}))
        rc, st = self.run_with({"250": 10, "default": 0})
        self.assertEqual((rc, st["state"]), (0, "portable"))
        self.assertEqual([c["iter"] for c in st["chunks"]], [250])
        self.assertIn("--resume", (out / "args.log").read_text())

    def test_chunk_mode_passes_the_chunk_length_and_warm_starts(self):
        self.job.pop("resume_flag")
        self.job.update(iters_mode="chunk", resume=["--resume-from", "{out}/latest.pt"])
        rc, st = self.run_with({"100": 7, "50": 10, "default": 0})  # the fake keys on --iters
        self.assertEqual((rc, st["state"]), (0, "portable"))
        calls = (self.repo / "runs" / "r1" / "args.log").read_text().splitlines()
        self.assertEqual(calls[0].split()[-2:], ["--iters", "100"])
        self.assertIn("--iters 50 --resume-from runs/r1/latest.pt", calls[1])

    def test_budget_stops_at_max_iters(self):
        self.job["patience"] = 99
        self.job["max_iters"] = 200
        rc, st = self.run_with({"100": 1, "150": 2, "200": 3, "default": 0})
        self.assertEqual((rc, st["state"], st["iter"]), (3, "budget", 200))


class FakeSite:
    """A local stand-in for the site's POST /api/global/training/runs: records each body, answers like the site."""

    def __init__(self, status: int = 200):
        self.bodies, self.headers = [], []
        outer = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_POST(self):
                outer.headers.append(dict(self.headers))
                outer.bodies.append(json.loads(self.rfile.read(int(self.headers["Content-Length"]))))
                answer = json.dumps({"adopted": ["r1 -> r1_stand"]} if status == 200 else {"detail": "no behaviour"})
                self.send_response(status)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(answer.encode())

            def log_message(self, *args):
                pass

        self.server = http.server.HTTPServer(("127.0.0.1", 0), Handler)
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        self.saved = os.environ.get("PO_SITE_URL")
        os.environ["PO_SITE_URL"] = f"http://127.0.0.1:{self.server.server_port}"

    def close(self):
        self.server.shutdown()
        self.server.server_close()
        if self.saved is None:
            os.environ.pop("PO_SITE_URL", None)
        else:
            os.environ["PO_SITE_URL"] = self.saved


class SiteRegistrationTest(unittest.TestCase):
    """One record of training: a pipeline run records itself on the local site, best effort and loopback only."""

    def test_a_unite_run_registers_with_the_local_site(self):
        site = FakeSite()
        try:
            job = up.load_jobs()["r1_stand"]
            st = SimpleNamespace(data={"started": "2026-12-03T17:42:51+00:00"})
            up.DRY = False
            up.tell_site(job, "r1_stand_v9", "running", st, up.chunk_iters(job, 0, job["max_iters"]))
            up.tell_site({**job, "repo": "PoFake"}, "r1_other", "running", st)  # not this repo's run folder: silent
        finally:
            site.close()
        self.assertEqual(len(site.bodies), 1)
        self.assertEqual(site.bodies[0]["runId"], "r1_stand_v9")
        self.assertEqual(
            (site.bodies[0]["target"], site.bodies[0]["creature"], site.bodies[0]["skill"]),
            ("laptop", "unitree_r1_a5", "stand"),
        )
        self.assertEqual(site.bodies[0]["startedAt"], "2026-12-03T17:42:51+00:00")
        # the coming chunk's --iters: each chunk's train_log counts from 1
        self.assertEqual(site.bodies[0]["iterations"], job["first_iters"])
        self.assertEqual(up.chunk_iters({"first_iters": 500, "chunk_iters": 500}, 2800, 3000), 200)
        self.assertEqual(site.headers[0]["X-Management-Request"], "1")

    def test_a_refusal_or_no_site_never_fails_the_run(self):
        site = FakeSite(status=404)
        try:
            self.assertFalse(site_runs.register_run("r1", "laptop", "unitree_r1_a5", "stand"))
        finally:
            site.close()
        os.environ["PO_SITE_URL"] = "http://127.0.0.1:9"  # nothing listens there
        try:
            self.assertFalse(site_runs.register_run("r1", "laptop", "unitree_r1_a5", "stand"))
            os.environ["PO_SITE_URL"] = "http://example.com"  # never a remote host
            self.assertIsNone(site_runs.site_url())
            os.environ["PO_SITE_URL"] = ""  # switched off
            self.assertFalse(site_runs.register_run("r1", "laptop", "unitree_r1_a5", "stand"))
        finally:
            os.environ.pop("PO_SITE_URL", None)


if __name__ == "__main__":
    unittest.main()
