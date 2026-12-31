# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "numpy==2.5.5",
#   "onnx==1.23.2",
# ]
# ///
"""Write and verify a policy sidecar against a UNITE creature contract.

This is the implementation of RULES.md R10 (sidecar) and R11 (the export guard). Every repo calls
this instead of writing its own check, so "conforms" means one thing everywhere.

    # the export guard: abort if the network does not match the contract (exit 1)
    python verify_policy.py path/to/policy.onnx --creature unitree_r1_a5 --check

    # write or refresh the sidecar beside the onnx after a passing check
    python verify_policy.py path/to/policy.onnx --creature unitree_r1_a5 --write

    # re-verify an existing sidecar (what a runtime does at load time)
    python verify_policy.py path/to/policy.onnx --creature unitree_r1_a5 --verify-sidecar

    # build a synthetic conforming policy, to test the tool itself
    python verify_policy.py --selftest

Training standard (R35-R43): a `<policy>.training.json` card beside the onnx is validated by `check_training.py`. A
card that breaks the standard fails the guard. `--require-card` makes a missing card fatal (every new app passes it).

The v4 sidecar says where a brain may run in one field and two flags: `scope` ("portable" = free-standing, any
conforming app; "posture" = only a robot held in `posture`; "app" = only the app scene `app_scene`), `ready` (it passes
the gate of its scope) and `robot_ready` (it may drive the real robot, within its scope; never for an app brain).
`portable` is kept and is exactly `scope == "portable" and ready`. A loader checks the scope before any flag:

  --require-portable          refuses everything but a ready portable brain (R41).
  --require-posture NAME      the runner holds the robot in NAME: only a ready posture brain of NAME (R50).
  --require-app APP           the runtime is APP: its ready app brain, or a ready portable brain (R53).
  --require-robot-ready       the brain may drive the real robot (R43: card tier `robot` with calibration,
                              sim_real_diff, deploy-gate and staged bring-up evidence; the owner app's deploy gate
                              still runs on top). A posture brain passes it only together with --require-posture
                              <its posture>; an app brain never passes it.

Exit codes: 0 = OK, 1 = the policy does not conform, 2 = the tool cannot decide (missing file, etc).

Needs `onnx` and `hashlib` only. `onnxruntime` is not required.
"""

import argparse
import hashlib
import json
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_training as T  # noqa: E402
import pocontract_lib as L  # noqa: E402
import unite_posture as P  # noqa: E402

SIDECAR_SUFFIX = ".json"
SCOPES = ("portable", "posture", "app")


# ---------------------------------------------------------------- inspection


def _dims(value_info):
    """Concrete dims with a dynamic batch folded to 1."""
    t = value_info.type.tensor_type
    if not t.HasField("shape"):
        return None
    dims = []
    for d in t.shape.dim:
        if d.HasField("dim_value") and d.dim_value > 0:
            dims.append(int(d.dim_value))
        else:
            dims.append(1)  # dynamic / symbolic
    return dims


def inspect(onnx_path):
    import onnx

    model = onnx.load(str(onnx_path))
    g = model.graph
    init = {i.name for i in g.initializer}

    ins = [_ for _ in g.input if _.name not in init]
    outs = list(g.output)
    if len(ins) != 1:
        raise SystemExit(f"{onnx_path.name}: expected 1 graph input, found {[i.name for i in ins]}")
    if len(outs) != 1:
        raise SystemExit(f"{onnx_path.name}: expected 1 graph output, found {[o.name for o in outs]}")

    in_dims = _dims(ins[0])
    out_dims = _dims(outs[0])
    opset = None
    for o in model.opset_import:
        if o.domain in ("", "ai.onnx"):
            opset = int(o.version)

    meta = {p.key: p.value for p in model.metadata_props}
    graph_contract = None
    graph_contract_error = None
    if "unite.graph_contract" in meta:
        try:
            graph_contract = json.loads(meta["unite.graph_contract"])
        except ValueError as exc:
            graph_contract_error = f"invalid JSON in ONNX metadata unite.graph_contract ({exc})"
    parity_probe = None
    parity_probe_error = None
    if "unite.parity_probe" in meta:
        try:
            parity_probe = json.loads(meta["unite.parity_probe"])
        except ValueError as exc:
            parity_probe_error = f"invalid JSON in ONNX metadata unite.parity_probe ({exc})"

    return {
        "input_name": ins[0].name,
        "input_dims": in_dims,
        "output_name": outs[0].name,
        "output_dims": out_dims,
        "opset": opset,
        "nodes": [(n.op_type, list(n.input), list(n.output)) for n in g.node],
        "initializer_names": init,
        "n_nodes": len(g.node),
        "metadata_props": meta,
        "graph_contract": graph_contract,
        "graph_contract_sha256": meta.get("unite.graph_contract_sha256"),
        "graph_contract_error": graph_contract_error,
        "parity_probe": parity_probe,
        "parity_probe_error": parity_probe_error,
    }


def flat(x):
    return [d for d in x if d != 1] or [1]


def detect_baked_normalisation(info):
    """R9: normalisation must live in the runtime, not the graph.

    Heuristic: a Sub whose operands are the graph input and an initializer, feeding a Mul with an
    initializer, is (x - mean) * inv_std baked into the first layer. That is what an ML-Agents export
    looks like. Reports the chain, does not guess intent.
    """
    init = info["initializer_names"]
    source = {info["input_name"]}
    hits = []
    for op, ins, outs in info["nodes"]:
        if op == "Sub" and info["input_name"] in ins and any(i in init for i in ins):
            hits.append(("Sub", ins, outs))
            source.update(outs)
        elif op == "Mul" and any(i in source for i in ins) and any(i in init for i in ins):
            hits.append(("Mul", ins, outs))
    return hits


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


# ---------------------------------------------------------------- contract checks


def contract_path(creature):
    return L.CREATURES / creature / "contract.json"


def load_contract(creature):
    p = contract_path(creature)
    if not p.exists():
        known = sorted(d.name for d in L.CREATURES.iterdir() if d.is_dir() and (d / "contract.json").exists())
        raise SystemExit(
            f"no contract for {creature!r} at {p}\nknown creatures: {known}\n"
            f"R28: stop and report the gap; do not invent a contract."
        )
    return json.loads(p.read_text(encoding="utf-8"))


