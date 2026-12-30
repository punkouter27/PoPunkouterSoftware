"""Offline checks for gcp_queue.py: the parts that decide what leaves this PC and what
runs on the VM. Nothing here talks to Google Cloud.

    python -m unittest discover -s scripts/gcp -p "test_*.py"
"""

from __future__ import annotations

import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))

import gcp_queue  # noqa: E402  (path set above so the module is importable from the scripts folder)

# On the owner's PC the sibling Po repos sit next to this one; in CI the checkout stands alone. The checks that
# look for those folders only mean something with them present, so they run on the PC and are skipped in CI.
WORKSPACE = any(
    p.is_dir() and (p / ".git").exists() and p.name != gcp_queue.HERE.parents[1].name for p in gcp_queue.ROOT.iterdir()
)


class CatalogTest(unittest.TestCase):
    def setUp(self):
        self.cfg = json.loads(gcp_queue.JOBS_FILE.read_text(encoding="utf-8"))

    def test_every_job_names_a_real_sibling_repo(self):
        for job in self.cfg["jobs"]:
            with self.subTest(job=job["id"]):
                if WORKSPACE:
                    self.assertTrue((gcp_queue.ROOT / job["source"]).is_dir(), job["source"])
                    self.assertTrue((gcp_queue.ROOT / job["source"] / job["cwd"]).is_dir(), job["cwd"])
                self.assertNotIn("\\", job["cwd"], "cwd is used on Linux")
                self.assertGreater(job["hours"], 0)
                for rel in job["artifacts"]:
                    self.assertNotIn("\\", rel)

    def test_paths_match_git_casing(self):
        """Windows hides `training` vs `Training`; Linux does not. The web app clones from GitHub, so cwd and
        artifacts must use git's casing (gcp_queue.py maps them to the disk's casing when it packs, see on_disk)."""

        def tracked(source):
            out = subprocess.run(
                ["git", "-C", str(gcp_queue.ROOT / source), "ls-files"],
                capture_output=True,
                text=True,
                encoding="utf-8",
            )
            if out.returncode != 0:
                self.skipTest(f"{source} is not a git repo here")
            return out.stdout.splitlines()

        def exact(path, files):
            if path in (".", ""):
                return
            prefix = path.strip("/") + "/"
            if any(f.startswith(prefix) for f in files):
                return
            wrong = [f for f in files if f.lower().startswith(prefix.lower())]
            if wrong:
                raise AssertionError(f"{path}: git has {wrong[0][: len(prefix)]!r}")
            # not tracked (ignored output folder): the job makes it on the VM

        for job in self.cfg["jobs"]:
            with self.subTest(job=job["id"]):
                files = tracked(job["source"])
                exact(job["cwd"], files)
                for rel in job["artifacts"]:
                    exact(rel, files)

    @unittest.skipUnless(WORKSPACE, "needs the sibling Po repos on disk (owner's PC)")
    def test_on_disk_maps_to_the_disk_casing(self):
        for job in self.cfg["jobs"]:
            with self.subTest(job=job["id"]):
                mapped = gcp_queue.on_disk(job["source"], job["cwd"])
                self.assertTrue((gcp_queue.ROOT / job["source"] / mapped).is_dir(), mapped)
                current = gcp_queue.ROOT / job["source"]
                for part in pathlib.PurePosixPath(mapped).parts:
                    self.assertIn(part, os.listdir(current))
                    current = current / part

    def test_commands_are_not_the_windows_ones(self):
        for job in self.cfg["jobs"]:
            with self.subTest(job=job["id"]):
                self.assertNotIn("Scripts/python.exe", job["command"])
                self.assertNotIn("powershell", job["command"].lower())


class ExcludeTest(unittest.TestCase):
    def setUp(self):
        self.cfg = json.loads(gcp_queue.JOBS_FILE.read_text(encoding="utf-8"))
        self.job = next(j for j in self.cfg["jobs"] if j["id"] == "unite_r1_stand_release")

    def test_plain_names_are_pruned_at_any_depth(self):
        patterns = gcp_queue.exclude_patterns(self.cfg, self.job)
        self.assertIn("PoPunkouterSoftware/src", patterns)
        self.assertIn("*/src", patterns)
        for heavy in (
            "PoPunkouterSoftware/unite/tasks",
            "PoPunkouterSoftware/unite/reports",
            "PoPunkouterSoftware/unite/behaviour_runs",
            "PoPunkouterSoftware/scripts/global/.local",
            "PoPunkouterSoftware/scripts/gcp/runs",
            "PoPunkouterSoftware/.quarantine",
        ):
            self.assertIn(heavy, patterns, f"{heavy} must be excluded from cloud tarballs")

    def test_globs_stay_globs(self):
        patterns = gcp_queue.exclude_patterns(self.cfg, self.job)
        self.assertIn("*.mp4", patterns)
        self.assertIn("PoPunkouterSoftware/*.mp4", patterns)

    def test_patterns_are_deduplicated(self):
        patterns = gcp_queue.exclude_patterns(self.cfg, self.job)
        self.assertEqual(len(patterns), len(set(patterns)))


