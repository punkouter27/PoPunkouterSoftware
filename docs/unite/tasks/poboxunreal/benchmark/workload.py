"""PoBoxUnreal Workload: the real ppo.py loop of this task (PPO on the R1 footwork env, all R37 randomisation on).

Run by serve.py with the task venv:  .venv/Scripts/python.exe benchmark/workload.py
ppo.train() calls bench_cb(sim_s, learn_s, horizon) once per iteration; the Meter ends the process after the
measured window. The physics runs in VecEnv worker processes, so core.TRAINER_IN_PROCESS is False.
"""

from __future__ import annotations

import sys
from importlib import metadata
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import core  # noqa: E402

ROOT = Path(__file__).resolve().parents[1]
TRAINING = ROOT  # the task folder holds ppo.py
# Same settings as the training run (ppo.py defaults). Change these and the Workload ID changes.
ARGS = ["--run", "_benchmark", "--minutes", "5", "--log-every", "1000000"]


def version(pkg: str) -> str | None:
    try:
        return metadata.version(pkg)
    except metadata.PackageNotFoundError:
        return None


def main() -> None:
    core.TRAINER_IN_PROCESS = False
    sys.path.insert(0, str(TRAINING))
    meter: core.Meter | None = None
    try:
        import ppo

        a = ppo.parser().parse_args(ARGS)
        workload = dict(
            repo="PoBoxUnreal",
            trainer="docs/unite/tasks/poboxunreal/ppo.py (PPO, CPU MuJoCo VecEnv)",
            script="docs/unite/tasks/poboxunreal/ppo.py",
            args=" ".join(ARGS),
            num_envs=a.workers * a.arenas_per_worker * 2,
            horizon=a.horizon,
            net=ppo.HIDDEN,
            config_hash=core.workload_id({k: v for k, v in vars(a).items() if k != "run"}),
        )
        versions = dict(python=sys.version.split()[0], torch=version("torch"), mujoco=version("mujoco"))
        meter = core.Meter(workload, versions)
        a.bench_cb = meter.block
        ppo.train(a)
        meter.finish(ok=False, error="training ended before the measured window")
    except BaseException as e:  # noqa: BLE001 - every failure becomes a failed row, never a silent miss
        if meter is None:
            meter = core.Meter({"repo": "PoBoxUnreal", "args": " ".join(ARGS)}, {"python": sys.version.split()[0]})
        meter.finish(ok=False, error=core.fail_text(e))


if __name__ == "__main__":
    main()