def app_scene_of_card(policy):
    """The card's app_scene block (R53) or None. An app brain's input is the contract's observation plus
    app_scene.n_extra inputs; everything else (interface, hashes, actions) is the contract's."""
    card_path = T.card_path_for(policy)
    if not card_path.exists():
        return None
    try:
        return json.loads(card_path.read_text(encoding="utf-8")).get("app_scene")
    except (OSError, ValueError):
        return None


def app_extra(block) -> int:
    return int((block or {}).get("n_extra") or 0)


def check(policy, creature, allow_baked_norm=False, require_card=False):
    """Return (problems, info, contract)."""
    c = load_contract(creature)
    info = inspect(policy)
    problems = []

    app = app_scene_of_card(policy)
    want_obs = int(c["observation"]["n_obs"]) + app_extra(app)
    if app:
        info["app_scene"] = app
    want_act = int(c["action"]["n_action"])

    in_flat = flat(info["input_dims"] or [])
    out_flat = flat(info["output_dims"] or [])

    if len(in_flat) != 1 or in_flat[0] != want_obs:
        of_app = f", of which {app_extra(app)} are app scene {app.get('id')} inputs" if app else ""
        problems.append(
            f"input is {info['input_dims']} -> {in_flat}, contract {creature} wants [{want_obs}] "
            f"(n_obs={want_obs}{of_app}); first differing slot cannot be named from shape alone"
        )
    if len(out_flat) != 1 or out_flat[0] != want_act:
        problems.append(
            f"output is {info['output_dims']} -> {out_flat}, contract {creature} wants [{want_act}] "
            f"(n_action={want_act})"
        )

    gc = info.get("graph_contract")
    gc_sha = info.get("graph_contract_sha256")
    gc_problems = []
    if info.get("graph_contract_error"):
        gc_problems.append(info["graph_contract_error"])
    if info.get("parity_probe_error"):
        gc_problems.append(info["parity_probe_error"])
    if gc is not None or gc_sha is not None:
        if not isinstance(gc, dict) or not gc_sha:
            gc_problems.append("ONNX metadata must provide both unite.graph_contract and unite.graph_contract_sha256")
        else:
            want_sha = L.fingerprint(gc)
            if gc_sha != want_sha:
                gc_problems.append(
                    f"ONNX unite.graph_contract_sha256 mismatch: metadata {str(gc_sha)[:16]}... != "
                    f"computed {want_sha[:16]}..."
                )
            if gc.get("creature") != creature:
                gc_problems.append(f"ONNX graph_contract creature {gc.get('creature')!r} != {creature!r}")
            if int(gc.get("contract_version", -1)) != int(c["contract_version"]):
                gc_problems.append(
                    f"ONNX graph_contract contract_version {gc.get('contract_version')} != {c['contract_version']}"
                )
            if gc.get("interface_sha256") != c["hashes"]["interface_sha256"]:
                gc_problems.append("ONNX graph_contract interface_sha256 disagrees with contract.json")
            if int(gc.get("n_obs", -1)) != want_obs or int(gc.get("n_action", -1)) != want_act:
                gc_problems.append(
                    f"ONNX graph_contract shape {gc.get('n_obs')}->{gc.get('n_action')} != {want_obs}->{want_act}"
                )
            if gc.get("obs_norm") not in ("none", "rms"):
                gc_problems.append(f"ONNX graph_contract obs_norm {gc.get('obs_norm')!r} must be 'none' or 'rms'")
            if gc.get("action_space") not in ("raw_action", "joint_targets"):
                gc_problems.append(
                    f"ONNX graph_contract action_space {gc.get('action_space')!r} must be 'raw_action' or 'joint_targets'"
                )
    problems.extend(gc_problems)

    declared_baked_norm = isinstance(gc, dict) and gc.get("obs_norm") == "rms" and not gc_problems
    baked = detect_baked_normalisation(info)
    if baked and not (allow_baked_norm or declared_baked_norm):
        ops = ", ".join(f"{op}->{outs[0]}" for op, _ins, outs in baked[:3])
        problems.append(
            f"R9: normalisation looks baked into the graph ({ops}). Move it to the runtime and declare "
            f"it in contract.observation.normalizer, declare it via UNITE self-contained graph_contract, "
            f"or pass --allow-baked-norm if this is deliberate."
        )
    if declared_baked_norm and not baked:
        problems.append("ONNX graph_contract declares obs_norm='rms' but no Sub/Mul normalisation chain was found on input")

    tp, block = training_status(policy, c, require_card)
    problems += tp
    info["training"] = block
    return problems, info, c