@unittest.skipUnless(shutil.which("tar"), "tar is not on PATH")
class TarTest(unittest.TestCase):
    """Windows bsdtar must really drop the heavy folders, not just list them as excludes."""

    def setUp(self):
        self.tmp = pathlib.Path(tempfile.mkdtemp(prefix="po-gcp-tar-"))
        for rel in (
            "P/Library/unity.bin",
            "P/sub/Library/nested.bin",
            "P/.git/config",
            "P/sub/.git/config",
            "P/build/clip.mp4",
            "P/Training/checkpoints/v4r_x/latest.pt",
            "P/Training/checkpoints/shipped/match.pt",
            "P/Training/queue.json",
        ):
            path = self.tmp / rel
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("x", encoding="utf-8")

    def tearDown(self):
        shutil.rmtree(self.tmp, ignore_errors=True)

    def test_tar_drops_excluded_subtrees(self):
        job = {
            "source": "P",
            "excludes": ["Library", "Training/checkpoints/v4*"],
        }
        cfg = {"common_excludes": [".git", "*.mp4"]}
        tarball = self.tmp / "out.tar.gz"
        argv = gcp_queue.tar_argv(job, tarball, gcp_queue.exclude_patterns(cfg, job))
        argv[argv.index("-C") + 1] = str(self.tmp)
        subprocess.run(argv, check=True)
        listing = subprocess.run(["tar", "-tzf", str(tarball)], check=True, capture_output=True, text=True).stdout
        self.assertIn("P/Training/checkpoints/shipped/match.pt", listing)
        self.assertIn("P/Training/queue.json", listing)
        for dropped in ("Library/unity.bin", "nested.bin", ".git/config", "clip.mp4", "latest.pt"):
            self.assertNotIn(dropped, listing, f"{dropped} should not ship")


class EnvFileTest(unittest.TestCase):
    def test_job_env_replaces_hours_and_quotes(self):
        cfg = json.loads(gcp_queue.JOBS_FILE.read_text(encoding="utf-8"))
        settings = gcp_queue.Settings(_args(), cfg)
        job = settings.job("unite_r1_supine_hold_cpu")
        env = gcp_queue.job_env(settings, job, 4, "supine_hold_test", self_stop=True)
        self.assertIn("cloud_runs/supine_hold_test/r1_supine_hold", env["COMMAND"])
        self.assertEqual(env["SELF_STOP"], "1")
        self.assertEqual(env["TIMEOUT_SECONDS"], str(4 * 3600 + 30 * 60))
        text = gcp_queue.env_file_text({"SETUP": "uv sync --group train"})
        self.assertEqual(text, "SETUP='uv sync --group train'\n")
        self.assertEqual(gcp_queue.env_file_text({"X": "it's"}), "X='it'\\''s'\n")

    def test_cpu_job_uses_the_cpu_profile_and_least_privilege_scopes(self):
        cfg = json.loads(gcp_queue.JOBS_FILE.read_text(encoding="utf-8"))
        settings = gcp_queue.Settings(_args(zone=None), cfg)
        job = settings.job("unite_r1_stand_release")
        settings.use_device(job["device"])
        self.assertEqual(settings.device, "cpu")
        self.assertTrue(settings.machine_type.endswith("highcpu-8"))
        self.assertEqual(settings.image_project, "ubuntu-os-cloud")
        args = gcp_queue.create_args(settings, "z", "f")
        self.assertNotIn("--metadata=install-nvidia-driver=True", args)
        self.assertNotIn("--scopes=cloud-platform", args)
        self.assertIn("--scopes=storage-rw,compute-rw,logging-write", args)
        env = gcp_queue.job_env(settings, job, 2, "run_x", self_stop=True)
        self.assertIn("cloud_runs/run_x/seed$s", env["COMMAND"])
        self.assertEqual(env["SOURCE"], "PoPunkouterSoftware")
        self.assertEqual(settings.project, "demo-project")

    def test_gpu_jobs_wait_for_gpu_quota(self):
        cfg = json.loads(gcp_queue.JOBS_FILE.read_text(encoding="utf-8"))
        self.assertTrue(cfg["defaults"]["gpu_enabled"], "GPUS_ALL_REGIONS=1 approved 2026-12-25")
        settings = gcp_queue.Settings(_args(zone=None), cfg)
        settings.use_device("gpu")
        self.assertIn("--metadata=install-nvidia-driver=True", gcp_queue.create_args(settings, "z", "f"))
        # Verify ensure_vm deletes a stopped VM in a stocked-out zone and fails over to zonesAvailable.
        calls = []
        orig_status = gcp_queue.instance_status
        orig_gcloud = gcp_queue.gcloud
        orig_family = gcp_queue.resolve_image_family
        try:
            gcp_queue.instance_status = lambda s: ("us-central1-a", "TERMINATED")
            gcp_queue.resolve_image_family = lambda s: "common-cu129-ubuntu-2204-nvidia-580"
            def fake_gcloud(*args, **kwargs):
                calls.append(args)
                if args[:3] == ("compute", "instances", "start"):
                    raise gcp_queue.Failed("ZONE_RESOURCE_POOL_EXHAUSTED_WITH_DETAILS\n  zonesAvailable: us-central1-b")
                return ""
            gcp_queue.gcloud = fake_gcloud
            settings.zone = "us-central1-a"
            gcp_queue.ensure_vm(settings, wait=False)
        finally:
            gcp_queue.instance_status = orig_status
            gcp_queue.gcloud = orig_gcloud
            gcp_queue.resolve_image_family = orig_family
        self.assertEqual(settings.zone, "us-central1-b")
        self.assertTrue(any(c[:3] == ("compute", "instances", "delete") and "us-central1-a" in c for c in calls))
        self.assertTrue(any(c[:3] == ("compute", "instances", "create") and "--zone" in c and "us-central1-b" in c for c in calls))


