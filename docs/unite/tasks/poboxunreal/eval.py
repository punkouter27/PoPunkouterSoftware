"""R40: evaluate an exported policy on the 10 envelope corners (training-envelope.json eval.corners).

    uv run --no-project --python 3.12 --with mujoco==4.1.0 --with numpy --with onnxruntime python eval.py \
        ../../../../../PoBoxUnreal/data/models/<name>/<name>.onnx [--episodes 20]

The ONNX file itself is run (onnxruntime CPU), not the trainer's network, so the numbers belong to the artifact.
Both R1s of an arena run on the policy (the opponent is present, as in training) and each is recorded as one episode.
Each corner is the nominal ring world (no randomisation, no observation noise; friction 0.8, latency 10 ms) with that
corner's parameter pinned at the envelope extreme. Commands are resampled as in training (stand share included).

Per corner: episodes, falls_per_min, lin_vel_err_mps (mean |v_xy - cmd_xy| over steps with a moving command),
peak_torque_frac (max |actuator force| / actuator limit over every physics substep), joint_limit_hits_per_min
(entries into a joint's hard range, within 1 mrad), plus minutes simulated. Pass marks are the envelope's.
"""

from __future__ import annotations

import argparse
import json
import multiprocessing as mp
import os
import sys
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
import contract  # noqa: E402
import env as E  # noqa: E402


def _episode(args):
    """One arena episode: both R1s on the policy until each has ended once (fall or timeout). A robot that falls
    first is re-spawned so the other keeps its opponent; only each robot's first episode is recorded."""
    onnx_path, corner, overrides, seed, episode_s = args
    import onnxruntime as ort

    so = ort.SessionOptions()
    so.intra_op_num_threads = 1
    sess = ort.InferenceSession(onnx_path, so, providers=["CPUExecutionProvider"])
    name = sess.get_inputs()[0].name
    arena = E.Arena(E.EnvConfig(randomise=False, obs_noise=False, overrides=overrides, episode_s=episode_s, seed=seed))
    obs = arena.reset()
    rec = [dict(fell=False, minutes=0.0, err=0.0, n_err=0, peak=0.0, hits=0, done=False) for _ in range(2)]
    while not all(r["done"] for r in rec):
        acts = [sess.run(None, {name: obs[k : k + 1].astype(np.float32)})[0][0] for k in range(2)]  # [1, 131] graph
        res = arena.step(acts)
        done = []
        for k, (o, _r, _terms, term, trunc, info) in enumerate(res):
            obs[k] = o
            r = rec[k]
            if not r["done"]:
                r["peak"] = max(r["peak"], info["peak_torque_frac"])
                r["hits"] += info["limit_hits"]
                if info["moving"]:
                    r["err"] += info["lin_vel_err"]
                    r["n_err"] += 1
                r["minutes"] = info["ep_len_s"] / 60.0
                if term or trunc:
                    r["fell"], r["done"] = bool(term), True
            done.append(term or trunc)
        if not all(r["done"] for r in rec):
            for k, d in enumerate(done):
                if d:  # re-spawn it alone: the robot still being recorded keeps its opponent
                    obs[k] = arena.reset_robot(k)
    return corner, [{k: v for k, v in r.items() if k != "done"} for r in rec]


def evaluate(onnx_path, episodes=None, episode_s=E.EPISODE_S, processes=None) -> dict:
    envl = contract.load_envelope()
    ev = envl["eval"]
    episodes = int(episodes or ev["episodes_min"])
    jobs = []
    for corner, ov in ev["corners"].items():
        for k in range((episodes + 1) // 2):  # two robots per arena episode
            jobs.append((str(Path(onnx_path).resolve()), corner, dict(ov), 10_000 + k, episode_s))
    procs = processes or max(1, (os.cpu_count() or 4) - 2)
    with mp.get_context("spawn").Pool(procs) as pool:
        results = pool.map(_episode, jobs, chunksize=1)
    out = {}
    passmark = ev["pass"]
    for corner in ev["corners"]:
        rs = [r for c, pair in results if c == corner for r in pair]
        minutes = sum(r["minutes"] for r in rs)
        n_err = sum(r["n_err"] for r in rs)
        res = {
            "episodes": len(rs),
            "minutes": round(minutes, 3),
            "falls_per_min": round(sum(r["fell"] for r in rs) / max(minutes, 1e-9), 3),
            "lin_vel_err_mps": round(sum(r["err"] for r in rs) / n_err, 4) if n_err else 0.0,
            "peak_torque_frac": round(max(r["peak"] for r in rs), 4),
            "joint_limit_hits_per_min": round(sum(r["hits"] for r in rs) / max(minutes, 1e-9), 3),
        }
        res["pass"] = bool(
            res["falls_per_min"] <= passmark["falls_per_min_max"]
            and res["lin_vel_err_mps"] <= passmark["lin_vel_err_mps_max"]
            and res["peak_torque_frac"] <= passmark["peak_torque_frac_max"]
            and res["joint_limit_hits_per_min"] <= passmark["joint_limit_hits_per_min_max"]
        )
        out[corner] = res
    return out


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("onnx")
    ap.add_argument("--episodes", type=int, default=None)
    a = ap.parse_args(argv)
    res = evaluate(a.onnx, a.episodes)
    print(json.dumps(res, indent=2))
    return 0 if all(r["pass"] for r in res.values()) else 1


if __name__ == "__main__":
    sys.exit(main())