def training_status(policy, contract, require_card=False):
    """(problems, block). problems fail the guard; block goes into the sidecar (R39/R41/R50/R53).

    v4: where a brain may run is one field, `scope` ("portable", "posture" or "app"), plus two flags: `ready` (it passes
    the gate of its scope) and `robot_ready` (it may drive the real robot, within its scope; never for an app brain).
    `portable` is kept and is exactly `scope == "portable" and ready`."""
    card_path = T.card_path_for(policy)
    if not card_path.exists():
        msg = f"no training card {card_path.name} (R39); the policy cannot be portable"
        return ([msg] if require_card else []), {
            "training_card": None,
            "scope": "portable",
            "ready": False,
            "not_ready_reasons": [msg],
            "portable": False,
            "robot_ready": False,
            "not_robot_ready_reasons": [msg],
        }
    card, errors, notp, notr = T.check_card_file(card_path, contract=contract)
    env = T.load_envelope()
    posture = T.card_posture(card)
    block = {
        "training_card": card_path.name,
        "training_card_sha256": sha256_file(card_path),
        "envelope_version": env["envelope_version"],
        "envelope_sha256_16": T.envelope_sha256(env)[:16],
        "tier": card.get("tier"),
        "skill": card.get("skill", {}).get("name"),
    }
    app = card.get("app_scene")
    if posture != "standing":  # R50: ready on its posture only, never portable
        ready = not errors and not notp
        block.update(
            {
                "scope": "posture",
                "posture": posture,
                "skill_sha256_16": str((card.get("posture") or {}).get("skill_sha256"))[:16],
                "ready": ready,
                "not_ready_reasons": errors + notp,
                "portable": False,
                "robot_ready": ready and not notr,
                "not_robot_ready_reasons": errors + notp + notr,
            }
        )
    elif app:  # R53: an app brain is ready for its own app when its card has no errors; never robot-ready
        block.update(
            {
                "scope": "app",
                "app_scene": {k: app.get(k) for k in ("id", "app", "n_extra", "obs_names", "scene_sha256", "path")},
                "ready": not errors,
                "not_ready_reasons": errors,
                "eval_notes": notp,
                "portable": False,
                "robot_ready": False,
                "not_robot_ready_reasons": [
                    f"app brain ({app.get('app')}, scene {app.get('id')}): needs the app's objects "
                    f"and {app_extra(app)} extra inputs (R53)"
                ],
            }
        )
    else:
        ready = not errors and not notp
        block.update(
            {
                "scope": "portable",
                "ready": ready,
                "not_ready_reasons": errors + notp,
                "portable": ready,
                "robot_ready": ready and not notr,
                "not_robot_ready_reasons": errors + notr,
            }
        )
    return [f"training standard: {e}" for e in errors], block


def sidecar_for(policy, creature, info, contract, extra=None):
    """The sidecar R10 requires. Hashes come from the contract file itself, so they cannot drift."""
    sc = {
        "policy_name": policy.stem,
        "creature": creature,
        "n_obs": int(contract["observation"]["n_obs"]) + app_extra(info.get("app_scene")),
        "n_action": int(contract["action"]["n_action"]),
        "opset": info["opset"],
        "input": f"{info['input_name']}{info['input_dims']}",
        "output": f"{info['output_name']}{info['output_dims']}",
        "interface_sha256": contract["hashes"]["interface_sha256"],
        "interface_sha256_16": contract["hashes"]["interface_sha256_16"],
        "morphology_sha256": contract["hashes"]["morphology_sha256"],
        "physics_sha256": contract["hashes"]["physics_sha256"],
        "policy_sha256": sha256_file(policy),
        "mujoco": contract["physics"]["mujoco"],
        "contract_version": int(contract["contract_version"]),  # R46 major
        "unite_version": L.CONTRACT_VERSION_LABEL,  # R46 MAJOR.MINOR of the tools that exported it
        "contract_path": f"PoPunkouterSoftware/unite/creatures/{creature}/contract.json",
        "status": "conforming",
    }
    gc = info.get("graph_contract")
    if isinstance(gc, dict):
        gc_out = gc
        gc_sha = L.fingerprint(gc_out)
    else:
        gc_out = {
            "schema_version": 1,
            "creature": creature,
            "contract_version": int(contract["contract_version"]),
            "interface_sha256": contract["hashes"]["interface_sha256"],
            "n_obs": int(contract["observation"]["n_obs"]) + app_extra(info.get("app_scene")),
            "n_action": int(contract["action"]["n_action"]),
            "obs_norm": "none",
            "obs_clip": None,
            "action_clip": None,
            "action_space": "raw_action",
            "opset": int(info["opset"] or 17),
        }
        gc_sha = L.fingerprint(gc_out)
    sc["graph_contract"] = gc_out
    sc["graph_contract_sha256"] = gc_sha
    if isinstance(info.get("parity_probe"), dict):
        sc["parity_probe"] = info["parity_probe"]
    sc.update(
        info.get("training")
        or {
            "training_card": None,
            "scope": "portable",
            "ready": False,
            "not_ready_reasons": [],
            "portable": False,
            "robot_ready": False,
            "not_robot_ready_reasons": [],
        }
    )
    if extra:
        sc.update(extra)
    return sc


