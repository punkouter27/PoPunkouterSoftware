# PoPunkouterSoftware — Product Requirements

Status: **approved by the owner 2026-11-30** · implementation-agnostic (no stack or architecture here; see
[SPEC.md](../SPEC.md) and [architecture.md](architecture.md) for that).

**Owner decisions (2026-11-30):**
- The behaviour workshop covers **only the Unitree R1** (the one physical robot the owner owns and will load brains onto).
- Every behaviour created here from now on **must follow UNITE and be usable across apps**. Existing trainers in other
  repos that are not UNITE-compatible are left alone, outside the workshop.
- UNITE's automatic tiers (dev / release / portable / robot-ready) stay visible as **badges** beside the owner's status.

## 1. Executive summary & vision

**Problem.** The owner runs a fleet of apps and a growing set of trained behaviours for UNITE creatures (including the
physical Unitree R1). Today the information about them is spread across repos, run folders and reports. There is no single
place that says *which behaviours exist, how far along each one is, which version is good, and which app has it*, and
no clear moment where a behaviour goes from "still training" to "approved and shippable".

**Solution.** PoPunkouterSoftware is the owner's home base, with two faces:

- **Public front door.** Anyone can browse the owner's apps: what each one is, how it is built, screenshots and a link.
- **Private home base** (owner only). Fleet management for the apps and Azure resources, plus the **behaviour
  workshop**: every UNITE behaviour is planned, trained in a sandbox, watched in 3D across slightly different
  environments, approved by the owner, versioned, and exported as a complete package into another UNITE app.

**Value.** Behaviours *originate here*. One place decides what is good enough, so every app (and the real robot)
gets a behaviour the owner has watched, stress-tested and signed off, and the owner always knows who has which version.

## 2. Personas

| Persona | Goals | Pain points | Motivation |
| --- | --- | --- | --- |
| **Visitor** (anyone, signed out) | See what the owner builds and how | Scattered repos, no overview | Curiosity, hiring, peers |
| **Owner** (signed in, only user) | Train behaviours until they are right, ship them to apps and the R1, keep the fleet healthy | Hard to tell which brain is "the good one"; copying a brain by hand misses files; no record of what went where | Robust behaviours that survive the real world, less bookkeeping |

## 3. Epics & user stories

Priority: **P0** = MVP, **P1** = soon after, **P2** = later.

### Epic A — Public app showcase

