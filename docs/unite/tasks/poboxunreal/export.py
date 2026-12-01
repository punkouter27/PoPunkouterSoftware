"""Export a trained run: ONNX + parity + eval + training card + train_log.csv + the UNITE export guard (R10-R12, R39).

    uv run --no-project --python 3.12 --with mujoco==4.0.0 --with numpy --with torch --with onnx --with onnxruntime \
        python export.py --run footwork_r1 [--episodes 20]

Writes <PoBoxUnreal>/data/models/footwork_r1_<tier>/footwork_r1_<tier>{.onnx, .json (sidecar), .training.json (card),
train_log.csv}, then ALWAYS runs

    verify_policy.py <onnx> --creature unitree_r1_a5 --check --write --require-card

and exits nonzero if it fails. The card is written here, by the trainer's code, from the run's own run.json and the
env's own ranges: never by hand (R39). Tier: "dev" at >= 1e6 env steps, else "smoke" (envelope trainer.tiers).
"""

from __future__ import annotations

import argparse
import hashlib
import json
import shutil
import subprocess
import sys
from pathlib import Path

import numpy as np
import torch

sys.path.insert(0, str(Path(__file__).resolve().parent))
import contract  # noqa: E402
import env as E  # noqa: E402
import eval as EV  # noqa: E402
from ppo import RUNS, Actor  # noqa: E402

# the brain lands in the app it is for (PoBoxUnreal/data/models + agents/registry.json), where its runtime reads it
MODELS = contract.ROOT / "data" / "models"
REGISTRY = contract.ROOT / "agents" / "registry.json"
OPSET = 17
PARITY_TOL = 1e-5


def unite_tool(name: str) -> Path:
    return contract.unite_dir() / "tools" / name


def tier_for(env_steps: int, envl: dict) -> str:
    tiers = envl["trainer"]["tiers"]
    return "dev" if env_steps >= tiers["dev"]["min_env_steps"] else "smoke"