def _args(**overrides):
    base = {
        "project": "demo-project",
        "zone": "us-east4-a",
        "instance": None,
        "machine_type": None,
        "bucket": None,
        "sync_seconds": None,
        "dry_run": True,
    }
    base.update(overrides)
    return type("Args", (), base)()


class DryRunTest(unittest.TestCase):
    """--dry-run has to work with no login at all."""

    def test_dry_run_prints_and_touches_nothing(self):
        gcp_queue.DRY_RUN = True
        try:
            self.assertEqual(
                gcp_queue.main(["--project", "demo-project", "--dry-run", "run", "--job", "unite_r1_supine_hold_cpu"]),
                0,
            )
        finally:
            gcp_queue.DRY_RUN = False


class SiteRegistrationTest(unittest.TestCase):
    """A UNITE cloud job records itself on the local site (one record of training); other jobs do not."""

    def test_unite_jobs_register_with_their_creature_skill_and_folder(self):
        jobs = {j["id"]: j for j in json.loads(gcp_queue.JOBS_FILE.read_text(encoding="utf-8"))["jobs"]}
        walk = gcp_queue.expand(jobs["unite_r1_guarded_walk_cpu"]["command"], 6, "r1_walk_guarded_cloud")
        creature, skill, out = gcp_queue.site_runs.trainer_identity(walk)
        self.assertEqual((creature, skill), ("unitree_r1_a5", "walk"))
        self.assertEqual(gcp_queue.site_runs.cloud_subfolder("r1_walk_guarded_cloud", out), "r1_walk_guarded")
        # four seeds in one job are four brains: not one run of a behaviour
        seeds = gcp_queue.expand(jobs["unite_r1_stand_release"]["command"], 11, "r1_seeds")
        self.assertIsNone(gcp_queue.site_runs.trainer_identity(seeds))

        sent = []
        saved = gcp_queue.site_runs.register_run
        gcp_queue.site_runs.register_run = lambda *a, **k: sent.append((a, k)) or True
        try:
            self.assertTrue(gcp_queue.tell_site(jobs["unite_r1_guarded_walk_cpu"], 6, "r1_walk_guarded_cloud"))
            self.assertFalse(gcp_queue.tell_site(jobs["unite_r1_stand_release"], 11, "r1_seeds"))
        finally:
            gcp_queue.site_runs.register_run = saved
        self.assertEqual(sent[0][0], ("r1_walk_guarded_cloud", "cloud", "unitree_r1_a5", "walk", "running"))
        self.assertEqual(sent[0][1]["subfolder"], "r1_walk_guarded")
        # the job's own --iters (3000), so Step 4's percent is of this run, not of the 3910-iteration default
        self.assertEqual(sent[0][1]["iters"], 3000)
        iters = gcp_queue.site_runs.trainer_iters
        self.assertEqual(iters("python unite_train.py --skill walk --iters 102 --out x"), 102)
        self.assertIsNone(iters("python other.py --iters 5"))


if __name__ == "__main__":
    unittest.main()
