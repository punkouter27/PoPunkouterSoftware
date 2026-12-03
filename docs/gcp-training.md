# Training on Google Cloud (Spot CPU now, GPU when there is quota)

Po training jobs can run on rented Spot VMs in the owner's project **`po-rl-training-7106`**
instead of this PC. The repos keep training exactly the way they do locally: the cloud part is
only *get the tree onto a Linux VM, run the repo's own command, stream the checkpoints out*.

**Quota (checked 2026-11-28):** `CPUS_ALL_REGIONS = 12`, `GPUS_ALL_REGIONS = 0` (GPU requests
were denied). So one 8-vCPU CPU VM runs at a time and GPU jobs stay on the PC. The owner chose
CPU: `defaults.gpu_enabled` in `scripts/gcp/cloud_jobs.json` is `false`, and both launchers
refuse GPU jobs until it is set to `true`.

There are two launchers over the same catalog (`scripts/gcp/cloud_jobs.json`):

| | Web app — `/global/queue` "Train in cloud" | `scripts/gcp/gcp_queue.py` (PC only) |
| --- | --- | --- |
| Code | `GcpTrainingService` + `TrainingPayloadBuilder` | `gcp_queue.py`, `vm/bootstrap.sh`, `vm/run_job.sh` |
| Where it runs | Azure or the PC | the PC |
| Auth | service-account key in Key Vault (`gcp-api`); locally without a key, your `gcloud` login (`gcloud-login`) | your `gcloud` login |
| What the VM trains | the **pushed** repo, cloned from GitHub (all Po repos are public) | this PC's **working tree**, packed with `tar` |
| VM | one Spot VM per run, `po-rl-<job>-<stamp>`, deletes itself when the run ends | one long-lived runner per device (`po-rl-cpu`, `po-rl-gpu`), stopped with `down` |

Both write to `gs://po-rl-training-7106-jobs/jobs/<run-id>/` (artifact folders, `progress.log`,
`train.log`, `SUMMARY.txt`), so `gcp_queue.py pull` fetches runs from either.

## 1. The catalog

`cloud_jobs.json` → `defaults` holds the project, bucket, `gpu_enabled` and one profile per device:

| Profile | Machine types (first free wins) | Zones | Image | ~$/h |
| --- | --- | --- | --- | --- |
| `cpu` | `c2d-highcpu-8`, `n2d-highcpu-8`, `e2-highcpu-8` | us-central1-a/b/c/f | `ubuntu-os-cloud/ubuntu-2204-lts` | 0.08 |
| `gpu` | `g2-standard-8` (1× L4) | us-central1-a/b/c | `deeplearning-platform-release/common-cu129-ubuntu-2204-nvidia-580` | 0.35 |

Each job names its `device`, `repo`, optional `extra_repos` (`<Repo>/<path>`, cloned or packed
beside it), `cwd`, `setup`, `command` (with `{hours}`, `{minutes}`, `{run_id}`), `artifacts` and
`excludes`. Paths use **git's** casing (what the GitHub clone has); `gcp_queue.py` maps them to the
PC's disk casing when it packs (`PoBox` and `PoHillKing` have `Training` in git, `training` on disk).

