# CODECONSISTANT — Profile C replacement (v4 → v5)

Drop-in replacement for the **Profile C** section of CODECONSISTANT v4. Same terse audit style: every
row is provable with `file:line`, a command and its output, or a run URL.

Two changes from the old Profile C:

1. **It fixes, not just audits.** Profile C now runs the five parts of `PoPunkouterSoftware/docs/unite/RULES.md` §5 in each
   repo, in order, and the matrix records before → after.
2. **It has a scope gate.** Repos this concept is not compatible with are classified N/A up front and
   left alone, instead of generating red rows nobody can clear.

---

**Profile C (RL / MuJoCo) — fix, not just audit**

Authoritative rules: `PoPunkouterSoftware/docs/unite/RULES.md`. This profile is the *apply* pass for that
file. It does not restate the rules; it runs them and records the result. If this text and RULES.md
ever disagree, RULES.md wins and this text is the bug.

**Scope gate first — classify every repo before touching it.** The class is a column in the matrix.

| Class | Repos | What Profile C does |
|---|---|---|
| **C0 full** | `PoRobotTrain` and the Unreal apps (`PoBasketballUnreal`, `PoBoxUnreal`, `PoHillKingUnreal`, `PoOlympicUnreal`, `PoRaceUnreal`, `PoSlapUnreal`) | all five parts of RULES.md §5 |
| **N/A** | every other repo, the Unity projects included (out of UNITE scope, owner 2026-12-02) | Profile C does not apply. Record one N/A row and move on |

An N/A row is not a FAIL. Never "fix" an N/A row by inventing a contract or hand-writing interface
constants — that is R28.

**The fix, per C0 repo** — RULES.md §5, in order, no reordering, no skipping:

1. **Adopt the contract, zero behaviour change.** `contracts.lock.json` (`tools/adopt_creature.py`); one loader
   module is the only source of `n_obs`, `n_action`, joint order, roles, gains, `action_scale`, `control_dt`,
   `decimation`, `timestep`, solver `option`; generated constants with a `--check` mode. If existing tests move,
   this part is wrong: revert it and report.
2. **The runtime refuses, not degrades.** Sidecar vs contract vs lock before a policy runs; on mismatch do not
   load, log the three hashes, surface "policy incompatible" where the app already shows status; the app's own
   131-float builder reproduces the golden; a test that corrupts a sidecar and expects refusal. Never reshape
   inputs to make an old brain fit.
3. **Physics and world.** MuJoCo steps; the engine renders and observes. One MuJoCo version per contract. Record
   the contact block actually used in `world.json` and pass `tools/check_training.py world`.
4. **Contain the legacy.** `agents/registry.json` listing every existing non-UNITE `.onnx` as `legacy` with its
   interface hash or `null`; a test that fails on a new `.onnx` without a sidecar. Do not delete, do not promote.
5. **Report** per the §5 Part 5 shape: rule → before → after → evidence, plus grandfathered, not-done and
   contract gaps.

No repo trains: UNITE brains are trained in PoPunkouterSoftware and arrive through Step 6 (R27, R52).

**Profile C also keeps these existing checks** — unchanged, still PASS/FAIL:

- Unreal: `/Game/Project/{Agents,Core,DataAssets,Environments,RL_Policies,UI}`, moved only through
  UnrealEditor-Cmd Python rename plus redirector fixup. Verify 0 redirectors and 0 load failures, or leave
  the project untouched. UI tests must render (no `-nullrhi`).

- Physics: gravity `[0,0,-9.81]`, joint limits, PD actuators, no adjacent-bone collision, and the full
  contact block — `friction` (3-vector), `solref`, `solimp`, `priority`, `condim` — plus the solver `cone`.
  Not "friction" alone. A drawn-only gaze is allowed where there's no neck joint.

- Each penalty term is tracked and tested. No training runs. BC/AMP only where mocap exists.

- ScriptableObjects or DataAssets for settings. 16:9 and 9:16. Title and version once, outside the canvas.
  Confirm in the browser console that the policy runs.

- TAB overlay (FPS, reward, latency, stage) with an honestly labelled benchmark. 30 s attract mode whose
  timer ignores frames over 0.25 s.

- **The creature facts are generated, not written.** `PoPunkouterSoftware/docs/unite/creatures/INDEX.md` is built
  from `creatures/*/contract.json` by `tools/build_creatures.py`. A hand-edited row is FAIL; a body with no
  contract (since v3.4, anything but the R1) is a contract gap, not a blank cell.

**New matrix rows.** Add these alongside the existing ones; the first four are the only ones that prove
the concept actually landed.

| Row | PASS means |
|---|---|
| C-scope | the repo is classified C0 / N/A, with the reason |
| C-contract | `contracts.lock.json` exists and `tools/adopt_creature.py --check` → `OK` |
| C-loader | one module is the only source of interface values — cite it, and cite a removed duplicate |
| C-sidecar | a current sidecar exists with all three hashes; the interface hash equals the contract's |
| C-refusal | the corrupt-sidecar test passes |
| C-parity | parity output with the max deviation and the tolerance |
| C-legacy | `agents/registry.json` lists every existing `.onnx`, none promoted |
| C-leak | a new `.onnx` without a sidecar fails CI |
| C-world | the contact block and `cone` are recorded; `world.json` is inside the envelope |
| C-model | the app runs its deployed copy in `unite/models/unitree_r1_a5/`, with the lock's hashes (R26) |

**Evidence.** Unchanged from the audit's standard, with three additions: RULES.md rule numbers cited per
row, the three hashes pasted rather than summarised, and the refusal output pasted rather than
described. N/A needs a reason, not just the label.

**Profile C never:**

- invents a contract, or hand-writes an interface constant to unblock itself (R28);
- reorders, pads or rescales observations so an old brain loads (R13/R14);
- migrates, retrains or promotes an existing checkpoint (R22);
- bakes normalisation into a graph (R9);
- upgrades a MuJoCo pin to make a test pass (R17);
- forces two apps onto identical worlds to claim compatibility;
- claims sim-to-real fidelity without `sim_real_diff`;
- edits `PoPunkouterSoftware/docs/unite` from inside a repo — report the gap instead (R27).

---

## How to run it

1. Paste CODECONSISTANT v4 with this Profile C in place of the old one.
2. Do the **scope gate for the whole fleet first** and write the C0/N/A column before touching a
   single repo. That is what keeps the matrix honest and stops N/A rows from looking like failures.
3. Run C0 repos in this order: `PoRobotTrain` (hardware path), then each Unreal app that plays the R1. An
   Unreal app whose characters are other bodies has no UNITE creature: record the contract gap (R28). One repo
   per pass, republish the report after each.
4. After each repo, check the interface hash. If it moved, that pass is a FAIL: the whole design depends
   on that value never changing.
