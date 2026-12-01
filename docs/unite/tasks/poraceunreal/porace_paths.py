"""Where the PoRaceUnreal app lives, for this trainer. The app's data is read by path, never copied here.

Default: the workspace sibling ``../../../../../PoRaceUnreal`` (this folder is
``PoPunkouterSoftware/docs/unite/tasks/poraceunreal``). Set ``PORACE_ROOT`` to point somewhere else; the
launchers mount the app at ``/app`` inside the trainer container and set ``PORACE_ROOT=/app``.
"""

import os
from pathlib import Path

TASK = Path(__file__).resolve().parent
APP = Path(os.environ.get("PORACE_ROOT") or TASK.parents[4] / "PoRaceUnreal").resolve()
DATA = APP / "data"  # runtime data the game reads: models, brains, tracks, cards, reward_config.json
ASSETS = DATA / "assets"  # creature and scene MJCF (go2/, matt/, grandma/, g1/, stroller/, tracks/)
BRAINS = DATA / "models" / "brains"  # shipped brains (legacy, LFS)
FINAL = TASK / "final"  # graduated checkpoints (params.pkl): what fine-tuning restores from (/work/final in docker)
CHARACTERS = DATA / "characters"
DOCS = APP / "docs"  # the app's parity recordings and reports (docs/parity/...)
RUNS = TASK / "runs"  # training output: local, gitignored