def verify_sidecar(
    policy,
    creature,
    contract,
    info,
    require_portable=False,
    require_robot_ready=False,
    require_posture=None,
    require_app=None,
):
    """What a runtime does at load time (R14, R41, R43, R50, R53). Returns a list of problems.

    The scope is checked before any flag (v4): a brain runs only where its `scope` says.
      require_portable   the brain is free-standing and ready (scope portable, ready).
      require_posture P  the runner holds the robot in posture P: only a ready brain of scope posture and posture P.
      require_app A      the runtime is app A: only that app's ready app brain, or a ready portable brain.
      require_robot_ready  the brain may drive the real robot. A posture brain needs --require-posture <its posture>
                         with it; an app brain never passes."""
    path = policy.with_suffix(SIDECAR_SUFFIX)
    if not path.exists():
        return [f"no sidecar beside {policy.name}; R10 requires one"]
    sc = json.loads(path.read_text(encoding="utf-8"))
    problems = []
    # R46: compatible only within one contract major.
    c_major = int(contract.get("contract_version", 0))
    b_major = int(sc.get("contract_version", 1))
    if c_major != L.CONTRACT_MAJOR:
        problems.append(
            f"contract is UNITE v{c_major} but these tools are {L.CONTRACT_VERSION_LABEL}; "
            f"R46: majors are not compatible"
        )
    if b_major != c_major:
        problems.append(f"brain is UNITE v{b_major} but the contract is v{c_major}; R46: majors are not compatible")
    for k in ("interface_sha256", "morphology_sha256", "physics_sha256", "policy_sha256"):
        if k not in sc:
            problems.append(f"sidecar is missing {k}")
    for k in ("interface_sha256", "morphology_sha256", "physics_sha256"):
        if k in sc and sc[k] != contract["hashes"][k]:
            problems.append(
                f"sidecar {k} = {sc[k][:16]}... but contract has {contract['hashes'][k][:16]}... — "
                f"the policy was trained against a different contract"
            )
    actual = sha256_file(policy)
    if sc.get("policy_sha256") != actual:
        problems.append(
            f"policy_sha256 mismatch: sidecar {str(sc.get('policy_sha256'))[:16]}..., "
            f"file is {actual[:16]}... — the onnx changed after the sidecar was written"
        )
    sc_app = sc.get("app_scene")
    want_obs = int(contract["observation"]["n_obs"]) + app_extra(sc_app)
    if int(sc.get("n_obs", -1)) != want_obs:
        problems.append(
            f"sidecar n_obs {sc.get('n_obs')} != contract {contract['observation']['n_obs']}"
            + (f" + {app_extra(sc_app)} app inputs" if sc_app else "")
        )
    if int(sc.get("n_action", -1)) != int(contract["action"]["n_action"]):
        problems.append(f"sidecar n_action {sc.get('n_action')} != contract {contract['action']['n_action']}")
    card = T.card_path_for(policy)
    if sc.get("training_card_sha256") and (not card.exists() or sha256_file(card) != sc["training_card_sha256"]):
        problems.append(f"{card.name} changed or is missing since the sidecar was written")

    # Self-contained ONNX graph contract hash & cross-check against ONNX metadata_props (additive, v4-compatible)
    sc_gc = sc.get("graph_contract")
    sc_gc_sha = sc.get("graph_contract_sha256")
    if sc_gc is not None or sc_gc_sha is not None:
        if not isinstance(sc_gc, dict) or not sc_gc_sha:
            problems.append("sidecar graph_contract and graph_contract_sha256 must both be present")
        else:
            computed_gc_sha = L.fingerprint(sc_gc)
            if sc_gc_sha != computed_gc_sha:
                problems.append(
                    f"sidecar graph_contract_sha256 mismatch: {str(sc_gc_sha)[:16]}... != "
                    f"computed {computed_gc_sha[:16]}..."
                )
            if sc_gc.get("creature") != creature:
                problems.append(f"sidecar graph_contract creature {sc_gc.get('creature')!r} != {creature!r}")
            if sc_gc.get("interface_sha256") != contract["hashes"]["interface_sha256"]:
                problems.append("sidecar graph_contract interface_sha256 disagrees with contract.json")
            if int(sc_gc.get("n_obs", -1)) != want_obs or int(sc_gc.get("n_action", -1)) != int(
                contract["action"]["n_action"]
            ):
                problems.append("sidecar graph_contract IO shape disagrees with contract.json")
            onnx_gc_sha = (info or {}).get("graph_contract_sha256")
            if onnx_gc_sha and onnx_gc_sha != sc_gc_sha:
                problems.append(
                    f"graph_contract_sha256 mismatch between sidecar ({str(sc_gc_sha)[:16]}...) "
                    f"and ONNX metadata ({str(onnx_gc_sha)[:16]}...)"
                )

    # the scope first, and the flags must agree with it (a hand-edited sidecar cannot widen where a brain runs)
    scope, ready = sc.get("scope"), sc.get("ready") is True
    if scope not in SCOPES:
        problems.append(f"sidecar scope is {scope!r}, must be one of {list(SCOPES)}")
        return problems
    if bool(sc.get("portable")) != (scope == "portable" and ready):
        problems.append(
            "sidecar says portable but its scope and ready flag do not (portable = scope portable and ready)"
        )
    if sc.get("robot_ready") and (not ready or scope == "app"):
        problems.append(f"sidecar says robot_ready for a {'not ready' if not ready else 'app'} brain")
    if scope == "posture" and sc.get("posture") not in (set(P.load()["postures"]) - {P.STANDING}):
        problems.append(f"posture brain names posture {sc.get('posture')!r}, not one of postures.json")
    if scope == "app" and not sc_app:
        problems.append("app brain has no app_scene block")
    if scope != "app" and sc_app:
        problems.append(f"scope {scope} must not carry an app_scene block")
    why_not = "; ".join(sc.get("not_ready_reasons") or ["no certification"])
    if card.exists():  # the card beside the sidecar says what the brain is: the scope cannot be edited past it
        try:
            cj = json.loads(card.read_text(encoding="utf-8"))
        except ValueError:
            cj = {}
        card_posture = T.card_posture(cj)
        card_scope = "posture" if card_posture != P.STANDING else "app" if cj.get("app_scene") else "portable"
        if scope != card_scope or (scope == "posture" and sc.get("posture") != card_posture):
            problems.append(
                f"sidecar scope {scope}{'/' + str(sc.get('posture')) if scope == 'posture' else ''} but "
                f"its training card is {card_scope}{'/' + card_posture if card_scope == 'posture' else ''}"
            )

    if require_app:  # R53: this app loads its own app brains (and portable ones); never another app's
        if scope == "app":
            if sc_app.get("app") != require_app:
                problems.append(f"app brain for {sc_app.get('app')}, not {require_app} (R53)")
            elif not ready:
                problems.append(f"not app-ready (R53): {why_not}")
            if require_robot_ready:
                problems.append("an app brain is never robot-ready (R53)")
            return problems
        require_portable = True  # a non-app brain in an app runtime must be portable as usual
    elif scope == "app":
        problems.append(
            f"app brain for {sc_app.get('app') if sc_app else '?'}: load it with --require-app "
            f"{sc_app.get('app') if sc_app else '<App>'} (R53)"
        )
        if require_robot_ready:
            problems.append("an app brain is never robot-ready (R53)")
        return problems
    if require_posture:
        if scope != "posture" or sc.get("posture") != require_posture:
            what = "the " + str(sc.get("posture")) + " posture" if scope == "posture" else "scope " + str(scope)
            problems.append(f"brain is for {what}, the runner holds the robot {require_posture} (R50)")
            return problems
        if not ready:
            problems.append(f"not ready on the {require_posture} posture (R50): {why_not}")
        if require_robot_ready and not sc.get("robot_ready"):
            why = "; ".join(sc.get("not_robot_ready_reasons") or ["no robot-tier evidence"])
            problems.append(f"not robot-ready on the {require_posture} posture (R43, R50): {why}")
        return problems
    if require_portable and not (scope == "portable" and ready and sc.get("portable")):
        if scope == "posture":
            problems.append(
                f"posture brain ({sc.get('posture')}): runs only on a robot held in that posture "
                f"(--require-posture {sc.get('posture')}, R50)"
            )
        else:
            problems.append(f"not portable (R41): {why_not}")
    if require_robot_ready:
        if scope == "posture":
            problems.append(
                f"posture brain ({sc.get('posture')}): ask with --require-posture {sc.get('posture')} "
                f"--require-robot-ready; a robot not held in that posture must not run it (R50)"
            )
        elif not sc.get("robot_ready"):
            why = "; ".join(sc.get("not_robot_ready_reasons") or ["no robot-tier evidence"])
            problems.append(f"not robot-ready (R43): {why}")
    return problems


