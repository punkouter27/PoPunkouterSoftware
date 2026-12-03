# UNITE Version History

Every UNITE contract release (`MAJOR.MINOR`, [RULES.md R46](RULES.md)). Brains, creatures, and apps work together only within one **major** version; **minor** versions keep the same interface and hashes.

---

## v3.1 — 2026-12-03 *(Compatible — same interfaces and hashes; every v3 brain still loads)*

Eyes for the app-level policy ([RULES.md R48](RULES.md), [docs/EYES.md](docs/EYES.md)).

- **Eyes v1:** a standard ray fan for the Tier 2 policy (the app's planner): 27 rays (elevations −30°, −10°, +10° ×
  azimuths −60°…+60° in 15° steps) from each creature's eye point in its heading frame, reporting distance ÷ range
  and a one-hot class (`none, ground, static, agent, object`): 162 floats. Numbers in `eyes.json`; the R1 sees from
  its real `head_camera` site.
- **Reference and goldens:** `tools/unite_eyes.py` (MuJoCo `mj_ray`, own geoms see-through); `eyes_golden/<id>.json`
  holds the answer in a fixed scene (wall, ball, another agent) for all 9 creatures; `unite.py eyes --check` guards it.
- **Unchanged:** the Tier 1 motor brain never sees; its v3 inputs, every contract and every hash stay as they were.
- **Trainer (`tools/unite_train.py`), same day:** `--curriculum full` trains on the whole envelope from the first
  iteration. Fine-tunes and the pipeline's resumed chunks use it: each chunk is its own run, so the staged curriculum
  restarted at nominal Earth every 500 iterations (only the last 40% of a chunk saw the full envelope).
  `--push-on-prob P` sets the share of episodes with pushes (default 0.6, like every factor); push strengths and the
  envelope are unchanged. Both are recorded in the card (`trainer.hyperparameters`). The R1 jobs use them: `r1_stand`
  now fine-tunes from the walk brain, because the from-scratch stand brain never learned to step (it fell at every
  0.8 m/s push and facing downhill on 8°).

---

## v3.0 — 2026-12-02 *(Breaking — `contract_version: 3`, `envelope_version: 3`, MuJoCo 4.1.0)*

Multi-archetype non-humanoid support and body-relative real-Earth training.

- **Per-archetype role sockets (`roles.archetype`):** Replaced the single humanoid-only 131/28 layout with dedicated pinned interfaces per body class (`n_obs = 4 × n_roles + 19`):
  - `humanoid` (`131 / 28`)
  - `quadruped` (`67 / 12` — `go2` moved from humanoid leg stuffing onto native quadruped roles)
  - `arachnid` (`115 / 24` — 8 legs × coxa/femur/tibia, ready for spiders)
  - `worm` (`67 / 12` — 6 segments × pitch/yaw)
  - `free` (native per-joint slots for arbitrary custom rigs)
- **Non-humanoid starter creature (`worm`):** Added procedural MJCF `docs/unite/sources/worm.xml` (5 capsule segments, 8 pitch/yaw DoF, ~0.60 kg) alongside rigged mesh imports, plus the `crawl` locomotion skill (`worm_crawl`).
- **Locomotion & termination profiles (`contract.locomotion`):** Split `upright_legged` (fall-height + upright checks) from `limbless_crawler` (no upright/height fall termination, zero upright reward penalty).
- **Body-relative real-Earth envelope (`envelope_version: 3`):** Switched payload randomisation and the `payload_hi` eval corner from fixed kilograms (`-1..3 kg`) to a fraction of body mass (`base_payload_mass_frac: [-0.05, 0.15]`), and scaled `push_max_mps`, `terrain_rough_max_m`, and `com_offset_m` relative to `body_scale_m` via shared `pocontract_lib.resolve_locomotion()`.
- **Continuous morphology descriptors (`morphology_desc[8]`):** Replaced the fixed 8-slot `morphology_onehot` with 8 normalized physical descriptors so unlimited creatures are supported.
- **Unified tooling & E2E:** Added shared `docs/unite/tools/pyproject.toml`, `unite.py sync`, auto-`uv` gallery builds, Development-only `/global/unite/live?creature=...&run=...` local ONNX playback, and `scripts/e2e-unite.ps1`.
- **Migration:** Removed all v2 contracts and rebuilt all 10 creatures, skins, golden observations, and browser runtimes onto v3. Existing v1/v2 brains are flagged *"retrain to play"*.

---

## v2.1 — 2026-12-01 *(Compatible minor — `contract_version: 2`, MuJoCo 4.1.0)*

- **Rigged mesh importer (`tools/unite_import.py`):** Added direct import from rigged `.glb` and `.fbx` (Mixamo, UE5 Mannequin, or generic geometry) into complete UNITE creatures (`creature.xml`, `role_map.json`, `contract.json`, and re-bound `skin.glb`), shipping `kim` and `zombie`.
- **Same v2 interface:** Kept the 131/28 interface and hashes unchanged so all v2.0 brains continued to load without retraining.

---

## v2.0 — 2026-11-30 *(Breaking — `contract_version: 2`, `envelope_version: 2`, MuJoCo 4.1.0)*

- **MuJoCo 4.1.0 & MuJoCo Warp GPU training:** Upgraded physics pin from 4.0.0 to 4.1.0 and added `tools/unite_warp_env.py` (`unite_train.py --backend warp`) for 4,096-world GPU training.
- **Browser live 3D player (`/global/unite/live`):** Added MuJoCo 4.1.0 WASM + ONNX Runtime Web in a worker with three.js skin rendering (`R47`), parity verification against trainer trajectories, and interactive 10-corner test conditions.
- **Contract major gating (`R46`):** Added explicit `contract_version` checking in the crawler, Blazor UI, and live player so older v1 brains are refused with a clear *"retrain to play"* message.

---

## v1.0 — 2026-11-27 *(Initial contract — `contract_version: 1`, `envelope_version: 1`, MuJoCo 4.0.0)*

- **One schema, one generator, many runtimes:** Established `pocontract.schema.json`, canonical 28-role humanoid socket (`131 / 28`), three-hash sidecar pinning (`morphology_sha256`, `interface_sha256`, `physics_sha256`), and zero-allocation runtime codegen (`emit_contract.py` for Python, C++, C#, JS).
- **Initial 6 creature prefabs:** `unitree_r1_a5` (hardware-backed), `go2`, `matthew`, `grandma`, `g1`, and `streetball_humanoid`.
- **Real-Earth training standard (`R35–R44`):** Defined the 10-corner evaluator (`unite_eval.py`), training card verification (`check_training.py`), export guard (`verify_policy.py`), and shared brain store (`brains.py`).
