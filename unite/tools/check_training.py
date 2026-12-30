# /// script
# requires-python = "==3.12.*"
# dependencies = []
# ///
"""Check a training card and an app world against the UNITE training envelope (RULES.md R35-R42).

    python check_training.py card path/to/policy.training.json     # a policy's training card
    python check_training.py world path/to/world.json               # an app's world
    python check_training.py --envelope-hash                         # what a card must pin
    python check_training.py --selftest

A card has two outcomes, kept apart on purpose:

* **errors** -- the card breaks the training standard: missing fields, randomisation narrower than the
  envelope, a different termination rule, missing core reward terms, logs without per-term columns,
  hashes that do not match the contract. The export guard aborts on any of these, whatever the tier.
* **not portable** -- the card follows the standard but has not earned cross-app use yet: tier below
  `release`, too few env steps, an eval corner missing or failing, or no benchmark. Such a policy may
  run in the app that trained it, never in another (R41).

A posture card (R49-R51: the card has a `posture` block other than `standing`) is checked against
postures.json instead where the posture differs: its own termination rule, the R37 factors that do not apply declared
at nominal (and the rest still covering the envelope), its own eval corners and the skill's pass rule. Its second
outcome is **posture-portable**: portable on that posture only (a runner holding the robot on the gantry, or lying it
down), never `portable` (R41), which keeps meaning a free-standing real-Earth brain.

Exit codes: 0 = valid (card: and portable, or posture-portable), 1 = errors, 3 = valid card but not portable,
2 = cannot decide.
"""

import argparse
import csv
import fnmatch
import json
import os
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pocontract_lib as L  # noqa: E402
import unite_posture as P  # noqa: E402

ENVELOPE_PATH = L.UNITE / "training-envelope.json"
CARD_SUFFIX = ".training.json"
# Earlier envelopes with the exact same physical training ranges (randomisation, noise, termination, core rewards)
# where only the eval corners/pass thresholds changed (v4 -> v5 -> v6 two-tier physical vs virtual); existing
# published v4/v5 brains stay valid and re-gradable without retraining.
COMPATIBLE_ENVELOPES = {
    4: "67971e4d8bc3d4adb1743aaaa89b3772fba256a009c8e7ad4ee7268cfd988321",
    5: "78afbffcb05fb5b6327dbcd779488dd611e691a921db5b7b7b87d315fa0902ee",
}


def load_envelope(path=ENVELOPE_PATH):
    return json.loads(Path(path).read_text(encoding="utf-8"))


def envelope_compatible(card_version, card_sha256, env) -> bool:
    """True when a card's envelope pin matches the current envelope or a compatible predecessor (v4/v5 -> v6)."""
    if card_version == env["envelope_version"] and card_sha256 == envelope_sha256(env):
        return True
    return env["envelope_version"] in (5, 6) and COMPATIBLE_ENVELOPES.get(card_version) == card_sha256


def is_physical_robot(creature: str | None, env: dict | None = None) -> bool:
    """True for physical robot hardware (strict 10-corner real-Earth gate), else virtual/game tier."""
    if not creature:
        return True
    env = env or load_envelope()
    phys = (env.get("eval_virtual") or {}).get("physical_creatures") or ["unitree_r1_a5"]
    return str(creature) in phys


def eval_profile(env: dict, creature: str | None = None, contract: dict | None = None) -> tuple[dict, dict, int, str]:
    """Return `(corners, pass_rules, episodes_min, tier_name)` for `creature` under `env`.

    Physical robots (`unitree_r1_a5`) use the strict 10-corner `eval` block.
    Virtual/game models use `eval_virtual` (5 game-world corners, looser pass limits; humanoids keep strong 0.8 m/s
    boxing push while smaller non-humanoid creatures scale push to `small_creature_push_mps`).
    """
    virt = env.get("eval_virtual")
    if not virt or is_physical_robot(creature, env):
        ev = env["eval"]
        return dict(ev["corners"]), dict(ev["pass"]), int(ev["episodes_min"]), "physical_robot"

    corners = {k: dict(v) for k, v in virt["corners"].items()}
    kind = ""
    if isinstance(contract, dict):
        kind = str(contract.get("kind") or "").lower()
    elif creature:
        cp = L.CREATURES / str(creature) / "contract.json"
        if cp.is_file():
            try:
                kind = str(json.loads(cp.read_text(encoding="utf-8")).get("kind") or "").lower()
            except (OSError, ValueError):
                kind = ""
    if kind and kind != "humanoid" and "push" in corners and "small_creature_push_mps" in virt:
        corners["push"] = {"push_max_mps": float(virt["small_creature_push_mps"])}
    return corners, dict(virt["pass"]), int(virt.get("episodes_min", env["eval"]["episodes_min"])), "virtual"


def eval_optional_corners(env: dict, creature: str | None = None) -> dict:
    """Return the 5 extra real-Earth corners tried for non-R1 virtual models (optional, never block Complete)."""
    virt = env.get("eval_virtual")
    if not virt or is_physical_robot(creature, env):
        return {}
    mandatory = set(virt.get("corners") or {})
    return {k: dict(v) for k, v in env["eval"]["corners"].items() if k not in mandatory}