def verify_parity(policy, creature, contract, info, tol=1e-5, checkpoint=None):
    """Assert max abs error < tol between PyTorch (when checkpoint given / probe reference) and onnxruntime CPU."""
    import numpy as np
    import onnxruntime as ort

    problems = []
    probe = None
    sidecar_path = policy.with_suffix(SIDECAR_SUFFIX)
    if sidecar_path.is_file():
        try:
            probe = json.loads(sidecar_path.read_text(encoding="utf-8")).get("parity_probe")
        except ValueError:
            probe = None
    if probe is None:
        probe = (info or {}).get("parity_probe")

    sess = ort.InferenceSession(str(policy), providers=["CPUExecutionProvider"])
    in_meta = sess.get_inputs()[0]
    in_name = in_meta.name
    out_name = sess.get_outputs()[0].name
    static_b1 = len(in_meta.shape) >= 2 and isinstance(in_meta.shape[0], int) and in_meta.shape[0] == 1

    def _run_ort(arr):
        if static_b1 and arr.shape[0] != 1:
            return np.concatenate([sess.run([out_name], {in_name: arr[i : i + 1]})[0] for i in range(arr.shape[0])], axis=0)
        return sess.run([out_name], {in_name: arr})[0]

    max_err = 0.0
    checked_any = False

    if isinstance(probe, dict) and probe.get("obs") and probe.get("actions"):
        obs = np.asarray(probe["obs"], dtype=np.float32)
        want = np.asarray(probe["actions"], dtype=np.float32)
        got = _run_ort(obs)
        err = float(np.max(np.abs(got - want)))
        max_err = max(max_err, err)
        checked_any = True
        if not np.isfinite(err) or err >= tol:
            problems.append(f"ORT vs parity_probe max_abs_err={err:.3e} >= {tol:.1e}")

    if checkpoint is not None:
        import torch
        import unite_train as U  # noqa: PLC0415

        ckpt_path = Path(checkpoint)
        if not ckpt_path.is_file():
            return [f"checkpoint not found: {ckpt_path}"], max_err
        ckpt = torch.load(str(ckpt_path), map_location="cpu", weights_only=False)
        gc = (info or {}).get("graph_contract") or {}
        gcfg = ckpt.get("graph_export_cfg") or {}
        obs_norm = str(gc.get("obs_norm") or gcfg.get("obs_norm") or "none")
        obs_clip = gc.get("obs_clip") if "obs_clip" in gc else gcfg.get("obs_clip")
        action_clip_in_graph = bool(gc.get("action_clip")) if gc else bool(gcfg.get("action_clip_in_graph", False))
        bake_action_scale = (
            gc.get("action_space") == "joint_targets" if gc else bool(gcfg.get("bake_action_scale", False))
        )
        res = ckpt.get("residual_base")
        n_obs = int(flat(info["input_dims"] or [0])[0])
        n_act = int(flat(info["output_dims"] or [0])[0])
        model = U._make_mlp(
            n_obs,
            n_act,
            residual_base_dim=(int(res["base_obs_dim"]) if res else None),
            residual_scale=(float(res["residual_scale"]) if res else 1.0),
            obs_norm=obs_norm,
            obs_clip=obs_clip,
        )
        model.load_state_dict(ckpt["model"])
        export_mod = U._build_export_module(
            model,
            contract,
            obs_norm_kind=obs_norm,
            obs_clip=obs_clip,
            action_clip_in_graph=action_clip_in_graph,
            bake_action_scale=bake_action_scale,
        )
        rng = np.random.default_rng(2026)
        x = (rng.standard_normal((64, n_obs)) * 0.5).astype(np.float32)
        with torch.no_grad():
            want_pt = export_mod(torch.from_numpy(x)).numpy()
        got_ort = _run_ort(x)
        pt_err = float(np.max(np.abs(got_ort - want_pt)))
        max_err = max(max_err, pt_err)
        checked_any = True
        if not np.isfinite(pt_err) or pt_err >= tol:
            problems.append(f"ORT vs PyTorch checkpoint max_abs_err={pt_err:.3e} >= {tol:.1e}")

    if not checked_any:
        problems.append("no parity_probe found in sidecar/ONNX metadata and no --checkpoint provided")
    return problems, max_err


# ---------------------------------------------------------------- selftest