| Job | Device | Trainer | Writes back |
| --- | --- | --- | --- |
| `boxunreal_stand_cpu` | cpu | `PoPunkouterSoftware/docs/unite/tasks/poboxunreal`: `ppo.py` (CPU MuJoCo, stand skill) after `contract.py --check` (PoBoxUnreal's lock, read by path, against `docs/unite`) | `tasks/poboxunreal/runs` |
| `bball_queue` | gpu | `PoBasketballUnreal/sim`: `uv run python -m streetball.queue --hours N` | `sim/runs`, `docs` |
| `box_queue` | gpu | `PoBox/Training`: `uv run python tools/queue_runner.py` | checkpoints, logs, models, queues |
| `slap_queue` | gpu | `PoPunkouterSoftware/docs/unite/tasks/poslapunreal`: `overnight.py --resume --hours N` (reads `PoSlapUnreal/data`, imports `PoSlapUnreal/tools` by path; PoSlapUnreal ships as an extra repo) | `tasks/poslapunreal/runs`, `PoSlapUnreal/data/models` |
| `hill_train` | gpu | `PoHillKing/Training`: `scripts/train.py --rung kim_r0b …` | `Training/runs` |

The GPU jobs use MuJoCo Warp, which needs CUDA; on a CPU VM they would crawl or fail, which is
why they wait for GPU quota instead of falling back to CPU.

**Finding trainers.** The morning crawl (`build_global_data.py`, queue step) scans every Po repo's
tracked files for cloud launchers, queue runners and `train*.py` / `ppo.py`, read-only, and lists
the ones no job runs yet under "Found in the repos" on `/global/queue`. Promote a find by adding a
job here (cloud) or to `App_Data/global/config/train_jobs.json` (PC).

## 2. One-time setup

```powershell
winget install --id Google.CloudSDK -e      # already at %LOCALAPPDATA%\Google\Cloud SDK
gcloud auth login
pwsh ./scripts/setup-gcp-training.ps1       # done 2026-11-30
```

`setup-gcp-training.ps1` enables Compute + Storage, creates `po-rl-trainer@po-rl-training-7106`
(Compute Instance Admin, Service Account User, Storage Admin), and stores its JSON key in
`kv-poshared2` as `PoPunkouterSoftware--Gcp--ServiceAccountJson` (+ `--Gcp--ProjectId`). Restart
`app-popunkoutersoftware2` afterwards so it reloads Key Vault. The VMs run as the project's default
compute service account with the `cloud-platform` scope, so they can write the bucket and delete
themselves. Gemini / Vertex AI are never called (the credit does not cover them).

To turn GPU on later: get `GPUS_ALL_REGIONS` ≥ 1 and Spot L4 quota in us-central1, then set
`"gpu_enabled": true` in `cloud_jobs.json` and refresh the snapshot.

## 3. A web-app run, step by step

1. "Train in cloud…" → confirm (the button names the device, hours and approximate cost). Dry run
   shows the VM and the complete startup script without calling Google.
2. The API creates `po-rl-<job>-<stamp>`: Spot, `instanceTerminationAction = DELETE`,
   `maxRunDuration = hours + 45 min`, labels `purpose=rl-training`, `po-job`, `po-run`, `po-device`.
3. The startup script (GPU: waits for the driver) installs EGL + `uv`, clones the repo and
   `extra_repos`, runs `setup` (stops on failure) and the trainer under `timeout`, syncing the
   artifact folders to the bucket every 5 minutes.
4. At the end it uploads `SUMMARY.txt` and deletes its own VM. A Spot reclaim or the
   max-run-duration also deletes it; at most 5 minutes of training are lost.
5. "Cloud VM status" lists the training VMs and the latest runs in the bucket; "Stop cloud VMs…"
   deletes every training VM.

The queue page's live grid shows the web launcher's active VMs and their latest `progress.log`
(updated by the VM every five minutes). Long-lived PC launcher VMs appear with job status
unknown: a running VM is not proof that a job is running. Missing credentials or failed cloud
checks are shown as unavailable, not as an empty list.

Pull the results on the PC:

```powershell
python scripts/gcp/gcp_queue.py pull --job boxunreal_stand_cpu --run-id <run> --into-repo
```

## 4. The PC launcher (`gcp_queue.py`)

    python scripts/gcp/gcp_queue.py doctor
    python scripts/gcp/gcp_queue.py run --job boxunreal_stand_cpu --hours 6 --wait --pull --into-repo
    python scripts/gcp/gcp_queue.py --device cpu down

`run` picks the profile from the job, creates or starts the runner VM, bootstraps it
(`PO_DEVICE=cpu` skips the GPU driver check), packs `source` + `extra_repos` with the job's
excludes, uploads, and starts `vm/run_job.sh` detached. Every command takes `--dry-run` (prints the
`gcloud`/`tar`/`ssh` commands, touches nothing, no login needed). `stop --run-id` drops a `STOP`
marker the runner sees within one sync interval.

## 5. Money

- CPU Spot `c2d-highcpu-8` ≈ **$0.08/h**: a 6-hour run ≈ $0.50. Only 12 vCPUs of quota, so one at a time.
- GPU Spot `g2-standard-8` ≈ $0.35/h (when enabled).
- Web-app VMs delete themselves, so no idle disk. The PC runner keeps its boot disk while stopped
  (≈ $0.15/day for 50 GB); `gcloud compute instances delete po-rl-cpu --zone <zone>` removes it.
- Checkpoints in the bucket cost cents per month; `gcloud storage rm -r gs://po-rl-training-7106-jobs/jobs/<run>`.
- Fences: `maxRunDuration`, self-delete, and the billing budget "Po RL training credit guard" ($290).

## 6. Troubleshooting

| Symptom | Cause / fix |
| --- | --- |
| "GPU training in Google Cloud is switched off" | Expected: no GPU quota. Train on the PC. |
| "Could not create a Spot CPU VM" with `QUOTA_EXCEEDED` | Another training VM holds the 12 vCPUs; "Cloud VM status", then wait or stop it. |
| `setup failed` in `SUMMARY.txt` | Read `train.log` in the run's bucket folder. For PoBoxUnreal, `contract.py --check` failing means the pushed PoBoxUnreal lock and the pushed UNITE prefabs disagree. |
| `git clone … failed` | The repo was renamed or made private. |
| Status says "setup needed" on the live site | The Key Vault secret is missing, or the app was not restarted after `setup-gcp-training.ps1`. |
| `working directory … missing` (PC launcher) | `cwd` does not exist in the tree; casing is mapped automatically now. |

## 7. Verifying without spending anything

```powershell
python -m pytest -q scripts/gcp/test_gcp_queue.py
python scripts/gcp/gcp_queue.py --dry-run run --job boxunreal_stand_cpu --hours 1
dotnet test tests/PoPunkouterSoftware.Unit --filter TrainingServicesTests
```

The web app's dry run (`/global/queue` → "Dry run (shows the VM script)") prints the exact startup
script the VM would run.
