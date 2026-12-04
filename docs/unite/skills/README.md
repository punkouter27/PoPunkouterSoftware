# UNITE skills: the trainable skills, and how new behaviours get their reward plug-in

Step 2 (`/global/behaviours`) shows the built-in skills in [catalog.json](catalog.json) plus any AI-generated skills
stored in `UniteBehaviours` (`_skills` partition) that fit the picked model's body type, and lets the owner
**describe a new behaviour** in plain English. On save, the site calls Azure AI (`POST /api/global/behaviours/{id}/generate-skill`)
to write a bounded MuJoCo reward plug-in, runs static safety checks (`SkillPluginValidator` + `validate_skill_plugin.py`)
and a 20-step MuJoCo smoke test on the PC, and saves it immediately so Step 3 can train it on Laptop or Google Cloud
(`--skill-spec`) without leaving the site or redeploying.

If Azure AI is off/unavailable, the behaviour saves as **Needs code** (and can be generated later with the **Generate
skill** button or coded by hand in `docs/unite/skills/` following the manual guide below).

## The owner's flow, end to end

1. **Model.** Rig the mesh (humanoids: AccuRig, exported as the UE5 Mannequin; see the rig convention policy) and
   import it on Step 1 (`tools/unite_import.py`): `creatures/<id>/`, whose contract `kind` is its body type.
2. **Behaviour.** Pick a matching skill from **Ready to add**, or **Describe a behaviour** and select
   *"Something new: generate reward with AI"*. The site generates, safety-checks, and (on PC) MuJoCo smoke-tests the
   reward plug-in automatically, storing it in `UniteBehaviours` so it is immediately pickable.
3. **Train & tune** on Steps 3–4 (Step 3 also lets you inspect and iteratively tune an AI-generated reward with
   plain-English feedback), **review** on Step 5, **export** to the app on Step 6.

Behaviour definitions are shared by body type: a plug-in written for one humanoid (via UNITE roles, not bone
names) is offered for every humanoid. Brains are not: each model trains its own brain per behaviour (its
physics and morphology hashes are in the sidecar, and apps refuse a mismatch).

## The catalog

`catalog.json` is the one list of trainable skills. It is read by the trainer (`tools/unite_eval.py`
`SKILL_TASKS`, `tools/unite_train.py`) and compiled into the site (`PoPunkouterSoftware.Shared`, embedded
resource), so a skill is offered on Step 2 exactly when the trainer can run it.

| field | meaning |
|---|---|
| `id` | the trainer's `--skill`; for a request it is the behaviour's Skill (shown on Step 2), unchanged |
| `label` | short phrase the site shows ("raise one arm on the stand and wave") |
| `body_types` | contract.json `kind` values it fits: `humanoid`, `quadruped`, `worm` |
| `words` | pre-select this skill when the owner's description contains one |
| `base` | plug-ins only: the built-in standing skill whose task it extends (`stand`, `walk`, `footwork`, `crawl`, `hold_centre`); default `stand` |
| `command` | plug-ins only, optional: overrides of the base's `vx` / `vy` / `wz` ranges and `still_prob` |
| `reward` | plug-ins only: `<file>.py:<fn>` in this folder |

Built-in skills (no `reward`) are the five hand-written tasks and the posture skills of `postures.json`.

## Building a requested behaviour (Claude Code)

1. **List the requests.** Start the site (`pwsh ./scripts/run-dev.ps1`), then
   `python docs/unite/tools/behaviour_requests.py`. It prints each Needs-code behaviour: id, model, body type,
   skill id and the owner's description.
2. **Read the model.** `creatures/<model>/contract.json`: `kind`, the joints (name, role, range, default) and
   `root_body`. Decide the base skill (what the body does the rest of the time) and the command ranges.
3. **Write `skills/<skill>.py`** with `def reward(env) -> dict[str, float]`. It is called once per control step
   of the CPU trainer's `RealEarthEnv` (`tools/unite_train.py`) after the core and base terms. Return a few
   named terms (each gets a `task_` prefix and is logged separately); positive pays, negative costs. Keep each
   term's per-step size about that of the core terms (0.01 to 1) and bounded (use `exp(-err/scale)` or clip).
   Only `numpy`, `math` and `mujoco` may be imported; no file, network or process access, no globals that
   change. What the env offers:
   - `env.m`, `env.d`: MuJoCo model and data (`qpos`, `qvel`, `xpos`, `xquat`, `sensordata`, ...)
   - `env.c`: the creature's resolved contract (`kind`, `roles`, `morphology`, `physics`, ...)
   - `env.cmd`: the command (vx, vy, wz) drawn from the skill's ranges; `env.gait_phase`: cycle clock
   - `env.step_count`, `env.control_dt`, `env.home_z`, `env.spawn_xy`, `env.prev_act`, `env.rng`
   - a joint by UNITE role (the same on every model of a body type; prefer this over MuJoCo names):
     `i = env.jm["roles"].index("knee_l")`, angle `env.d.qpos[env.jm["qpos"][i]]`, speed `env.d.qvel[env.jm["qvel"][i]]`
     (a role the model lacks is absent from `env.jm["qpos"]`: check `i in env.jm["qpos"]`)
4. **Register it** in `catalog.json`: `id` = the behaviour's skill, `label`, `body_types` (only the kinds the
   reward really works for), `words`, `base`, optional `command`, `reward`.
5. **Prove it runs:**
   `python docs/unite/tools/test_task_plugins.py` (catalog and every plug-in load and return finite terms
   on each model they claim), then a short real run from `docs/unite/tools`:
   `.venv/Scripts/python.exe -u unite_train.py --creature <model> --skill <skill> --cpu --smoke --iters 2 --num-envs 2 --steps 16 --eval-episodes 1 --out <scratch dir>`.
   Always pass `--smoke`: without it the run is synced to the shared UniteBehaviours cloud table. The trainer picks
   the plug-in up from the catalog by itself; the card's `skill` block records the file and its sha256.
6. **Commit** the plug-in and the catalog entry. The owner's git review is the approval; once pushed and
   deployed the behaviour loses Needs code and Step 3 trains it.

Plug-ins run only on the CPU trainer (`--backend warp` refuses them), so the site keeps them off the laptop GPU.