def selftest():
    """Build a conforming 131/28 policy and a non-conforming one, then exercise the paths."""
    import numpy as np
    import onnx
    from onnx import TensorProto, helper, numpy_helper

    tmp = Path(tempfile.mkdtemp(prefix="unite-selftest-"))
    want_obs = L.N_ROLES * 3 + 3 + 3 + 3 + 2 + L.N_ROLES + 8
    want_act = L.N_ROLES

    def build(n_obs, n_act, name, baked_norm):
        nodes, inits = [], []
        x = "obs"
        if baked_norm:
            inits.append(numpy_helper.from_array(np.zeros(n_obs, np.float32), "bias"))
            inits.append(numpy_helper.from_array(np.ones(n_obs, np.float32), "scale"))
            nodes.append(helper.make_node("Sub", [x, "bias"], ["centred"]))
            nodes.append(helper.make_node("Mul", ["centred", "scale"], ["scaled"]))
            src = "scaled"
        else:
            src = x
        w = numpy_helper.from_array(np.zeros((n_obs, n_act), np.float32), "W")
        inits.append(w)
        nodes.append(helper.make_node("MatMul", [src, "W"], ["logits"]))
        nodes.append(helper.make_node("Tanh", ["logits"], ["action"]))
        graph = helper.make_graph(
            nodes,
            name,
            [helper.make_tensor_value_info(x, TensorProto.FLOAT, [1, n_obs])],
            [helper.make_tensor_value_info("action", TensorProto.FLOAT, [1, n_act])],
            inits,
        )
        model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", 17)], producer_name="unite-selftest")
        model.ir_version = 10
        p = tmp / f"{name}.onnx"
        onnx.save(model, str(p))
        return p

    good = build(want_obs, want_act, "good", False)
    baked = build(want_obs, want_act, "baked", True)
    wrong = build(125, 29, "wrong", False)

    ok = True

    problems, info, c = check(good, "unitree_r1_a5")
    print(f"good  ({info['input_dims']} -> {info['output_dims']}): {'PASS' if not problems else 'FAIL ' + problems[0]}")
    ok &= not problems

    problems, info, c = check(baked, "unitree_r1_a5")
    got = any("R9" in p for p in problems)
    print(
        f"baked ({info['input_dims']} -> {info['output_dims']}): "
        f"{'correctly flagged R9' if got else 'MISSED the baked normalisation'}"
    )
    ok &= got

    problems, info, c = check(wrong, "unitree_r1_a5")
    got = any("n_obs" in p for p in problems) and any("n_action" in p for p in problems)
    print(
        f"wrong ({info['input_dims']} -> {info['output_dims']}): "
        f"{'correctly flagged shape' if got else 'MISSED the shape mismatch'}"
    )
    ok &= got

    # sidecar round-trip
    problems, info, c = check(good, "unitree_r1_a5")
    sc = sidecar_for(good, "unitree_r1_a5", info, c)
    good.with_suffix(".json").write_text(json.dumps(sc, indent=2) + "\n", encoding="utf-8")
    vp = verify_sidecar(good, "unitree_r1_a5", c, info)
    print(f"sidecar round-trip: {'PASS' if not vp else 'FAIL ' + vp[0]}")
    ok &= not vp

    sc["interface_sha256"] = "0" * 64
    good.with_suffix(".json").write_text(json.dumps(sc, indent=2) + "\n", encoding="utf-8")
    vp = verify_sidecar(good, "unitree_r1_a5", c, info)
    print(f"corrupt sidecar:    {'correctly refused' if vp else 'MISSED the corrupt hash'}")
    ok &= bool(vp)

    # training standard: no card -> loads, but is refused where portability is required
    good.with_name(good.stem + T.CARD_SUFFIX).unlink(missing_ok=True)
    problems, info, c = check(good, "unitree_r1_a5")
    sc = sidecar_for(good, "unitree_r1_a5", info, c)
    good.with_suffix(".json").write_text(json.dumps(sc, indent=2) + "\n", encoding="utf-8")
    vp = verify_sidecar(good, "unitree_r1_a5", c, info, require_portable=True)
    print(f"no card, portable required: {'correctly refused' if vp else 'MISSED'}")
    ok &= bool(vp)
    problems, _i, _c = check(good, "unitree_r1_a5", require_card=True)
    print(f"no card, card required:     {'correctly flagged' if problems else 'MISSED'}")
    ok &= bool(problems)

    # a valid release card -> portable
    env = T.load_envelope()
    card = T.example_card(env, c)
    T.card_path_for(good).write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")
    T.write_example_log(tmp, env, card["reward"]["terms"])
    problems, info2, _c = check(good, "unitree_r1_a5", require_card=True)
    sc = sidecar_for(good, "unitree_r1_a5", info2, c)
    good.with_suffix(".json").write_text(json.dumps(sc, indent=2) + "\n", encoding="utf-8")
    vp = verify_sidecar(good, "unitree_r1_a5", c, info2, require_portable=True)
    passed = not problems and not vp and sc["portable"]
    print(f"release card -> portable:   {'PASS' if passed else 'FAIL ' + str((problems or vp)[:1])}")
    ok &= passed

    # portable is not robot-ready: a release card is refused for the robot, a robot card is accepted
    vp = verify_sidecar(good, "unitree_r1_a5", c, info2, require_robot_ready=True)
    print(f"release card, robot asked:  {'correctly refused' if vp else 'MISSED'}")
    ok &= bool(vp)
    rcard = T.example_card(env, c, tier="robot")
    T.card_path_for(good).write_text(json.dumps(rcard, indent=2) + "\n", encoding="utf-8")
    problems, info3, _c = check(good, "unitree_r1_a5", require_card=True)
    sc = sidecar_for(good, "unitree_r1_a5", info3, c)
    good.with_suffix(".json").write_text(json.dumps(sc, indent=2) + "\n", encoding="utf-8")
    vp = verify_sidecar(good, "unitree_r1_a5", c, info3, require_portable=True, require_robot_ready=True)
    passed = not problems and not vp and sc["robot_ready"]
    print(f"robot card -> robot-ready:  {'PASS' if passed else 'FAIL ' + str((problems or vp)[:1])}")
    ok &= passed

    # a posture card (R50): ready on its posture only, refused as a free-standing brain
    pcard = T.example_posture_card(env, c, "air_step")
    T.card_path_for(good).write_text(json.dumps(pcard, indent=2) + "\n", encoding="utf-8")
    T.write_example_log(tmp, env, pcard["reward"]["terms"])
    problems, info4, _c = check(good, "unitree_r1_a5", require_card=True)
    sc = sidecar_for(good, "unitree_r1_a5", info4, c)
    good.with_suffix(".json").write_text(json.dumps(sc, indent=2) + "\n", encoding="utf-8")
    refused = bool(verify_sidecar(good, "unitree_r1_a5", c, info4, require_portable=True))
    on_gantry = verify_sidecar(good, "unitree_r1_a5", c, info4, require_posture="gantry")
    supine = bool(verify_sidecar(good, "unitree_r1_a5", c, info4, require_posture="supine"))
    passed = (
        not problems
        and refused
        and not on_gantry
        and supine
        and sc["scope"] == "posture"
        and sc["ready"]
        and not sc["portable"]
        and not sc["robot_ready"]
        and sc["posture"] == "gantry"
        and sc["skill_sha256_16"] == pcard["posture"]["skill_sha256"][:16]
        and "postures_sha256_16" not in sc
    )
    print(f"posture card -> gantry only: {'PASS' if passed else 'FAIL ' + str((problems or on_gantry)[:1])}")
    ok &= passed
    # a robot-tier posture card: robot_ready, but only with --require-posture <its posture>
    prcard = T.example_posture_card(env, c, "air_step", tier="robot")
    T.card_path_for(good).write_text(json.dumps(prcard, indent=2) + "\n", encoding="utf-8")
    problems, info5, _c = check(good, "unitree_r1_a5", require_card=True)
    sc = sidecar_for(good, "unitree_r1_a5", info5, c)
    good.with_suffix(".json").write_text(json.dumps(sc, indent=2) + "\n", encoding="utf-8")
    bare = bool(verify_sidecar(good, "unitree_r1_a5", c, info5, require_robot_ready=True))
    both = verify_sidecar(good, "unitree_r1_a5", c, info5, require_posture="gantry", require_robot_ready=True)
    other = bool(verify_sidecar(good, "unitree_r1_a5", c, info5, require_posture="supine", require_robot_ready=True))
    passed = not problems and sc["robot_ready"] and bare and not both and other
    print(f"posture robot card:          {'PASS' if passed else 'FAIL ' + str((problems or both)[:1])}")
    ok &= passed
    # a hand-edited sidecar cannot widen where a brain runs: a posture brain relabelled portable is refused
    forged = dict(sc, scope="portable", portable=True)
    good.with_suffix(".json").write_text(json.dumps(forged, indent=2) + "\n", encoding="utf-8")
    passed = bool(verify_sidecar(good, "unitree_r1_a5", c, info5, require_portable=True))
    print(f"posture sidecar forged:      {'correctly refused' if passed else 'MISSED'}")
    ok &= passed
    # an app brain: ready for its app only, never robot-ready
    acard = T.example_card(env, c)
    acard["app_scene"] = {"id": "demo", "app": "PoDemoUnreal", "n_extra": 17, "obs_names": [], "scene_sha256": "0" * 64}
    T.card_path_for(good).write_text(json.dumps(acard, indent=2) + "\n", encoding="utf-8")
    T.write_example_log(tmp, env, acard["reward"]["terms"])
    problems, info6, _c = check(good, "unitree_r1_a5", require_card=True)
    sc = sidecar_for(good, "unitree_r1_a5", info6, c)
    good.with_suffix(".json").write_text(json.dumps(sc, indent=2) + "\n", encoding="utf-8")
    own = not verify_sidecar(good, "unitree_r1_a5", c, info6, require_app="PoDemoUnreal")
    other_app = bool(verify_sidecar(good, "unitree_r1_a5", c, info6, require_app="PoOtherUnreal"))
    as_portable = bool(verify_sidecar(good, "unitree_r1_a5", c, info6, require_portable=True))
    robot = bool(verify_sidecar(good, "unitree_r1_a5", c, info6, require_app="PoDemoUnreal", require_robot_ready=True))
    robot2 = bool(verify_sidecar(good, "unitree_r1_a5", c, info6, require_robot_ready=True))
    passed = (
        sc["scope"] == "app"
        and sc["ready"]
        and not sc["portable"]
        and not sc["robot_ready"]
        and own
        and other_app
        and as_portable
        and robot
        and robot2
        and "app_ready" not in sc
    )
    print(f"app card -> own app only:    {'PASS' if passed else 'FAIL'}")
    ok &= passed
    T.card_path_for(good).write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")
    T.write_example_log(tmp, env, card["reward"]["terms"])

    # a card that breaks the standard fails the guard
    card["randomisation"]["floor_friction"] = [0.8, 1.0]
    T.card_path_for(good).write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")
    problems, _i, _c = check(good, "unitree_r1_a5")
    print(f"card breaks standard:       {'correctly flagged' if problems else 'MISSED'}")
    ok &= bool(problems)

    # self-contained baked norm with declared graph_contract + hash + parity probe passes R9 and parity check
    sc_model_path = build(want_obs, want_act, "self_contained", True)
    sc_onnx = onnx.load(str(sc_model_path))
    gc_decl = {
        "schema_version": 1,
        "creature": "unitree_r1_a5",
        "contract_version": int(c["contract_version"]),
        "interface_sha256": c["hashes"]["interface_sha256"],
        "n_obs": want_obs,
        "n_action": want_act,
        "obs_norm": "rms",
        "obs_clip": None,
        "action_clip": None,
        "action_space": "raw_action",
        "opset": 17,
    }
    gc_sha = L.fingerprint(gc_decl)
    probe_obs = np.zeros((2, want_obs), dtype=np.float32)
    probe_act = np.zeros((2, want_act), dtype=np.float32)
    for k, v in (
        ("unite.graph_contract", L.canonical(gc_decl)),
        ("unite.graph_contract_sha256", gc_sha),
        (
            "unite.parity_probe",
            json.dumps({"seed": 0, "tol": 1e-5, "n_samples": 2, "obs": probe_obs.tolist(), "actions": probe_act.tolist()}),
        ),
    ):
        e = sc_onnx.metadata_props.add()
        e.key, e.value = k, v
    onnx.save(sc_onnx, str(sc_model_path))
    problems, sc_info, _c = check(sc_model_path, "unitree_r1_a5")
    sc_side = sidecar_for(sc_model_path, "unitree_r1_a5", sc_info, c)
    sc_model_path.with_suffix(".json").write_text(json.dumps(sc_side, indent=2) + "\n", encoding="utf-8")
    vp_ok = not verify_sidecar(sc_model_path, "unitree_r1_a5", c, sc_info)
    passed = not problems and vp_ok and sc_side["graph_contract_sha256"] == gc_sha
    print(f"declared baked norm + hash: {'PASS' if passed else 'FAIL ' + str(problems[:1])}")
    ok &= passed

    sc_bad = dict(sc_side, graph_contract_sha256="f" * 64)
    sc_model_path.with_suffix(".json").write_text(json.dumps(sc_bad, indent=2) + "\n", encoding="utf-8")
    tampered = bool(verify_sidecar(sc_model_path, "unitree_r1_a5", c, sc_info))
    print(f"tampered graph_contract:    {'correctly refused' if tampered else 'MISSED'}")
    ok &= tampered
    sc_model_path.with_suffix(".json").write_text(json.dumps(sc_side, indent=2) + "\n", encoding="utf-8")
    try:
        p_probs, p_err = verify_parity(sc_model_path, "unitree_r1_a5", c, sc_info, tol=1e-5)
        p_ok = not p_probs and p_err < 1e-5
        print(f"ORT parity probe (<1e-5):   {'PASS' if p_ok else 'FAIL ' + str(p_probs[:1])} (err={p_err:.2e})")
        ok &= p_ok
    except ImportError:
        print("ORT parity probe:           SKIP (onnxruntime not installed in this env)")

    print("SELFTEST", "OK" if ok else "FAILED", f"({tmp})")
    return 0 if ok else 1