- **A1 (P0)** As a visitor, I want to browse all the owner's apps with a description, tech details and screenshots,
  so that I understand what each one does and how it is built.
  - *AC:* every listed app shows name, one-line pitch, tech details, at least one screenshot (or a clear "no screenshot
    yet"), and a live link when one exists.
  - *AC:* nothing about behaviours, training, fleet health or costs is visible while signed out.
- **A2 (P1)** As the owner, I want to refresh an app's screenshots on demand, so the showcase doesn't go stale.

### Epic B — Behaviour catalogue (owner)

- **B1 (P0)** As the owner, I want one list of every behaviour grouped as **Not trained / In progress / Complete**, so I
  can see at a glance what is done and what is next.
  - *AC:* each row shows behaviour name, creature, status, latest version, approved version (if any), last trained, and
    key stats (training time/steps, environment results, which apps have it).
  - *AC:* filter by status; every behaviour is for the R1 (one creature in this release).
  - *AC:* each row also shows the UNITE tier badges (dev / release / portable / robot-ready) of its newest result.
- **B2 (P0)** As the owner, I want to add a planned behaviour (name, creature, what it must do, importance), so it
  appears as *Not trained* before any training exists.
- **B3 (P0)** As the owner, I want a behaviour's detail view with its versions, the requirements for each version,
  its training history and stats, so I can judge it in one place.

### Epic C — Sandbox training

- **C1 (P0)** As the owner, I want to start training a behaviour from this app, so that behaviours originate here.
  - *AC:* starting moves a *Not trained* behaviour to *In progress*.
  - *AC:* the training uses the slightly-different-environments set (Epic E) so the result is robust.
- **C2 (P0)** As the owner, I want to stop training and later continue from where it stopped, as many times as needed,
  so I can watch progress between sessions without losing work.
  - *AC:* continuing builds on the last saved progress, not from scratch.
  - *AC:* the app shows whether something is training right now, for how long, and its latest progress.
- **C3 (P1)** As the owner, I want to see the training progress over time (how good it's getting), so I know when it's
  worth watching.

### Epic D — Watch & approve

- **D1 (P0)** As the owner, I want to watch the latest trained result in 3D in the app, so I can judge it with my own eyes.
- **D2 (P0)** As the owner, I want to switch the 3D view between the environment variations, so I see how it copes
  outside the nominal case.
- **D3 (P0)** As the owner, I want to **mark it Complete**, so that it becomes a numbered version and can be exported.
  - *AC:* marking Complete freezes that exact result as version *N* (v1, v2, …) with its stats and environment results.
  - *AC:* only the owner's action changes status; nothing is promoted automatically.
  - *AC:* marking Complete is refused, with the reason shown, when the result does not follow UNITE or is not usable
    across apps (rule 11). This is a conformance check, not a quality score: quality stays the owner's call.
- **D4 (P0)** As the owner, I want to **improve a Complete behaviour** with new requirements, so I get a new version
  without disturbing the approved one.
  - *AC:* the behaviour goes back to *In progress* for the new version; the previous Complete version stays exportable
    until the new one is marked Complete.
- **D5 (P1)** As the owner, I want to compare two versions side by side in the 3D view.

### Epic E — Environment variations (robustness)

- **E1 (P0)** As the owner, I want a fixed set of slightly different environments (e.g. uneven ground, slopes, pushes,
  slippery and grippy floors, heavier/lighter body, sensor noise and delay), so behaviours are trained and checked for
  the real world, especially for the physical R1.
- **E2 (P0)** As the owner, I want a simple **held up / fell** result per variation for each version, so I can see
  robustness without reading logs.
- **E3 (P2)** As the owner, I want purpose-built scenes (court, track) to watch a behaviour in context.

### Epic F — Export to UNITE apps

- **F1 (P0)** As the owner, I want to download a **complete package** for a Complete version, so the target app has
  everything it needs.
  - *AC:* the package holds the brain, the creature body/model it was trained on, a card (behaviour, version,
    requirements, stats, environment results, date), and the UNITE contract information an app needs to load it.
- **F2 (P0)** As the owner, I want to copy that package straight into one of my UNITE apps, so I don't place files by hand.
  - *AC:* only available when the owner's PC is connected; otherwise the app says so and offers the download.
  - *AC:* the target list shows only apps that follow UNITE.
- **F3 (P0)** As the owner, I want the app to remember which app received which version, so I can see e.g.
  "PoBasketball has walk v3; v5 is Complete".

### Epic G — Fleet & Azure (owner)

- **G1 (P0, exists)** As the owner, I want my apps' health, CI, uncommitted work, Azure resources and costs in one
  place, so I can spot what needs attention. *(Kept as is; not redesigned by this PRD.)*

## 4. Core workflows & state machines

### Behaviour status (owner-set)

```
            add                start training
 (none) ──────────► Not trained ─────────────► In progress ◄──────────┐
                                                │  ▲                   │
                                     stop/continue (repeat)            │ improve
                                                │                      │ (new requirements)
                                   mark Complete▼                      │
                                             Complete (vN frozen) ─────┘
```

- *Not trained*: planned, no training result yet.
- *In progress*: has training results the owner hasn't approved. Training can be running or stopped.
- *Complete*: the owner approved; the latest version is frozen and exportable. Improving it opens version N+1 as
  *In progress* while vN stays exportable.

### Training session

`idle → running → stopped (progress saved) → running …` until the owner marks Complete. One training run per
behaviour at a time.

### Export

`choose Complete version → (download package) | (pick UNITE app → copy → record "app X has vN")`.

## 5. Scope

**In scope (MVP):** public app showcase; owner behaviour catalogue with the three statuses; add a planned behaviour;
start/stop/continue training here; 3D watch with environment variations; held-up/fell results; mark Complete →
version; improve → new version; package download; copy to a UNITE app (PC connected); who-has-what record; existing
fleet/Azure pages unchanged.

**Out of scope (later):** creatures other than the R1; the non-UNITE trainers in other repos; public 3D viewer;
purpose-built scenes; automatic promotion by score; side-by-side version compare (P1); pushing a version onto the
physical R1 directly from the app (the package must already be fit for it; the copy onto the robot stays manual);
multi-user access; editing the environment set from the UI.

## 6. Business rules & invariants

1. Only the owner can see or change anything except the public app showcase.
2. Status changes only by the owner's action, except *Not trained → In progress*, which happens when training first
   produces a result.
3. A version number is given only at *mark Complete*, increases by one per behaviour, and is never reused or edited.
4. A Complete version is immutable: its brain, body, requirements, stats and environment results never change.
5. Only Complete versions can be exported. "Latest" means the newest Complete version.
6. Every version records which version it was improved from (lineage), if any.
7. A behaviour belongs to exactly one creature; a package only goes to an app that uses that creature and follows UNITE.
8. The environment variations for training and for the held-up/fell results are the same fixed set, so results
   compare across versions; changing the set is a deliberate, recorded change.
9. One active training run per behaviour; starting while one runs is refused with a reason.
10. Export copy requires the owner's PC to be connected; without it, only the download is offered. The who-has-what
    record is written only after a successful copy.
11. Every behaviour made here follows UNITE and is usable across UNITE apps: a version that fails that check cannot
    be marked Complete or exported.
12. All behaviours are for the Unitree R1 in this release.

**Edge cases:** training stopped by a machine failure keeps the last saved progress; marking Complete with no result
is refused; a target app that already has a newer version gets a warning before downgrade; a behaviour with Complete
versions can't be deleted, only retired.