REWARD_SCALE_ENV = "UNITE_REWARD_SCALE"


def reward_scale() -> dict:
    """``unite_train.py --reward-scale torque_l2=3,joint_limit=5`` as {term: factor}; set in the environment so the
    trainer's worker processes and the GPU pool read the same weights. Factors > 0: weights free, signs fixed."""
    raw = os.environ.get(REWARD_SCALE_ENV, "").strip()
    out = {}
    for part in filter(None, (p.strip() for p in raw.split(","))):
        k, _, v = part.partition("=")
        f = float(v)
        if not k or not f > 0:
            raise SystemExit(f"--reward-scale {part!r}: use term=factor with factor > 0 (signs are fixed)")
        out[k.strip()] = f
    return out


def reward_weights(env) -> dict:
    """The envelope's reference reward weights, times the run's --reward-scale (the envelope itself is unchanged)."""
    w = dict(env["reward"]["reference_weights"])
    for k, f in reward_scale().items():
        if k not in w:
            raise SystemExit(f"--reward-scale: unknown reward term {k!r} (known: {', '.join(sorted(w))})")
        w[k] = float(w[k]) * f
    return w


def envelope_sha256(env):
    """The envelope's fingerprint (L.fingerprint): comments ('_...' keys) do not count."""
    return L.fingerprint(env)


def card_path_for(policy):
    policy = Path(policy)
    return policy.with_name(policy.stem + CARD_SUFFIX)


def _contains(have, need):
    """have=[lo,hi] covers need=[lo,hi]."""
    try:
        return float(have[0]) <= float(need[0]) and float(have[1]) >= float(need[1])
    except (TypeError, ValueError, IndexError):
        return False


# ---------------------------------------------------------------- card


def card_posture(card):
    """The card's posture name: 'standing' for every card without a posture block (all earlier cards)."""
    return (card.get("posture") or {}).get("name") or P.STANDING


def validate_card(card, card_dir, env, contract=None):
    """Return (errors, not_portable_reasons, not_robot_ready_reasons). For a posture card (R50) the second list is
    the reasons it is not posture-portable."""
    E, N, R = [], [], []
    E2, N2 = _validate_card(card, card_dir, env, contract, E, N)
    tier = card.get("tier")
    if not E2 and env["trainer"]["tiers"].get(tier, {}).get("robot"):
        R = _validate_robot(card, card_dir, env, contract, E2)
    elif not E2:
        R = [f"tier {tier!r} is not 'robot'; a physical robot needs tier robot (R43)"]
    return E2, N2, R + ([] if not N2 else ["not portable, so not robot-ready"])


def _validate_robot(card, card_dir, env, contract, E):
    """R43: evidence that this ONNX may go to a physical robot. Errors go to E, gaps are returned."""
    R = []
    if contract is not None and not contract.get("hardware"):
        E.append(f"tier robot needs a creature with a hardware block (R21); {card.get('creature')} has none")
        return R
    rb, spec = card.get("robot") or {}, env["robot"]
    cal = rb.get("calibration") or {}
    if not cal.get("calibrated_at"):
        R.append("twin never calibrated against the robot (robot.calibration.calibrated_at is empty)")
    for k, lim in (
        ("parity_rms_deg", spec["calibration"]["parity_rms_deg_max"]),
        ("parity_max_deg", spec["calibration"]["parity_max_deg_max"]),
    ):
        if cal.get(k) is None or float(cal[k]) > lim:
            R.append(f"robot.calibration.{k} = {cal.get(k)}, must be <= {lim}")
    srd = rb.get("sim_real_diff") or {}
    if srd.get("max_deg") is None or float(srd["max_deg"]) > spec["sim_real_diff"]["max_deg_max"]:
        R.append(
            f"robot.sim_real_diff.max_deg = {srd.get('max_deg')}, must be <= "
            f"{spec['sim_real_diff']['max_deg_max']} at every tick"
        )
    if int(srd.get("ticks", 0)) < spec["sim_real_diff"]["min_ticks"]:
        R.append(f"robot.sim_real_diff.ticks = {srd.get('ticks')}, need >= {spec['sim_real_diff']['min_ticks']}")
    for k in ("sim_log", "real_log"):
        if srd.get(k) and not (Path(card_dir) / srd[k]).exists() and not Path(srd[k]).exists():
            R.append(f"robot.sim_real_diff.{k} {srd[k]} not found")
    if (rb.get("deploy_gate") or {}).get("passed") is not True:
        R.append("owner app deploy gate has not passed (robot.deploy_gate.passed)")
    done = [s for s in (rb.get("bringup") or {}) if (rb["bringup"][s] or {}).get("passed")]
    for s in spec["bringup_required"]:
        if s not in done:
            R.append(f"bring-up stage {s!r} not passed")
    order = spec["bringup_order"]
    for s in done:
        if s in order and any(p not in done for p in order[: order.index(s)]):
            E.append(f"bring-up stage {s!r} passed before an earlier stage; order is {order}")
    return R


