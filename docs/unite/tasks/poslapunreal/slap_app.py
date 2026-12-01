"""Where the PoSlapUnreal app lives, seen from its central trainer (this folder). Import it before anything else.

The trainer reads and writes the app's runtime data by path (never a copy): the arenas, fingerprints, cards, roster,
rules and reward config in ``PoSlapUnreal/data``, and it imports the app's Python reference engine (``match.py``,
``constants.py``, ``brain_cpu.py``, ``build_body.py``) from ``PoSlapUnreal/tools`` rather than duplicating it.

    SLAP_APP_ROOT   the PoSlapUnreal checkout (default: the sibling of PoPunkouterSoftware, ``<workspace>/PoSlapUnreal``)
    SLAP_RUNS       where runs, checkpoints, queues and logs go (default: ``runs/`` in this folder, git-ignored)
"""

from __future__ import annotations

import os
import sys
from pathlib import Path

TASK = Path(__file__).resolve().parent  # PoPunkouterSoftware/docs/unite/tasks/poslapunreal
APP = Path(os.environ.get("SLAP_APP_ROOT") or TASK.parents[4] / "PoSlapUnreal").resolve()
DATA = APP / "data"
MODELS = DATA / "models"  # physics 1; models/v<n>/ for the others (constants.models_dir)
BRAINS = MODELS / "brains"  # graduated brains: what the game, the web port and the league load
CHARACTERS = DATA / "characters"
ROSTER = DATA / "roster.json"
APP_CONFIGS = DATA / "configs"  # reward_config.json, joint_and_strength_config.json (the game and its checks read them)
CONFIGS = TASK / "configs"  # the trainer's own: queues, sensory profile, realism envelope
TOOLS = APP / "tools"
RUNS = Path(os.environ.get("SLAP_RUNS") or TASK / "runs").resolve()

if not (TOOLS / "match.py").is_file():
    sys.exit(f"slap_app: no PoSlapUnreal checkout at {APP} (set SLAP_APP_ROOT)")
if str(TOOLS) not in sys.path:
    sys.path.insert(1, str(TOOLS))  # after this folder: match, constants, brain_cpu, build_body come from the app


def find(p):
    """A path from the command line or a queue file: as given (absolute or from the cwd), else under this folder
    (``runs/...``), else under the app's data (``models/brains/...``, the form roster.json and the queues use)."""
    if p is None:
        return None
    q = Path(p)
    if q.is_absolute() or q.exists():
        return str(p)
    for base in (TASK, RUNS.parent, DATA):
        if (base / q).exists():
            return str(base / q)
    return str(p)
