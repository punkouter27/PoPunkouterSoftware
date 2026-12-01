"""The slap trainer's CPU tests: python -m pytest tests (from this folder; needs the PoSlapUnreal checkout beside
PoPunkouterSoftware, or SLAP_APP_ROOT)."""

import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]  # this task folder (train.py, envs/, levels.py, reward_config.py)
sys.path.insert(0, str(ROOT))
import slap_app  # noqa: E402,F401  (PoSlapUnreal/tools on sys.path)