def _log_excluded_by_app(card_dir: Path, filename: str) -> bool:
    """Return True when an ancestor unite.app.json excludes filename via brain_deploy_exclude."""
    cur = Path(card_dir).resolve()
    for directory in (cur, *cur.parents):
        cfg = directory / "unite.app.json"
        if cfg.is_file():
            try:
                data = json.loads(cfg.read_text(encoding="utf-8"))
            except (OSError, ValueError):
                return False
            if not isinstance(data, dict):
                return False
            patterns = data.get("brain_deploy_exclude") or []
            return any(fnmatch.fnmatch(filename, str(pat)) for pat in patterns if pat)
    return False


def _validate_card(card, card_dir, env, contract, E, N):

    for k in (
        "card_version",
        "envelope_version",
        "envelope_sha256",
        "creature",
        "interface_sha256",
        "morphology_sha256",
        "physics_sha256",
        "skill",
        "tier",
        "env",
        "randomisation",
        "obs_noise_std",
        "reward",
        "trainer",
        "logs",
        "eval",
    ):
        if k not in card:
            E.append(f"missing field {k!r}")
    if E:
        return E, N

    # pins
    if not envelope_compatible(card["envelope_version"], card["envelope_sha256"], env):
        E.append(
            f"card pins envelope v{card['envelope_version']} {str(card['envelope_sha256'])[:16]}..., "
            f"current is v{env['envelope_version']} {envelope_sha256(env)[:16]}... (R35)"
        )
    if contract is not None:
        for k in ("interface_sha256", "morphology_sha256", "physics_sha256"):
            if card[k] != contract["hashes"][k]:
                E.append(f"{k} {card[k][:16]}... != contract {contract['hashes'][k][:16]}... (R36)")

    # posture (R49/R50): which situation the brain was trained and certified in
    posture = card_posture(card)
    if posture != P.STANDING:
        pb, defs = card["posture"], P.load()
        if posture not in defs["postures"]:
            E.append(f"posture {posture!r} is not defined in postures.json")
            return E, N
        sname = card["skill"].get("name")
        if P.posture_of(sname) != posture:
            E.append(f"skill {sname!r} is not a {posture} skill in postures.json (R50)")
            return E, N
        # the card pins its own skill's definition (skill, posture, pass rule), not the whole file: a skill added or
        # changed later leaves this brain valid
        why = P.card_pin_error(pb, sname)
        if why:
            E.append(f"{why} (R50)")

    # env (R36)
    e, ee = card["env"], env["env"]
    lo, hi = ee["episode_s"]
    if not (lo <= float(e.get("episode_s", -1)) <= hi):
        E.append(f"env.episode_s {e.get('episode_s')} outside [{lo}, {hi}]")
    t = e.get("termination", {})
    want_term = P.termination(posture) if posture != P.STANDING else ee["termination"]
    for k, v in want_term.items():
        if t.get(k) != v:
            E.append(f"env.termination.{k} = {t.get(k)!r}, standard is {v!r}")
    r = e.get("reset", {})
    if not _contains(r.get("yaw_rad", [0, 0]), ee["reset"]["yaw_rad"]):
        E.append("env.reset.yaw_rad must cover the full circle")
    # card key -> envelope limit key
    for key, limit in (
        ("roll_pitch_max_rad", "roll_pitch_max_rad"),
        ("joint_std_rad", "joint_std_rad_max"),
        ("base_pos_std_m", "base_pos_std_m_max"),
    ):
        val = r.get(key)
        if val is None or float(val) > float(ee["reset"][limit]):
            E.append(f"env.reset.{key} = {val!r}, must be <= {ee['reset'][limit]}")
    rs, rs_lim = e.get("command_resample_s"), ee["command_resample_s"]
    if not rs or not (rs_lim[0] <= float(rs[0]) <= float(rs[1]) <= rs_lim[1]):
        E.append(f"env.command_resample_s {rs} must lie inside {rs_lim}")

    # randomisation (R37); a posture declares the factors that do not apply to it at nominal 0 (R49)
    dr = card["randomisation"]
    n_a = P.not_applicable(posture) if posture != P.STANDING else {}
    for k, need in env["randomisation_min"].items():
        if k.startswith("_"):
            continue
        if k not in dr:
            E.append(f"randomisation.{k} missing (must cover {need})")
        elif k in n_a:
            if [float(x) for x in dr[k]] != [0.0, 0.0]:
                E.append(
                    f"randomisation.{k} {dr[k]} claimed, but it does not apply to the {posture} posture "
                    f"({n_a[k]}); declare [0.0, 0.0] (R49)"
                )
        elif not _contains(dr[k], need):
            E.append(f"randomisation.{k} {dr[k]} does not cover the envelope {need}")
    for k, need in env["obs_noise_min_std"].items():
        if k.startswith("_"):
            continue
        if float(card["obs_noise_std"].get(k, 0.0)) < need:
            E.append(f"obs_noise_std.{k} {card['obs_noise_std'].get(k)} < {need}")

    # reward (R38)
    terms = card["reward"].get("terms", {})
    locomotion = card["skill"].get("kind", "locomotion") == "locomotion"
    core = env["reward"]["core_terms"]
    for name, sign in core.items():
        if name not in terms:
            if locomotion:
                E.append(f"reward term {name!r} missing (core term for locomotion skills)")
            continue
        w = float(terms[name])
        if (sign == "+" and w < 0) or (sign == "-" and w > 0):
            E.append(f"reward.{name} weight {w} has the wrong sign (standard: {sign})")
    for name in terms:
        if name not in core and not name.startswith(env["reward"]["extra_prefix"]):
            E.append(f"reward term {name!r} must be a core term or start with {env['reward']['extra_prefix']!r}")

    # trainer (R39)
    tr = card["trainer"]
    for k in env["trainer"]["required"]:
        if k not in tr:
            E.append(f"trainer.{k} missing")
    if tr.get("algorithm") not in env["trainer"]["algorithms"]:
        E.append(f"trainer.algorithm {tr.get('algorithm')!r} not in {env['trainer']['algorithms']}")
    net = tr.get("network", {})
    for k, v in env["trainer"]["network"].items():
        if net.get(k) != v:
            E.append(f"trainer.network.{k} = {net.get(k)!r}, standard is {v!r}")
    if contract is not None and tr.get("mujoco") != contract["physics"]["mujoco"]:
        E.append(f"trainer.mujoco {tr.get('mujoco')} != contract {contract['physics']['mujoco']} (R17)")
    tiers = env["trainer"]["tiers"]
    tier = card["tier"]
    if tier not in tiers:
        E.append(f"tier {tier!r} not in {sorted(tiers)}")
    else:
        if int(tr.get("env_steps", 0)) < tiers[tier]["min_env_steps"]:
            E.append(f"tier {tier} needs >= {tiers[tier]['min_env_steps']:,} env steps, card has {tr.get('env_steps')}")
        if not tiers[tier]["portable"]:
            N.append(
                f"tier {tier} is never portable; retrain at release (>= {tiers['release']['min_env_steps']:,} steps)"
            )

    # logs (R39)
    lg = env["logs"]
    log_file = Path(card_dir) / card["logs"].get("file", lg["file"])
    if not log_file.exists():
        if not _log_excluded_by_app(Path(card_dir), log_file.name):
            E.append(f"training log {log_file.name} not found beside the card")
    else:
        with open(log_file, newline="", encoding="utf-8") as f:
            header = next(csv.reader(f), [])
        need = lg["required_columns"] + [lg["per_term_prefix"] + t for t in terms]
        missing = [c for c in need if c not in header]
        if missing:
            E.append(f"{log_file.name} is missing columns {missing}")

    # eval (R40); a posture brain: its posture's corners and the skill's posture pass rule (R50)
    ev, env_ev = card["eval"].get("corners", {}), env["eval"]
    if posture != P.STANDING:
        rules = P.pass_rules(card["skill"]["name"])
        for corner in P.corners(posture, env):
            res = ev.get(corner)
            if res is None:
                N.append(f"eval corner {corner!r} not run ({posture} posture)")
                continue
            if int(res.get("episodes", 0)) < env_ev["episodes_min"]:
                N.append(f"eval {corner}: {res.get('episodes')} episodes < {env_ev['episodes_min']}")
            for why in P.corner_passes(res, rules):
                N.append(f"eval {corner}: {why} ({posture} pass rule)")
        if tier in env["benchmark"]["required_for"] and not card.get("benchmark", {}).get(env["benchmark"]["field"]):
            N.append(f"no benchmark.{env['benchmark']['field']} from {env['benchmark']['tool']}")
        return E, N
    # a slow skill's own rule (crawl): the body must cover this share of the commanded distance, so a creature that
    # lies still cannot pass on a small speed error alone. Imported here: unite_eval imports this module.
    import unite_eval as UE

    progress_min = UE.skill_task(card["skill"]["name"]).get("progress_frac_min") if locomotion else None
    corners_spec, pass_rules, episodes_min, _ = eval_profile(env, card.get("creature"), contract)
    for corner in corners_spec:
        res = ev.get(corner)
        if res is None:
            N.append(f"eval corner {corner!r} not run")
            continue
        if progress_min is not None and float(res.get("progress_frac", -1e9)) < float(progress_min):
            N.append(
                f"eval {corner}: progress_frac {res.get('progress_frac')} < {progress_min} "
                f"(covers too little of the commanded distance)"
            )
        if int(res.get("episodes", 0)) < episodes_min:
            N.append(f"eval {corner}: {res.get('episodes')} episodes < {episodes_min}")
        if float(res.get("falls_per_min", 1e9)) > pass_rules["falls_per_min_max"]:
            N.append(f"eval {corner}: falls_per_min {res.get('falls_per_min')} > {pass_rules['falls_per_min_max']}")
        if locomotion and float(res.get("lin_vel_err_mps", 1e9)) > pass_rules["lin_vel_err_mps_max"]:
            N.append(
                f"eval {corner}: lin_vel_err_mps {res.get('lin_vel_err_mps')} > {pass_rules['lin_vel_err_mps_max']}"
            )
        if float(res.get("peak_torque_frac", 1e9)) > pass_rules["peak_torque_frac_max"]:
            N.append(
                f"eval {corner}: peak_torque_frac {res.get('peak_torque_frac')} > "
                f"{pass_rules['peak_torque_frac_max']} of the actuator limit"
            )
        if float(res.get("joint_limit_hits_per_min", 1e9)) > pass_rules["joint_limit_hits_per_min_max"]:
            N.append(
                f"eval {corner}: joint_limit_hits_per_min {res.get('joint_limit_hits_per_min')} > "
                f"{pass_rules['joint_limit_hits_per_min_max']}"
            )

    # benchmark (R42)
    if tier in env["benchmark"]["required_for"] and not card.get("benchmark", {}).get(env["benchmark"]["field"]):
        N.append(f"no benchmark.{env['benchmark']['field']} from {env['benchmark']['tool']}")

    return E, N


