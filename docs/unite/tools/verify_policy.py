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

Training standard (R35-R43): a `<policy>.training.json` card beside the onnx is validated by
`check_training.py`. A card that breaks the standard fails the guard. `--require-card` makes a missing card
fatal (every new app passes it). The sidecar records `portable`; a runtime loading a brain from another app
passes `--require-portable` and refuses anything that is not (R41). Before anything goes to a physical
robot, `--require-robot-ready` refuses unless the card is tier `robot` with calibration, sim_real_diff,
deploy-gate and staged bring-up evidence (R43); the owner app's deploy gate still runs on top.

Postures (UNITE v3.2, R50): a brain trained in a safe posture (gantry, supine) is never `portable` (that means a
free-standing real-Earth brain, and every existing loader that asks for it refuses a posture brain). Its sidecar says
`posture`, `posture_portable` and `posture_robot_ready`; a runner that holds the robot in that posture loads it with
`--require-posture <name>` (with `--require-robot-ready` it then asks for `posture_robot_ready`).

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

SIDECAR_SUFFIX = ".json"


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

    return {
        "input_name": ins[0].name,
        "input_dims": in_dims,
        "output_name": outs[0].name,
        "output_dims": out_dims,
        "opset": opset,
        "nodes": [(n.op_type, list(n.input), list(n.output)) for n in g.node],
        "initializer_names": init,
        "n_nodes": len(g.node),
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
        raise SystemExit(f"no contract for {creature!r} at {p}\nknown creatures: {known}\n"
                         f"R28: stop and report the gap; do not invent a contract.")
    return json.loads(p.read_text(encoding="utf-8"))


def app_scene_of_card(policy):
    """The card's app_scene block (UNITE v3.3, R53) or None. An app brain's input is the contract's observation plus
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

    baked = detect_baked_normalisation(info)
    if baked and not allow_baked_norm:
        ops = ", ".join(f"{op}->{outs[0]}" for op, _ins, outs in baked[:3])
        problems.append(
            f"R9: normalisation looks baked into the graph ({ops}). Move it to the runtime and declare "
            f"it in contract.observation.normalizer, or pass --allow-baked-norm if this is deliberate."
        )

    tp, block = training_status(policy, c, require_card)
    problems += tp
    info["training"] = block
    return problems, info, c


def training_status(policy, contract, require_card=False):
    """(problems, block). problems fail the guard; block goes into the sidecar (R39/R41)."""
    card_path = T.card_path_for(policy)
    if not card_path.exists():
        msg = f"no training card {card_path.name} (R39); the policy cannot be portable"
        return ([msg] if require_card else []), {"training_card": None, "portable": False,
                                                 "not_portable_reasons": [msg], "robot_ready": False,
                                                 "not_robot_ready_reasons": [msg]}
    card, errors, notp, notr = T.check_card_file(card_path, contract=contract)
    env = T.load_envelope()
    posture = T.card_posture(card)
    if posture != "standing":  # R50: posture-portable at most, never portable / robot_ready
        block = {
            "training_card": card_path.name,
            "training_card_sha256": sha256_file(card_path),
            "envelope_version": env["envelope_version"],
            "envelope_sha256_16": T.envelope_sha256(env)[:16],
            "tier": card.get("tier"),
            "skill": card.get("skill", {}).get("name"),
            "posture": posture,
            "postures_sha256_16": str((card.get("posture") or {}).get("postures_sha256"))[:16],
            "portable": False,
            "not_portable_reasons": [f"posture brain ({posture}): runs only on a robot held in that posture "
                                     f"(--require-posture {posture}, R50)"] + errors + notp,
            "posture_portable": not errors and not notp,
            "posture_not_portable_reasons": errors + notp,
            "robot_ready": False,
            "not_robot_ready_reasons": [f"posture brain ({posture}): see posture_robot_ready"] + errors + notr,
            "posture_robot_ready": not errors and not notp and not notr,
        }
        return [f"training standard: {e}" for e in errors], block
    app = card.get("app_scene")
    if app:  # R53: an app brain is never portable; it is app_ready for its own app when its card has no errors
        block = {
            "training_card": card_path.name,
            "training_card_sha256": sha256_file(card_path),
            "envelope_version": env["envelope_version"],
            "envelope_sha256_16": T.envelope_sha256(env)[:16],
            "tier": card.get("tier"),
            "skill": card.get("skill", {}).get("name"),
            "app_scene": {k: app.get(k) for k in ("id", "app", "n_extra", "obs_names", "scene_sha256", "path")},
            "portable": False,
            "not_portable_reasons": [f"app brain ({app.get('app')}, scene {app.get('id')}): needs the app's objects "
                                     f"and {app_extra(app)} extra inputs (R53)"] + errors + notp,
            "app_ready": not errors,
            "app_eval_notes": notp,
            "robot_ready": False,
            "not_robot_ready_reasons": ["app brain (R53)"] + errors + notr,
        }
        return [f"training standard: {e}" for e in errors], block
    block = {
        "training_card": card_path.name,
        "training_card_sha256": sha256_file(card_path),
        "envelope_version": env["envelope_version"],
        "envelope_sha256_16": T.envelope_sha256(env)[:16],
        "tier": card.get("tier"),
        "skill": card.get("skill", {}).get("name"),
        "portable": not errors and not notp,
        "not_portable_reasons": errors + notp,
        "robot_ready": not errors and not notp and not notr,
        "not_robot_ready_reasons": errors + notr,
    }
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
        "contract_version": int(contract.get("contract_version", 1)),  # R46 major
        "unite_version": L.CONTRACT_VERSION_LABEL,  # R46 MAJOR.MINOR of the tools that exported it
        "contract_path": f"PoPunkouterSoftware/docs/unite/creatures/{creature}/contract.json",
        "status": "conforming",
    }
    sc.update(info.get("training") or {"training_card": None, "portable": False, "robot_ready": False})
    if extra:
        sc.update(extra)
    return sc


def verify_sidecar(policy, creature, contract, info, require_portable=False, require_robot_ready=False,
                   require_posture=None, require_app=None):
    """What a runtime does at load time (R14, R41, R50). Returns a list of problems. require_posture: the runner holds
    the robot in this posture (gantry, supine) and loads only a posture-portable brain of that posture."""
    path = policy.with_suffix(SIDECAR_SUFFIX)
    if not path.exists():
        return [f"no sidecar beside {policy.name}; R10 requires one"]
    sc = json.loads(path.read_text(encoding="utf-8"))
    problems = []
    # R46: compatible only within one contract major. Sidecars written before R46 carry no version; they are v1.
    c_major = int(contract.get("contract_version", 1))
    b_major = int(sc.get("contract_version", 1))
    if c_major != L.CONTRACT_MAJOR:
        problems.append(f"contract is UNITE v{c_major} but these tools are {L.CONTRACT_VERSION_LABEL}; "
                        f"R46: majors are not compatible")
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
        problems.append(f"policy_sha256 mismatch: sidecar {str(sc.get('policy_sha256'))[:16]}..., "
                        f"file is {actual[:16]}... — the onnx changed after the sidecar was written")
    sc_app = sc.get("app_scene")
    want_obs = int(contract["observation"]["n_obs"]) + app_extra(sc_app)
    if int(sc.get("n_obs", -1)) != want_obs:
        problems.append(f"sidecar n_obs {sc.get('n_obs')} != contract {contract['observation']['n_obs']}"
                        + (f" + {app_extra(sc_app)} app inputs" if sc_app else ""))
    if int(sc.get("n_action", -1)) != int(contract["action"]["n_action"]):
        problems.append(f"sidecar n_action {sc.get('n_action')} != contract {contract['action']['n_action']}")
    card = T.card_path_for(policy)
    if sc.get("training_card_sha256") and (not card.exists() or sha256_file(card) != sc["training_card_sha256"]):
        problems.append(f"{card.name} changed or is missing since the sidecar was written")
    if require_app:  # R53: this app loads its own app brains (and portable ones); never another app's
        if sc_app:
            if sc_app.get("app") != require_app:
                problems.append(f"app brain for {sc_app.get('app')}, not {require_app} (R53)")
            elif not sc.get("app_ready"):
                why = "; ".join(sc.get("not_portable_reasons") or ["no app certification"])
                problems.append(f"not app-ready (R53): {why}")
            return problems
        require_portable = True  # a non-app brain in an app runtime must be portable as usual
    elif sc_app and not require_portable:
        problems.append(f"app brain for {sc_app.get('app')}: load it with --require-app {sc_app.get('app')} (R53)")
    if require_portable and not sc.get("portable"):
        why = "; ".join(sc.get("not_portable_reasons") or ["sidecar predates the training standard"])
        problems.append(f"not portable (R41): {why}")
    if require_posture:
        if sc.get("posture", "standing") != require_posture:
            problems.append(f"brain is for the {sc.get('posture', 'standing')} posture, the runner holds the robot "
                            f"{require_posture} (R50)")
        elif not sc.get("posture_portable"):
            why = "; ".join(sc.get("posture_not_portable_reasons") or ["no posture certification"])
            problems.append(f"not posture-portable (R50): {why}")
        if require_robot_ready and not sc.get("posture_robot_ready"):
            why = "; ".join(sc.get("not_robot_ready_reasons") or ["sidecar predates the robot tier"])
            problems.append(f"not robot-ready on the {require_posture} posture (R43, R50): {why}")
        return problems
    if require_robot_ready and not sc.get("robot_ready"):
        why = "; ".join(sc.get("not_robot_ready_reasons") or ["sidecar predates the robot tier"])
        problems.append(f"not robot-ready (R43): {why}")
    return problems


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
            nodes, name,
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
    print(f"good  ({info['input_dims']} -> {info['output_dims']}): "
          f"{'PASS' if not problems else 'FAIL ' + problems[0]}")
    ok &= not problems

    problems, info, c = check(baked, "unitree_r1_a5")
    got = any("R9" in p for p in problems)
    print(f"baked ({info['input_dims']} -> {info['output_dims']}): "
          f"{'correctly flagged R9' if got else 'MISSED the baked normalisation'}")
    ok &= got

    problems, info, c = check(wrong, "unitree_r1_a5")
    got = any("n_obs" in p for p in problems) and any("n_action" in p for p in problems)
    print(f"wrong ({info['input_dims']} -> {info['output_dims']}): "
          f"{'correctly flagged shape' if got else 'MISSED the shape mismatch'}")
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

    # a posture card (R50): posture-portable on its posture only, refused as a free-standing brain
    pcard = T.example_posture_card(env, c, "air_step")
    T.card_path_for(good).write_text(json.dumps(pcard, indent=2) + "\n", encoding="utf-8")
    T.write_example_log(tmp, env, pcard["reward"]["terms"])
    problems, info4, _c = check(good, "unitree_r1_a5", require_card=True)
    sc = sidecar_for(good, "unitree_r1_a5", info4, c)
    good.with_suffix(".json").write_text(json.dumps(sc, indent=2) + "\n", encoding="utf-8")
    refused = bool(verify_sidecar(good, "unitree_r1_a5", c, info4, require_portable=True))
    on_gantry = verify_sidecar(good, "unitree_r1_a5", c, info4, require_posture="gantry")
    supine = bool(verify_sidecar(good, "unitree_r1_a5", c, info4, require_posture="supine"))
    passed = (not problems and refused and not on_gantry and supine and sc["posture_portable"]
              and not sc["portable"] and not sc["robot_ready"])
    print(f"posture card -> gantry only: {'PASS' if passed else 'FAIL ' + str((problems or on_gantry)[:1])}")
    ok &= passed
    T.card_path_for(good).write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")
    T.write_example_log(tmp, env, card["reward"]["terms"])

    # a card that breaks the standard fails the guard
    card["randomisation"]["floor_friction"] = [0.8, 1.0]
    T.card_path_for(good).write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")
    problems, _i, _c = check(good, "unitree_r1_a5")
    print(f"card breaks standard:       {'correctly flagged' if problems else 'MISSED'}")
    ok &= bool(problems)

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
    ap.add_argument("--require-portable", action="store_true",
                    help="R41 (with --verify-sidecar): refuse a policy whose sidecar is not portable")
    ap.add_argument("--require-robot-ready", action="store_true",
                    help="R43 (with --verify-sidecar): refuse unless the card is tier robot with sim-to-real evidence")
    ap.add_argument("--require-posture", choices=["gantry", "supine"],
                    help="R50 (with --verify-sidecar): the runner holds the robot in this posture; load only a "
                         "posture-portable brain of that posture")
    ap.add_argument("--require-app", metavar="APP",
                    help="R53 (with --verify-sidecar): the runtime is this app (e.g. PoBasketballUnreal); accept its "
                         "app-ready app brains, and portable brains as --require-portable does")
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

    print(f"{policy.name}: {info['input_dims']} -> {info['output_dims']}  opset {info['opset']}  "
          f"{info['n_nodes']} nodes")
    if info.get("app_scene"):
        print(f"app brain (R53): scene {info['app_scene'].get('id')} for {info['app_scene'].get('app')}, "
              f"+{app_extra(info['app_scene'])} inputs")
    print(f"contract {a.creature}: n_obs {contract['observation']['n_obs']}, "
          f"n_action {contract['action']['n_action']}, interface "
          f"{contract['hashes']['interface_sha256_16']}")

    if problems:
        print("\nDOES NOT CONFORM")
        for p in problems:
            print(f"  - {p}")
        if a.check:
            print("\nexport guard: aborting (exit 1)")
            return 1

    if a.verify_sidecar:
        vp = verify_sidecar(policy, a.creature, contract, info, a.require_portable, a.require_robot_ready,
                            a.require_posture, a.require_app)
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
        print(f"\nwrote {out.name}  policy_sha256 {sc['policy_sha256'][:16]}...  portable={sc['portable']}"
              + (f"  posture={sc['posture']} posture_portable={sc['posture_portable']}" if "posture" in sc else ""))
        whys = sc.get("posture_not_portable_reasons") if "posture" in sc else sc.get("not_portable_reasons")
        for why in whys or []:
            print(f"  not {'posture-' if 'posture' in sc else ''}portable: {why}")

    if not problems and not a.verify_sidecar and not a.write:
        print("\nCONFORMS")
    return 0 if not problems else 1


if __name__ == "__main__":
    sys.exit(main())