def sha256_file(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest()


class Mean(torch.nn.Module):
    """The deterministic mean only: the exported graph is the actor's Linear/ELU stack, nothing else (R9)."""

    def __init__(self, actor: Actor):
        super().__init__()
        self.net = actor.net

    def forward(self, obs):
        return self.net(obs)


def export_onnx(run_dir: Path, out: Path, iface) -> float:
    ck = torch.load(run_dir / "policy.pt", map_location="cpu")
    actor = Actor(iface.n_obs, iface.n_action, hidden=ck["hidden"])
    actor.load_state_dict(ck["actor"])
    model = Mean(actor).eval()
    dummy = torch.zeros(1, iface.n_obs)
    torch.onnx.export(
        model, dummy, str(out), input_names=["obs"], output_names=["action"], opset_version=OPSET, dynamo=False
    )
    import onnxruntime as ort

    sess = ort.InferenceSession(str(out), providers=["CPUExecutionProvider"])
    rng = np.random.default_rng(0)
    worst = 0.0
    for _ in range(256):
        x = rng.normal(0, 1, (1, iface.n_obs)).astype(np.float32)
        with torch.no_grad():
            want = model(torch.as_tensor(x)).numpy()
        got = sess.run(None, {"obs": x})[0]
        worst = max(worst, float(np.max(np.abs(got - want))))
    if worst > PARITY_TOL:
        raise SystemExit(f"R12: ONNX vs torch max abs diff {worst:.3g} > {PARITY_TOL}")
    return worst


def write_card(path: Path, run: dict, envl: dict, iface, tier: str, corners: dict, steps_per_s: float | None) -> dict:
    ee = envl["env"]
    card = {
        "card_version": 1,
        "envelope_version": envl["envelope_version"],
        "envelope_sha256": contract.envelope_sha256(envl),
        "creature": iface.creature,
        "interface_sha256": iface.hashes["interface_sha256"],
        "morphology_sha256": iface.hashes["morphology_sha256"],
        "physics_sha256": iface.hashes["physics_sha256"],
        "skill": {
            "name": contract.APP["skill"],
            "kind": "locomotion",
            "command_ranges": contract.APP["command_ranges"],
            "gait_period_s": contract.APP["gait_period_s"],
            "stand_share": E.STAND_SHARE,
            "app": "PoBoxUnreal",
            "training_note": E.TRAINING_NOTE,
        },
        "tier": tier,
        "env": {
            "episode_s": E.EPISODE_S,
            "termination": dict(ee["termination"]),
            "reset": {
                "yaw_rad": list(ee["reset"]["yaw_rad"]),
                "roll_pitch_max_rad": E.RESET["roll_pitch_max_rad"],
                "joint_std_rad": E.RESET["joint_std_rad"],
                "base_pos_std_m": E.RESET["base_pos_std_m"],
            },
            "command_resample_s": list(ee["command_resample_s"]),
            "terrain": "heightfield 20 x 20 m, 0.1 m spacing, redrawn per arena (planar slope + uniform roughness)",
            "arena": "two R1s (red_, blue_) per arena via MjSpec attach, 1.5-3 m apart facing each other; a fallen "
            "robot re-spawns alone >= 1.2 m from the other; a timeout rebuilds the arena",
            "latency": "delay line of physics substeps (5 ms resolution)",
            "scene": "PoPunkouterSoftware/docs/unite/tasks/poboxunreal/assets/train_terrain.xml",
        },
        "randomisation": E.ranges(envl),
        "obs_noise_std": E.obs_noise_std(envl),
        "reward": {"terms": {k: float(envl["reward"]["reference_weights"][k]) for k in E.CORE_TERMS}},
        "trainer": {
            "algorithm": run["algorithm"],
            "seed": run["seed"],
            "env_steps": run["env_steps"],
            "num_envs": run["num_envs"],
            "hyperparameters": run["hyperparameters"],
            "network": run["network"],
            "hardware": run["hardware"],
            "wall_s": run["wall_s"],
            "mujoco": run["mujoco"],
            "torch": run["torch"],
            "banner": run["banner"],
        },
        "logs": {"file": "train_log.csv"},
        "eval": {
            "corners": corners,
            "runner": "docs/unite/tasks/poboxunreal/eval.py (onnxruntime CPU on the exported .onnx; both R1s of each "
            "arena on the policy, opponent present, each robot one recorded episode)",
        },
    }
    if steps_per_s:
        card["benchmark"] = {"steps_per_s": steps_per_s, "tool": "benchmark.ps1"}
    path.write_text(json.dumps(card, indent=2) + "\n", encoding="utf-8")
    return card


def benchmark_steps_per_s() -> float | None:
    """R42: the newest recorded speed of this task's own benchmark kit (benchmark.ps1 -> benchmark/history.json)."""
    h = Path(__file__).resolve().parent / "benchmark" / "history.json"
    if not h.is_file():
        return None
    runs = [r for r in json.loads(h.read_text(encoding="utf-8")).get("runs", []) if r.get("ok") and r.get("result")]
    return float(runs[-1]["result"]["env_steps_per_s"]) if runs else None


def run_tool(args: list[str]) -> tuple[int, str]:
    p = subprocess.run([sys.executable, *args], capture_output=True, text=True, encoding="utf-8", errors="replace")
    return p.returncode, (p.stdout + p.stderr).strip()


def update_registry(entry: dict) -> None:
    reg = json.loads(REGISTRY.read_text(encoding="utf-8")) if REGISTRY.is_file() else {}
    reg.setdefault(
        "_comment",
        "Every .onnx in this repo (R22, R23). The Unreal loader treats a brain as OWN only if its "
        "policy_sha256 is listed here; anything else is foreign and needs sidecar portable:true (R41).",
    )
    reg["app"] = "PoBoxUnreal"
    policies = [p for p in reg.get("policies", []) if p["name"] != entry["name"]]
    reg["policies"] = policies + [entry]
    REGISTRY.parent.mkdir(parents=True, exist_ok=True)
    REGISTRY.write_text(json.dumps(reg, indent=2) + "\n", encoding="utf-8")


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--run", default="footwork_r1")
    ap.add_argument("--episodes", type=int, default=None, help="eval episodes per corner (default: envelope minimum)")
    a = ap.parse_args(argv)

    iface = contract.interface()
    envl = contract.load_envelope()
    run_dir = RUNS / a.run
    run = json.loads((run_dir / "run.json").read_text(encoding="utf-8"))
    tier = tier_for(int(run["env_steps"]), envl)
    name = f"{a.run}_{tier}"
    out_dir = MODELS / name
    out_dir.mkdir(parents=True, exist_ok=True)
    onnx_path = out_dir / f"{name}.onnx"

    diff = export_onnx(run_dir, onnx_path, iface)
    print(f"exported {onnx_path.relative_to(contract.ROOT)}  ort_vs_torch_max_abs_diff {diff:.3g}")
    corners = EV.evaluate(onnx_path, a.episodes)
    for c, r in corners.items():
        print(f"  eval {c:13s} {'PASS' if r['pass'] else 'fail'}  {r}")
    shutil.copyfile(run_dir / "train_log.csv", out_dir / "train_log.csv")
    card_path = out_dir / f"{name}.training.json"
    write_card(card_path, run, envl, iface, tier, corners, benchmark_steps_per_s())

    code, text = run_tool(
        [
            str(unite_tool("verify_policy.py")),
            str(onnx_path),
            "--creature",
            iface.creature,
            "--check",
            "--write",
            "--require-card",
        ]
    )
    print(text)
    if code:
        print("export guard FAILED (verify_policy --check --write --require-card)")
        return code
    sidecar = onnx_path.with_suffix(".json")
    sc = json.loads(sidecar.read_text(encoding="utf-8"))
    sc.update(  # R10 fields the UNITE writer leaves to the trainer
        {
            "ort_vs_torch_max_abs_diff": diff,
            "app": "PoBoxUnreal",
            "training_provenance": {
                "run": a.run,
                "env_steps": run["env_steps"],
                "wall_s": run["wall_s"],
                "hardware": run["hardware"],
                "trainer": "docs/unite/tasks/poboxunreal/ppo.py",
            },
            "command_ranges": contract.APP["command_ranges"],
            "gait_period_s": contract.APP["gait_period_s"],
        }
    )
    sidecar.write_text(json.dumps(sc, indent=2) + "\n", encoding="utf-8")
    code2, text2 = run_tool([str(unite_tool("check_training.py")), "card", str(card_path)])
    print(text2)
    update_registry(
        {
            "name": name,
            "path": onnx_path.relative_to(contract.ROOT).as_posix(),
            "app": "PoBoxUnreal",
            "creature": iface.creature,
            "skill": contract.APP["skill"],
            "tier": tier,
            "n_obs": iface.n_obs,
            "n_action": iface.n_action,
            "interface_sha256_16": iface.hashes["interface_sha256_16"],
            "policy_sha256": sha256_file(onnx_path),
            "status": tier,
            "portable": bool(sc.get("portable")),
            "robot_ready": bool(sc.get("robot_ready")),
            "training_note": E.TRAINING_NOTE,
            "note": f"first-attempt {tier} brain ({run['env_steps']:,} steps, {run['wall_s']:.0f} s CPU): proves the "
            "pipeline, not the behaviour; never portable at this tier (R41).",
        }
    )
    write_run_report(card_path)
    return code2


def best_previous_card(card_path: Path) -> Path | None:
    """The 'before' of the run report: the earlier brain of the same skill, trained on the same model, with the
    fewest falls per minute at nominal."""
    new = json.loads(card_path.read_text(encoding="utf-8"))
    best, best_falls = None, float("inf")
    for card in MODELS.glob("*/*.training.json"):
        if card.resolve() == card_path.resolve():
            continue
        try:
            c = json.loads(card.read_text(encoding="utf-8"))
            falls = float(c["eval"]["corners"]["nominal"]["falls_per_min"])
        except (OSError, ValueError, KeyError, TypeError):
            continue
        same = c.get("skill", {}).get("name") == new.get("skill", {}).get("name") and c.get(
            "morphology_sha256"
        ) == new.get("morphology_sha256")
        if same and falls < best_falls:
            best, best_falls = card, falls
    return best


def write_run_report(card_path: Path) -> None:
    """R45: the plain-language before/after page for the site (UNITE's run_report.py, local only). A missing UNITE
    checkout or a report error never fails the export."""
    tool = unite_tool("run_report.py")
    if not tool.is_file():
        print("run report skipped: UNITE is not on this machine")
        return
    args = [str(tool), str(card_path)]
    before = best_previous_card(card_path)
    if before is not None:
        args += ["--before", str(before)]
    code, text = run_tool(args)
    print(text if code == 0 else f"run report failed (the export itself is fine): {text}")


if __name__ == "__main__":
    sys.exit(main())