def check_card_file(path, env=None, contract=None):
    path = Path(path)
    env = env or load_envelope()
    card = json.loads(path.read_text(encoding="utf-8"))
    if contract is None and "creature" in card:
        cp = L.CREATURES / card["creature"] / "contract.json"
        if cp.exists():
            contract = json.loads(cp.read_text(encoding="utf-8"))
    errors, notp, notr = validate_card(card, path.parent, env, contract)
    return card, errors, notp, notr


# ---------------------------------------------------------------- world


def validate_world(world, env, contracts=None):
    E = []
    wl = env["world_limits"]
    fr = world.get("floor_friction")
    fr = [fr, fr] if isinstance(fr, (int, float)) else fr
    if not fr or not (wl["floor_friction"][0] <= float(fr[0]) and float(fr[1]) <= wl["floor_friction"][1]):
        E.append(f"floor_friction {world.get('floor_friction')} outside {wl['floor_friction']}")
    for k in ("terrain_rough_max_m", "terrain_slope_max_deg", "action_latency_ms"):
        if float(world.get(k, 1e9)) > wl[k]:
            E.append(f"{k} {world.get(k)} > {wl[k]}")
    if world.get("condim") not in wl["condim"]:
        E.append(f"condim {world.get('condim')} not in {wl['condim']}")
    if [float(g) for g in world.get("gravity", [])] != wl["gravity"]:
        E.append(f"gravity {world.get('gravity')} != {wl['gravity']}")
    for cid, c in (contracts or {}).items():
        if abs(float(world.get("control_dt", -1)) - float(c["physics"]["control_dt"])) > 1e-9:
            E.append(f"control_dt {world.get('control_dt')} != {cid} contract {c['physics']['control_dt']}")
    return E


