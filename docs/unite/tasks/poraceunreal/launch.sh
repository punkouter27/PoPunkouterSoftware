#!/usr/bin/env bash
# Background GPU training from Git Bash: bash launch.sh <name> <train.py args...>
#   this folder at /work, the PoRaceUnreal app at /app (app_mount.sh); writes runs/<name>.log here (Warp solver
#   warnings filtered), container name porace_<name>.
set -uo pipefail
export MSYS_NO_PATHCONV=1
NAME=$1; shift
ROOT="$(cd "$(dirname "$0")" && pwd)"; W="$(cygpath -w "$ROOT")"
. "$(dirname "$0")/app_mount.sh"   # $APP_MOUNT: the PoRaceUnreal app at /app (data/, docs/, Assets/)
mkdir -p "$ROOT/runs"
docker run --rm --init --log-driver none --gpus all --name "porace_$NAME" \
  -v "$W:/work" $APP_MOUNT porace-trainer \
  python -u train.py --logdir "runs/$NAME" "$@" 2>&1 \
  | grep --line-buffered -v -E 'iterations limit reached|iterationtions|iteratioations|linesearch|To disable the print|warning: m.opt|^\s*$|NVIDIA|container image|nvidia.com|license|By pulling|convenience' \
  > "$ROOT/runs/$NAME.log"
CODE=${PIPESTATUS[0]}
echo "exit $CODE" >> "$ROOT/runs/$NAME.log"
