# GPU training (MuJoCo Warp)

`gpu_env.py` and `gpu_ppo.py` train the same footwork brain as `env.py` and `ppo.py`: the same
contract, envelope, rules, rewards and 131 observation. They run thousands of two-R1 arenas in one batch on a CUDA GPU.
`export.py` exports a GPU run unchanged.

```powershell
uv run --no-project --python 3.12 --with-requirements requirements-gpu.txt `
    --extra-index-url https://download.pytorch.org/whl/cu130 --index-strategy unsafe-best-match `
    python gpu_ppo.py --run footwork_r1_gpu --worlds 4096 --minutes 12
uv run --no-project --python 3.12 --with-requirements requirements.txt python export.py --run footwork_r1_gpu
```

Runs longer than 15 minutes need `--allow-long` and the owner's approval. `--resume` continues from `checkpoint.pt`.

## Backend and versions

`mujoco-warp` 4.1.0 is the build for the contract's MuJoCo 4.1.0 (R17; every repo since 2026-12-02), with `warp-lang` 1.19.0. Torch is
2.14.1+cu130, because there is no 2.15.0 CUDA wheel. MJX 4.1.0 installs too, but JAX on Windows is CPU-only.

## Terrain: why the GPU env differs from env.py here

MuJoCo Warp 4.0.0 has three problems with heightfields, measured on this laptop on 2026-11-28 with the scripts kept in
the session notes:

- **It disagrees with CPU MuJoCo.** On sloped or tall heightfields, the deepest contact differs by 9–13 mm on a 20 m
  field at 8°, and by up to 948 mm on large fields. The error grows with height.
- **It is slow.** With any heightfield in the scene, throughput is about 8× lower: 12–25k world-steps/s, against
  150–220k for planes.
- **It ignores per-world floor moves.** Changing a static geom's `geom_pos` per world never reaches its collision.

So terrain is per-world **data**, not a heightfield:
- **Slope:** the host `floor` is a plane (priority 2, condim 3) on a mocap body. Each world tilts it by 0–8° in a
  random heading.
- **Roughness:** 48 low boxes (thresholds, cables, mats) on a second mocap body. They share the tilt, get their own
  shift and yaw, and sink so that 0–3 cm stands proud.

Every contact is then an exact primitive pair: GPU equals CPU MuJoCo (`tests/test_gpu_env.py`). Both envs cover the
same envelope ranges (`env.ranges()`).

## Fidelity and speed (2026-11-28, RTX 5070 Ti Laptop)

| Check | Result |
|---|---|
| 131 observation vs UNITE golden and `role_obs.py` | ≤ 1e-5 (`test_obs_torch_reproduces_the_golden`) |
| Terrain contacts vs CPU MuJoCo, 8 random worlds | < 0.1 mm (`test_terrain_contacts_equal_cpu_mujoco`) |
| 2 s fixed-action rollout vs CPU MuJoCo | ≤ 0.009° for the first second, a 2.8° transient at 1.43 s, the same pelvis height at 2 s (float32 vs float64) |
| Trainer throughput, 4,096 worlds (8,192 robots) | about 33,000 env steps/s, against 6,525 for the laptop CPU env and about 4,200 for an 8-vCPU cloud VM |

The laptop GPU ran power-limited throughout (power state P4/P5, about 180–195 MHz SM clock, about 22 W, against a
3,090 MHz maximum). Its numbers are a floor, not an L4 prediction.

## Cloud (needs the owner's approval and GPU quota)

- **Machine:** `g2-standard-8` (1× NVIDIA L4 24 GB, 8 vCPU), Spot, us-central1.
- **Image:** family `common-cu129-ubuntu-2204-nvidia-580`, project `deeplearning-platform-release` (PoHillKing's
  launcher uses the same).
- **Quota for project `po-rl-training-7106`** (checked 2026-11-28):
  - `GPUS_ALL_REGIONS` ≥ 1: today it is **0**;
  - `PREEMPTIBLE_NVIDIA_L4_GPUS` (us-central1) ≥ 1: today it is **0**;
  - `CPUS_ALL_REGIONS` ≥ 8: today it is 12, so this is fine.
- **Changes to PoBoxUnreal's cloud kit** (`cloud/`, outside this change):
  - in `cloud.json`: `machineTypes: ["g2-standard-8"]`, plus the image family/project above;
  - in `startup.sh`: wait for `nvidia-smi`, install `requirements-gpu.txt` with the cu130 index, then run
    `gpu_ppo.py --resume --allow-long --worlds 4096 …` in place of `ppo.py`.
- **Cost:** about $0.35/h for Spot `g2-standard-8` (PoHillKing's measured figure).

## Known differences from env.py (recorded in the card's `trainer.hyperparameters.env`)

- **Terrain:** tilted plane plus low boxes, not a heightfield (above).
- **Body draws:** a reset robot gets new terrain, latency, biases and push strength at once. Its body/actuator draw
  (mass, inertia, payload, CoM, kp, kd, motor strength, joint friction, armature) needs `set_const` over the whole
  batch, so it is queued and applied with everyone else's every 25 policy steps (0.5 s).
- **Eval:** `export.py` runs on the CPU env (`eval.py`), so every card's corners are measured on CPU MuJoCo with the
  heightfield, whichever env trained the brain.