def check_world_file(path, env=None):
    env = env or load_envelope()
    world = json.loads(Path(path).read_text(encoding="utf-8"))
    contracts = {}
    for cid in world.get("creatures", []):
        cp = L.CREATURES / cid / "contract.json"
        if not cp.exists():
            return world, [f"creature {cid!r} has no contract (R28)"]
        contracts[cid] = json.loads(cp.read_text(encoding="utf-8"))
    return world, validate_world(world, env, contracts)


# ---------------------------------------------------------------- example + selftest


def example_card(env, contract, tier="release"):
    """A card that passes everything. Also the template a trainer fills in."""
    terms = dict(env["reward"]["reference_weights"])
    corners = {
        c: {
            "episodes": 20,
            "falls_per_min": 0.0,
            "lin_vel_err_mps": 0.1,
            "peak_torque_frac": 0.6,
            "joint_limit_hits_per_min": 0.0,
        }
        for c in env["eval"]["corners"]
    }
    card = {
        "card_version": 1,
        "envelope_version": env["envelope_version"],
        "envelope_sha256": envelope_sha256(env),
        "creature": contract["creature"] if "creature" in contract else contract["name"],
        "interface_sha256": contract["hashes"]["interface_sha256"],
        "morphology_sha256": contract["hashes"]["morphology_sha256"],
        "physics_sha256": contract["hashes"]["physics_sha256"],
        "skill": {
            "name": "walk",
            "kind": "locomotion",
            "command_ranges": {"vx": [-0.6, 0.6], "vy": [-0.4, 0.4], "wz": [-0.4, 0.4]},
        },
        "tier": tier,
        "env": {
            "episode_s": 20.0,
            "termination": dict(env["env"]["termination"]),
            "reset": {
                "yaw_rad": [-3.141593, 3.141593],
                "roll_pitch_max_rad": 0.05,
                "joint_std_rad": 0.02,
                "base_pos_std_m": 0.01,
            },
            "command_resample_s": [5.0, 10.0],
        },
        "randomisation": {k: list(v) for k, v in env["randomisation_min"].items() if not k.startswith("_")},
        "obs_noise_std": {k: v for k, v in env["obs_noise_min_std"].items() if not k.startswith("_")},
        "reward": {"terms": terms},
        "trainer": {
            "algorithm": "ppo",
            "seed": 0,
            "env_steps": 10_000_000,
            "num_envs": 4096,
            "hyperparameters": {"gamma": 0.99, "lam": 0.95, "clip": 0.2, "lr": 3e-4},
            "network": {"kind": "mlp", "export": "deterministic_mean", "hidden": [256, 256, 128]},
            "hardware": "example",
            "wall_s": 3600,
            "mujoco": contract["physics"]["mujoco"],
        },
        "logs": {"file": env["logs"]["file"]},
        "eval": {"corners": corners},
        "benchmark": {"steps_per_s": 50000},
    }
    if tier == "robot":
        card["robot"] = {
            "calibration": {
                "file": "RobotControl/configs/sim_calibration.yaml",
                "calibrated_at": "YYYY-MM-DD",
                "parity_rms_deg": 1.0,
                "parity_max_deg": 3.0,
            },
            "sim_real_diff": {"max_deg": 3.0, "ticks": 500, "sim_log": None, "real_log": None},
            "deploy_gate": {
                "app": "PoRobotTrain",
                "deploy_json": "RobotControl/models/<skill>/deploy.json",
                "passed": True,
            },
            "bringup": {
                "gantry": {"passed": True, "date": "YYYY-MM-DD"},
                "low_gain": {"passed": True, "date": "YYYY-MM-DD"},
            },
        }
    return card


