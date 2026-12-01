#!/usr/bin/env bash
# Run a command in the trainer image on the CPU (no GPU: safe beside a training run): this folder at /work, the
# PoRaceUnreal app at /app (its docs/ at /docs).
#   bash cpu.sh python matt/sim.py ladder --params runs/g2/params.pkl --creature grandma
ROOT=$(cd "$(dirname "$0")" && pwd -W 2>/dev/null || pwd)
. "$(dirname "$0")/app_mount.sh"   # $APP_MOUNT: the PoRaceUnreal app at /app (data/, docs/, Assets/)
MSYS_NO_PATHCONV=1 docker run --rm --init --log-driver none -e JAX_PLATFORMS=cpu \
  -v "$ROOT:/work" $APP_MOUNT -w /work porace-trainer "$@" 2>&1 \
  | grep -v -E 'NVIDIA|CUDA Version|^==|cloud-native|Container Toolkit|icense|Copyright|governed|this container|^$'