# ---------------------------------------------------------------- cli


def main():
    ap = argparse.ArgumentParser(description="Write/verify a policy sidecar against a UNITE contract.")
    ap.add_argument("policy", nargs="?", help="path to the .onnx")
    ap.add_argument("--creature", help="creature id, e.g. unitree_r1_a5")
    ap.add_argument("--check", action="store_true", help="export guard: exit 1 on any mismatch")
    ap.add_argument("--write", action="store_true", help="write/refresh the sidecar after a passing check")
    ap.add_argument("--verify-sidecar", action="store_true", help="re-verify an existing sidecar")
    ap.add_argument("--allow-baked-norm", action="store_true", help="accept normalisation inside the graph")
    ap.add_argument("--require-card", action="store_true", help="R39: a missing training card is fatal")
    ap.add_argument(
        "--require-portable",
        action="store_true",
        help="R41 (with --verify-sidecar): refuse a policy whose sidecar is not portable",
    )
    ap.add_argument(
        "--require-robot-ready",
        action="store_true",
        help="R43 (with --verify-sidecar): refuse unless the card is tier robot with sim-to-real evidence",
    )
    ap.add_argument(
        "--require-posture",
        choices=["gantry", "supine"],
        help="R50 (with --verify-sidecar): the runner holds the robot in this posture; load only a "
        "ready posture brain of that posture",
    )
    ap.add_argument(
        "--require-app",
        metavar="APP",
        help="R53 (with --verify-sidecar): the runtime is this app (e.g. PoBasketballUnreal); accept its "
        "ready app brains, and portable brains as --require-portable does",
    )
    ap.add_argument(
        "--verify-parity",
        action="store_true",
        help="run onnxruntime CPU against parity_probe (and optional --checkpoint) and assert max abs error < --parity-tol",
    )
    ap.add_argument(
        "--parity-tol",
        type=float,
        default=1e-5,
        help="maximum allowed absolute error for --verify-parity (default 1e-5)",
    )
    ap.add_argument(
        "--checkpoint",
        type=Path,
        default=None,
        help="optional PyTorch .pt checkpoint for direct PyTorch vs onnxruntime comparison under --verify-parity",
    )
    ap.add_argument("--selftest", action="store_true", help="test the tool itself and exit")
    a = ap.parse_args()

    if a.selftest:
        return selftest()
    if not a.policy or not a.creature:
        ap.error("--policy and --creature are required (or use --selftest)")

    policy = Path(a.policy)
    if not policy.exists():
        print(f"ERROR: {policy} not found", file=sys.stderr)
        return 2

    problems, info, contract = check(policy, a.creature, a.allow_baked_norm, a.require_card)

    print(
        f"{policy.name}: {info['input_dims']} -> {info['output_dims']}  opset {info['opset']}  {info['n_nodes']} nodes"
    )
    if info.get("app_scene"):
        print(
            f"app brain (R53): scene {info['app_scene'].get('id')} for {info['app_scene'].get('app')}, "
            f"+{app_extra(info['app_scene'])} inputs"
        )
    print(
        f"contract {a.creature}: n_obs {contract['observation']['n_obs']}, "
        f"n_action {contract['action']['n_action']}, interface "
        f"{contract['hashes']['interface_sha256_16']}"
    )

    if problems:
        print("\nDOES NOT CONFORM")
        for p in problems:
            print(f"  - {p}")
        if a.check:
            print("\nexport guard: aborting (exit 1)")
            return 1

    if a.verify_sidecar:
        vp = verify_sidecar(
            policy,
            a.creature,
            contract,
            info,
            a.require_portable,
            a.require_robot_ready,
            a.require_posture,
            a.require_app,
        )
        if vp:
            print("\nSIDECAR REFUSED")
            for p in vp:
                print(f"  - {p}")
            return 1
        print("\nsidecar OK")

    if a.write:
        if problems:
            print("\nnot writing a sidecar for a non-conforming policy")
            return 1
        sc = sidecar_for(policy, a.creature, info, contract)
        out = policy.with_suffix(SIDECAR_SUFFIX)
        out.write_text(json.dumps(sc, indent=2) + "\n", encoding="utf-8")
        print(
            f"\nwrote {out.name}  policy_sha256 {sc['policy_sha256'][:16]}...  scope={sc['scope']} "
            f"ready={sc['ready']} portable={sc['portable']} robot_ready={sc['robot_ready']}"
            + (f"  posture={sc['posture']}" if "posture" in sc else "")
        )
        for why in sc.get("not_ready_reasons") or []:
            print(f"  not ready: {why}")

    if a.verify_parity:
        pp, max_err = verify_parity(policy, a.creature, contract, info, tol=float(a.parity_tol), checkpoint=a.checkpoint)
        if pp:
            print("\nPARITY FAILED")
            for p in pp:
                print(f"  - {p}")
            return 1
        print(f"\nparity OK (max_abs_err={max_err:.3e} < {float(a.parity_tol):.1e})")

    if not problems and not a.verify_sidecar and not a.write and not a.verify_parity:
        print("\nCONFORMS")
    return 0 if not problems else 1


if __name__ == "__main__":
    sys.exit(main())