def example_posture_card(env, contract, skill="air_step", tier="release"):
    """A posture card (R50) that passes everything: the template a posture trainer fills in."""
    posture = P.posture_of(skill)
    card = example_card(env, contract, tier=tier)
    sd = P.skill_def(skill)
    card["skill"] = {
        "name": skill,
        "kind": "posture",
        "command_ranges": {k: list(sd["command"][k]) for k in ("vx", "vy", "wz")},
    }
    card["env"]["termination"] = P.termination(posture)
    for k in P.not_applicable(posture):
        card["randomisation"][k] = [0.0, 0.0]
    card["reward"]["terms"].update({"task_torque_sat": -2.0, "task_joint_stop": -2.0, **P.task_weights()})
    ok = {
        "episodes": 20,
        "falls_per_min": 0.0,
        "lin_vel_err_mps": 0.01,
        "peak_torque_frac": 0.3,
        "joint_limit_hits_per_min": 0.0,
        "peak_joint_speed_rad_s": 1.0,
        "track_rms_rad": 0.05,
    }
    card["eval"] = {"corners": {cn: dict(ok) for cn in P.corners(posture, env)}}
    card["posture"] = P.card_block(skill)
    return card


def write_example_log(dirpath, env, terms):
    cols = env["logs"]["required_columns"] + [env["logs"]["per_term_prefix"] + t for t in terms]
    with open(Path(dirpath) / env["logs"]["file"], "w", newline="", encoding="utf-8") as f:
        csv.writer(f).writerow(cols)


