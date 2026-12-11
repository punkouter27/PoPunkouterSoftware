# Moving to UNITE v4

v4.0 changed how a brain is identified and described, not what it computes ([`../CHANGELOG.md`](../CHANGELOG.md)).
So the stored v3 brains are **re-certified**, not retrained: each is checked against the migration table, graded
again on its corners, and given a v4 sidecar. Its ONNX file is never touched. No GPU is needed; one brain takes about
two minutes on a laptop CPU.

**State on 2026-12-11:** steps 1 to 3 are done. All 15 stored brains were re-certified with the same verdicts they
had (2 portable, 13 posture, every corner passing) and published; `brains.py check --remote` is clean. The v4 site
is deployed. What is left is step 4 in each app ([`NOTES-OTHER-PC.md`](NOTES-OTHER-PC.md) for PoRobotTrain). The
steps stay here for the next major of this kind.

Commands run from the repo root. `$t` is `docs/unite/tools`; the Azure CLI must be signed in.

```powershell
$t = "docs/unite/tools"
$w = "$env:TEMP/unite-v4"          # a working folder outside the repo
```

---

## 1. Re-certify the stored brains

```powershell
# every brain in the store, as it is now (v3): ONNX, sidecar, card, log
uv run --project $t python $t/brains.py list
uv run --project $t python $t/brains.py fetch <name> --out $w/v3 --no-verify   # once per brain

# work on a copy; $w/v3 stays as the backup of every v3 sidecar and card
Copy-Item $w/v3 $w/v4 -Recurse

# check, grade again, write the v4 sidecar and card (in place, in $w/v4)
uv run --project $t python $t/recheck_brains.py migrate (Get-ChildItem $w/v4 -Directory).FullName
```

`migrate` prints one line per brain: `OK` with the v3 and v4 verdicts, or `REFUSED` with the reason.

- It accepts a brain only when every pin in its card and sidecar (contract hashes, envelope, posture skill, eval
  rules, app scene) is a v3 value in [`../migrations/v3-to-v4.json`](../migrations/v3-to-v4.json). A brain with any
  other pin was trained under an older state: retrain it from the site.
- `--dry-run` reports without writing.
- A brain can come out of the new grading with a different verdict than it had. That is the grading, not the
  migration: look at its `eval.json`.

## 2. Publish them

```powershell
# once per re-certified brain: replaces its sidecar, card and log in the store; keeps name, app and note
uv run --project $t python $t/brains.py publish $w/v4/<name>/policy.onnx --recertify
uv run --project $t python $t/brains.py check --remote
```

The first publish also stores the v4 model snapshot. `brains.json` in this folder is rewritten from the store's
index: commit it.

## 3. Refresh the site's data, then deploy

```powershell
python scripts/global/build_global_data.py --only unite      # contract page, gallery, the Playground's runtime
python scripts/global/build_global_data.py --only brains     # the brain list
python scripts/global/build_global_data.py --only contracts  # each brain's contract major
```

The daily refresh runs all of them in this order.

Do this **after** step 2. The gallery drops the picture of any brain that does not fit the current contract, so
running it while the store still holds v3 sidecars would empty it. Then commit and deploy as usual.

Between step 2 and the deploy, the live site (still v3) shows the brains as built for another version. Do steps 2,
3 and the deploy together.

## 4. Each app

In each app repo that runs UNITE brains (PoRobotTrain first, then each Unreal app):

1. `python <PoPunkouterSoftware>/docs/unite/tools/adopt_creature.py unitree_r1_a5 --lang <cpp|py>`: the new lock
   and generated runtime.
2. On the site, Step 6 "Export to repo": the v4 model and the re-certified brains.
3. Two loader changes:
   - **Motor slots** are in the contract's `hardware.motor_slot` (joint name to slot), no longer on each joint in
     `morphology.joints`. The generated runtime's role-to-slot table is unchanged.
   - **The sidecar** says where a brain may run in `scope` (`portable`, `posture`, `app`) and whether it passed in
     `ready`. `posture_portable`, `posture_robot_ready` and `app_ready` are gone. `portable` still means a
     free-standing brain that passed. A posture brain's `robot_ready` counts only for a robot held in its `posture`.
4. `python <PoPunkouterSoftware>/docs/unite/tools/accept_app.py --repo .`

An app that has not done this keeps refusing v4 brains on the hash check, which is the safe failure.

---

## If something goes wrong

- The ONNX files were never changed, so a failed migration never forces a retrain: fix the cause and run `migrate`
  again on a fresh copy of `$w/v3`.
- `$w/v3` holds every v3 sidecar and card as they were. To go back to v3: deploy the last v3 commit and upload
  those two files per brain back into its store folder (`az storage blob upload --overwrite`).