def selftest():
    env = load_envelope()
    contract = json.loads((L.CREATURES / "unitree_r1_a5" / "contract.json").read_text(encoding="utf-8"))
    tmp = Path(tempfile.mkdtemp(prefix="unite-training-selftest-"))
    ok = True

    def run(label, card, expect_errors, expect_portable, with_log=True, expect_robot=None):
        nonlocal ok
        d = tmp / label
        d.mkdir()
        if with_log:
            write_example_log(d, env, card["reward"]["terms"])
        e, n, r = validate_card(card, d, env, contract)
        good = bool(e) == expect_errors and (not n) == expect_portable
        if expect_robot is not None:
            good &= (not r) == expect_robot
        ok &= good
        why = (e or n or r or ["-"])[0]
        print(
            f"{label:22s} errors={len(e)} not_portable={len(n)} not_robot={len(r)}  "
            f"{'PASS' if good else 'FAIL'}  ({why})"
        )

    run("release_ok", example_card(env, contract), False, True)
    run(
        "dev_tier",
        example_card(env, contract, tier="dev") | {"trainer": example_card(env, contract)["trainer"]},
        False,
        False,
    )
    c = example_card(env, contract)
    c["randomisation"]["floor_friction"] = [0.6, 1.0]
    run("narrow_friction", c, True, True)
    c = example_card(env, contract)
    c["reward"]["terms"].pop("upright")
    run("missing_core_term", c, True, True)
    c = example_card(env, contract)
    c["reward"]["terms"]["foot_clearance"] = 0.1
    run("unprefixed_term", c, True, True)
    c = example_card(env, contract)
    c["env"]["termination"]["fall_height_frac"] = 0.4
    run("other_termination", c, True, True)
    c = example_card(env, contract)
    c["interface_sha256"] = "0" * 64
    run("wrong_interface", c, True, True)
    c = example_card(env, contract)
    c["eval"]["corners"]["friction_lo"]["falls_per_min"] = 4.0
    run("eval_fails", c, False, False)
    run("no_log", example_card(env, contract), True, True, with_log=False)
    c = example_card(env, contract)
    c["eval"]["corners"]["motor_weak"]["peak_torque_frac"] = 1.05
    run("torque_saturates", c, False, False)
    c = example_card(env, contract)
    c["envelope_version"] = 4
    c["envelope_sha256"] = COMPATIBLE_ENVELOPES[4]
    run("v4_compatible", c, False, True)
    c = example_card(env, contract)
    c["envelope_version"] = 5
    c["envelope_sha256"] = COMPATIBLE_ENVELOPES[5]
    run("v5_compatible", c, False, True)
    c = example_card(env, contract)
    c["envelope_version"] = 4
    c["envelope_sha256"] = "0" * 64
    run("v4_wrong_hash", c, True, True)

    # Envelope v6 two-tier eval profile: physical robot (R1) keeps 10 strict corners; virtual models get 5 game corners.
    r1_corners, r1_pass, _, r1_tier = eval_profile(env, "unitree_r1_a5", contract)
    vh_corners, vh_pass, _, vh_tier = eval_profile(env, "grandma", {"kind": "humanoid"})
    vs_corners, vs_pass, _, vs_tier = eval_profile(env, "audience_spider8", {"kind": "arachnid"})
    tier_ok = (
        r1_tier == "physical_robot"
        and len(r1_corners) == 10
        and r1_pass["falls_per_min_max"] == 1.0
        and vh_tier == "virtual"
        and len(vh_corners) == 5
        and vh_corners["push"]["push_max_mps"] == 0.8
        and vh_pass["falls_per_min_max"] == 3.5
        and vh_pass["joint_limit_hits_per_min_max"] == 5.0
        and vs_tier == "virtual"
        and len(vs_corners) == 5
        and vs_corners["push"]["push_max_mps"] == 0.35
    )
    print(f"{'v6_two_tier_profile':22s} {'PASS' if tier_ok else 'FAIL'}")
    ok &= tier_ok
    c = example_card(env, contract)
    c["eval"]["corners"]["friction_lo"]["falls_per_min"] = 1.5  # > 1.0 strict R1 physical limit
    run("r1_strict_falls", c, False, False)
    virt_contract = {**contract, "creature": "grandma", "kind": "humanoid"}
    vc = example_card(env, virt_contract)
    vc["creature"] = "grandma"
    vc["eval"]["corners"] = {
        k: {
            "episodes": 20,
            "falls_per_min": 2.5,
            "lin_vel_err_mps": 0.2,
            "peak_torque_frac": 0.9,
            "joint_limit_hits_per_min": 3.0,
            "pass": True,
        }
        for k in vh_corners
    }
    d = tmp / "virtual_5corner_ok"
    d.mkdir()
    write_example_log(d, env, vc["reward"]["terms"])
    ve, vn, _vr = validate_card(vc, d, env, virt_contract)
    vok = (not ve) and (not vn)
    print(f"{'virtual_5corner_ok':22s} {'PASS' if vok else 'FAIL'}  ({(ve or vn or ['-'])[0]})")
    ok &= vok

    # robot tier (R43)
    run("robot_ok", example_card(env, contract, tier="robot"), False, True, expect_robot=True)
    run("release_not_robot", example_card(env, contract), False, True, expect_robot=False)
    c = example_card(env, contract, tier="robot")
    c["robot"]["calibration"]["calibrated_at"] = None
    run("robot_uncalibrated", c, False, True, expect_robot=False)
    c = example_card(env, contract, tier="robot")
    c["robot"]["sim_real_diff"]["max_deg"] = 7.5
    run("robot_sim_real_gap", c, False, True, expect_robot=False)
    c = example_card(env, contract, tier="robot")
    c["robot"]["bringup"] = {"free": {"passed": True}}
    run("robot_skipped_bringup", c, True, True, expect_robot=False)
    # A simulation-only creature: the R1 contract without its hardware block (R1 is the only creature kept, 2026-12-04).
    sim_only = {k: v for k, v in contract.items() if k != "hardware"}
    d = tmp / "robot_no_hardware"
    d.mkdir()
    c = example_card(env, sim_only, tier="robot")
    write_example_log(d, env, c["reward"]["terms"])
    e, _n, _r = validate_card(c, d, env, sim_only)
    good = any("hardware block" in x for x in e)
    print(f"{'robot_no_hardware':22s} {'PASS' if good else 'FAIL'}  ({(e or ['-'])[0]})")
    ok &= good

    # postures (R49-R51)
    run("posture_ok", example_posture_card(env, contract), False, True)
    run("supine_ok", example_posture_card(env, contract, "supine_leg_cycle"), False, True)
    c = example_posture_card(env, contract)
    c["randomisation"]["push_max_mps"] = [0.0, 0.8]
    run("posture_claims_push", c, True, True)
    c = example_posture_card(env, contract)
    c["randomisation"]["motor_strength_scale"] = [0.9, 1.0]
    run("posture_narrow_motor", c, True, True)
    c = example_posture_card(env, contract)
    c["env"]["termination"] = dict(env["env"]["termination"])
    run("posture_fall_rule", c, True, True)
    c = example_posture_card(env, contract)
    c["eval"]["corners"]["motor_weak"]["peak_torque_frac"] = 0.7  # fine for R40 (0.9), over air_step's 0.5 cap
    run("posture_torque_cap", c, False, False)
    c = example_posture_card(env, contract)
    c["eval"]["corners"]["latency_max"]["falls_per_min"] = 0.5  # one anchor tear-off is one too many
    run("posture_terminated", c, False, False)
    c = example_posture_card(env, contract)
    c["eval"]["corners"].pop("sensor_noise")
    run("posture_corner_missing", c, False, False)
    c = example_posture_card(env, contract)
    c["posture"]["skill_sha256"] = "0" * 64  # the skill's definition changed since the card was written
    run("posture_stale_defs", c, True, True)
    c = example_posture_card(env, contract)
    c["posture"].pop("skill_sha256")  # a v4 card pins its skill by skill_sha256 only; a v3 card is migrated first
    run("posture_no_skill_pin", c, True, True)
    good = "postures_sha256" not in example_posture_card(env, contract)["posture"]  # no whole-file pin in a v4 card
    print(f"{'posture_no_file_pin':22s} {'PASS' if good else 'FAIL'}")
    ok &= good
    c = example_posture_card(env, contract)
    c["posture"]["name"] = "supine"
    run("posture_wrong_skill", c, True, True)

    w_ok = {
        "app": "x",
        "floor_friction": [0.6, 1.0],
        "terrain_rough_max_m": 0.0,
        "terrain_slope_max_deg": 0.0,
        "action_latency_ms": 10,
        "condim": 3,
        "gravity": [0, 0, -9.81],
        "control_dt": 0.02,
    }
    good = not validate_world(w_ok, env, {"unitree_r1_a5": contract})
    print(f"{'world_ok':22s} {'PASS' if good else 'FAIL'}")
    ok &= good
    bad = validate_world(w_ok | {"floor_friction": 1.6, "condim": 6}, env, {"unitree_r1_a5": contract})
    good = len(bad) == 2
    print(f"{'world_outside':22s} {'PASS' if good else 'FAIL'}  ({len(bad)} problems)")
    ok &= good

    print("SELFTEST", "OK" if ok else "FAILED", f"({tmp})")
    return 0 if ok else 1


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("what", nargs="?", choices=["card", "world", "example"])
    ap.add_argument("path", nargs="?")
    ap.add_argument("--creature", help="for 'example': the creature to fill in")
    ap.add_argument("--tier", default="dev", help="for 'example': smoke | dev | release | robot")
    ap.add_argument("--envelope-hash", action="store_true")
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args()

    env = load_envelope()
    if a.selftest:
        return selftest()
    if a.envelope_hash:
        print(f"envelope v{env['envelope_version']} {envelope_sha256(env)}")
        return 0
    if a.what == "example":
        cid = a.creature or "unitree_r1_a5"
        contract = json.loads((L.CREATURES / cid / "contract.json").read_text(encoding="utf-8"))
        print(json.dumps(example_card(env, contract, tier=a.tier), indent=2))
        return 0
    if not a.what or not a.path:
        ap.error("give 'card <path>', 'world <path>', 'example --creature <id>', --envelope-hash or --selftest")
    if not Path(a.path).exists():
        print(f"ERROR: {a.path} not found", file=sys.stderr)
        return 2

    if a.what == "world":
        _w, errors = check_world_file(a.path, env)
        for e in errors:
            print(f"  - {e}")
        print("WORLD INSIDE ENVELOPE" if not errors else "WORLD OUTSIDE ENVELOPE")
        return 0 if not errors else 1

    card, errors, notp, notr = check_card_file(a.path, env)
    posture = card_posture(card)
    for e in errors:
        print(f"  ERROR {e}")
    for n in notp:
        print(f"  not {'posture-' if posture != P.STANDING else ''}portable: {n}")
    if card.get("tier") == "robot":
        for r in notr:
            print(f"  not robot-ready: {r}")
    if errors:
        print("CARD BREAKS THE TRAINING STANDARD")
        return 1
    if posture != P.STANDING:  # R50: portable on its posture only, never a free-standing brain
        print(
            f"CARD OK, POSTURE-PORTABLE ({posture} only, R50)"
            if not notp
            else f"CARD OK, NOT POSTURE-PORTABLE ({posture}, own app only)"
        )
    else:
        print("CARD OK, PORTABLE" if not notp else "CARD OK, NOT PORTABLE (own app only)")
    if card.get("tier") == "robot":
        print("ROBOT-READY: deploy through the owner app's gate, staged" if not notr else "NOT ROBOT-READY")
    return 0 if not notp and (card.get("tier") != "robot" or not notr) else 3


if __name__ == "__main__":
    sys.exit(main())
