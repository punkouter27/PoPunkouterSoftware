"""PPO for the R1 footwork skill on the GPU env (gpu_env.py): thousands of two-R1 arenas, one shared policy.

    uv run --no-project --python 3.12 --with mujoco==4.0.0 --with mujoco-warp==4.0.0 --with numpy==2.5.5 \
        --with torch==2.14.1+cu130 --extra-index-url https://download.pytorch.org/whl/cu130 \
        --index-strategy unsafe-best-match python gpu_ppo.py --run footwork_r1_gpu --worlds 2048 --minutes 12

The same algorithm, networks and outputs as ppo.py (Actor/Critic/HIDDEN are imported from it), so
export.py exports a GPU run unchanged: runs/<run>/{train_log.csv (same columns), policy.pt, run.json,
checkpoint.pt}. Prints the contract banner first (R24). --resume continues from checkpoint.pt (a Spot VM taken back);
runs longer than 15 minutes need --allow-long (owner-approved cloud/release training only). No observation normaliser
anywhere (R9). The torch build is CUDA 13.0 (2.14.1+cu130: there is no 2.15.0 CUDA wheel); policy.pt is a plain
state dict, which export.py's torch 2.15.0 loads.
"""

from __future__ import annotations

import argparse
import csv
import json
import os
import platform
import sys
import time
from pathlib import Path

import torch
from torch import nn

sys.path.insert(0, str(Path(__file__).resolve().parent))
import contract  # noqa: E402
import env as E  # noqa: E402
import gpu_env as G  # noqa: E402
from ppo import HIDDEN, RUNS, Actor, Critic  # noqa: E402


def hardware(dev: torch.device) -> str:
    gpu = torch.cuda.get_device_name(dev) if dev.type == "cuda" else "cpu"
    import mujoco
    import mujoco_warp

    return (
        f"{platform.node()} {gpu} (MuJoCo Warp {getattr(mujoco_warp, '__version__', '4.0.0')} on MuJoCo "
        f"{mujoco.__version__}, torch {torch.__version__})"
    )


def train(a) -> Path:
    iface = contract.interface()
    envl = contract.load_envelope()
    print(contract.banner(iface, envl), flush=True)  # R24
    dev = torch.device(a.device)
    torch.manual_seed(a.seed)
    out = RUNS / a.run
    out.mkdir(parents=True, exist_ok=True)

    venv = G.GpuVecEnv(a.worlds, seed=a.seed, device=a.device)
    N, T = venv.num_envs, a.horizon
    n_obs, n_act = iface.n_obs, iface.n_action
    actor, critic = Actor(n_obs, n_act).to(dev), Critic(n_obs).to(dev)
    opt = torch.optim.Adam(list(actor.parameters()) + list(critic.parameters()), lr=a.lr)

    steps, it, wall0 = 0, 0, 0.0
    lr, best_ema, ema, best_info, full_iters = (
        a.lr,
        -1.0,
        None,
        None,
        0,
    )  # adaptive lr; best = highest rolling episode length
    ckpt = out / "checkpoint.pt"
    resumed = a.resume and ckpt.is_file()
    if resumed:
        c = torch.load(ckpt, map_location=dev, weights_only=False)
        actor.load_state_dict(c["actor"])
        critic.load_state_dict(c["critic"])
        opt.load_state_dict(c["opt"])
        steps, it, wall0 = int(c["steps"]), int(c["it"]), float(c["wall_s"])
        lr, best_ema = float(c.get("lr", a.lr)), float(c.get("best_ema", -1.0))
        for g in opt.param_groups:
            g["lr"] = lr
        print(f"resumed {ckpt}: iteration {it}, {steps:,} env steps, {wall0:.0f} s", flush=True)

    cols = ["iter", "env_steps", "wall_s", "mean_return", "mean_ep_len_s", "fall_rate"] + [
        f"r_{k}" for k in E.CORE_TERMS
    ]
    f = open(out / "train_log.csv", "a" if resumed else "w", newline="", encoding="utf-8")
    w = csv.writer(f)
    if not resumed:
        w.writerow(cols)
    t_start = time.time()
    t0 = t_start - wall0
    deadline = t_start + 60.0 * a.minutes
    obs = venv.reset()
    ep_ret = torch.zeros(N, device=dev)
    B_obs = torch.zeros(T, N, n_obs, device=dev)
    B_act = torch.zeros(T, N, n_act, device=dev)
    B_logp = torch.zeros(T, N, device=dev)
    B_rew = torch.zeros(T, N, device=dev)
    B_done = torch.zeros(T, N, device=dev)
    B_val = torch.zeros(T + 1, N, device=dev)
    try:
        while time.time() < deadline and steps < a.max_steps:
            it += 1
            if a.curriculum_minutes > 0:  # cumulative wall clock, so a resumed run never restarts easy
                venv.difficulty = min(1.0, (time.time() - t0) / (60.0 * a.curriculum_minutes))
            term_sum = torch.zeros(len(E.CORE_TERMS), device=dev)
            fin_ret, fin_fall, n_fin = 0.0, 0.0, 0
            t_sim = 0.0
            for t in range(T):
                with torch.no_grad():
                    mu = actor(obs)
                    dist = torch.distributions.Normal(mu, actor.log_std.exp())
                    act = dist.sample()
                    B_logp[t] = dist.log_prob(act).sum(-1)
                    B_val[t] = critic(obs)
                ts = time.time()
                nobs, rew, terms, term, trunc, final = venv.step(act)
                t_sim += time.time() - ts
                with torch.no_grad():
                    if trunc.any():  # timeout is a truncation: bootstrap from the true final observation (R36)
                        rew = rew + a.gamma * torch.where(trunc, critic(final), torch.zeros_like(rew))
                ep_ret += rew
                done = term | trunc
                if done.any():
                    fin_ret += float(ep_ret[done].sum())
                    fin_fall += float(term[done].float().sum())
                    n_fin += int(done.sum())
                ep_ret[done] = 0.0
                B_obs[t], B_act[t], B_rew[t], B_done[t] = obs, act, rew, done.float()
                term_sum += terms.sum(0)
                obs = nobs
            with torch.no_grad():
                B_val[T] = critic(obs)
                adv = torch.zeros(T, N, device=dev)
                last = torch.zeros(N, device=dev)
                for t in reversed(range(T)):
                    nonterm = 1.0 - B_done[t]
                    delta = B_rew[t] + a.gamma * B_val[t + 1] * nonterm - B_val[t]
                    last = delta + a.gamma * a.lam * nonterm * last
                    adv[t] = last
                ret = adv + B_val[:T]
            ts = time.time()
            bo, ba, bl = B_obs.reshape(-1, n_obs), B_act.reshape(-1, n_act), B_logp.reshape(-1)
            badv, bret = adv.reshape(-1), ret.reshape(-1)
            badv = (badv - badv.mean()) / (badv.std() + 1e-8)
            n = bo.shape[0]
            mb = n // a.minibatches
            kls = []
            for _ in range(a.epochs):
                perm = torch.randperm(n, device=dev)
                for s in range(0, n - mb + 1, mb):
                    idx = perm[s : s + mb]
                    mu = actor(bo[idx])
                    dist = torch.distributions.Normal(mu, actor.log_std.exp())
                    logp = dist.log_prob(ba[idx]).sum(-1)
                    log_ratio = logp - bl[idx]
                    ratio = log_ratio.exp()
                    pl = -torch.min(ratio * badv[idx], ratio.clamp(1 - a.clip, 1 + a.clip) * badv[idx]).mean()
                    vl = (critic(bo[idx]) - bret[idx]).pow(2).mean()
                    ent = dist.entropy().sum(-1).mean()
                    loss = pl + 0.5 * vl - a.entropy * ent
                    if not torch.isfinite(loss):  # never step on a poisoned batch (a diverged world)
                        continue
                    if a.desired_kl > 0:  # adaptive lr (rsl_rl style): keep each update's step size near desired_kl
                        with torch.no_grad():
                            kl = float(((ratio - 1) - log_ratio).mean())
                        kls.append(kl)
                        if kl > 2.0 * a.desired_kl:
                            lr = max(1e-5, lr / 1.5)
                        elif 0.0 < kl < a.desired_kl / 2.0:
                            lr = min(a.max_lr, lr * 1.5)
                        for g in opt.param_groups:
                            g["lr"] = lr
                    opt.zero_grad()
                    loss.backward()
                    gnorm = nn.utils.clip_grad_norm_(list(actor.parameters()) + list(critic.parameters()), 0.5)
                    if not torch.isfinite(gnorm):  # a finite loss can still overflow in backward: never apply that
                        opt.zero_grad()
                        continue
                    opt.step()
                    with torch.no_grad():  # exploration noise stays in a sane band (std 0.007 .. 2.7)
                        actor.log_std.clamp_(-5.0, 1.0)
            t_learn = time.time() - ts
            steps += N * T
            wall = time.time() - t0
            mean_ret = fin_ret / n_fin if n_fin else float("nan")
            fall_rate = fin_fall / n_fin if n_fin else 0.0
            mean_len = (N * T * iface.control_dt / n_fin) if n_fin else T * iface.control_dt
            per_term = (term_sum / (N * T)).tolist()
            w.writerow(
                [it, steps, round(wall, 2), round(mean_ret, 4), round(mean_len, 3), round(fall_rate, 4)]
                + [f"{v:.6g}" for v in per_term]
            )
            f.flush()
            # the best brain so far, judged only at full difficulty: a late collapse can never cost the run
            if venv.difficulty >= 1.0 and n_fin:
                full_iters += 1
                ema = mean_len if ema is None else 0.9 * ema + 0.1 * mean_len
                # warm-up: early on few episodes end, so the episode-length estimate runs high
                if full_iters >= a.best_warmup and ema > best_ema and it % 5 == 0:
                    best_ema = ema
                    best_info = {
                        "iteration": it,
                        "env_steps": steps,
                        "wall_s": round(wall, 1),
                        "rolling_ep_len_s": round(ema, 3),
                    }
                    cpu = {k: v.detach().cpu() for k, v in actor.state_dict().items()}
                    torch.save(
                        {
                            "actor": cpu,
                            "critic": {k: v.detach().cpu() for k, v in critic.state_dict().items()},
                            "hidden": HIDDEN,
                            **best_info,
                        },
                        out / "best.pt",
                    )
            if a.save_every and it % a.save_every == 0:  # atomic: a Spot preemption never leaves half a file
                tmp = out / "checkpoint.pt.tmp"
                torch.save(
                    {
                        "actor": actor.state_dict(),
                        "critic": critic.state_dict(),
                        "opt": opt.state_dict(),
                        "steps": steps,
                        "it": it,
                        "wall_s": time.time() - t0,
                        "hidden": HIDDEN,
                        "lr": lr,
                        "best_ema": best_ema,
                    },
                    tmp,
                )
                for attempt in range(5):
                    try:
                        os.replace(tmp, ckpt)
                        break
                    except PermissionError:
                        time.sleep(0.2 * (attempt + 1))
            if it % a.log_every == 0 or it == 1:
                sps = N * T / max(1e-9, t_sim + t_learn)
                print(
                    f"it {it:5d} steps {steps:11,d} wall {wall:6.0f}s  {sps:8.0f} sps (sim {t_sim:.2f}s learn "
                    f"{t_learn:.2f}s)  ret {mean_ret:8.2f}  len {mean_len:5.2f}s  fall {fall_rate:.2f}  "
                    f"std {actor.log_std.exp().mean():.3f}  difficulty {venv.difficulty:.2f}  lr {lr:.2e}  "
                    f"kl {sum(kls) / max(1, len(kls)):.4f}",
                    flush=True,
                )
    finally:
        f.close()
    wall = time.time() - t0
    cpu_state = lambda mod: {k: v.detach().cpu() for k, v in mod.state_dict().items()}  # noqa: E731
    final = {"actor": cpu_state(actor), "critic": cpu_state(critic), "hidden": HIDDEN}
    torch.save(final, out / "policy_final.pt")
    selected = {"which": "final", "iteration": it, "env_steps": steps}
    best_path = out / "best.pt"
    if a.export_best and best_path.is_file():  # export.py reads policy.pt: make it the best brain, not the last
        b = torch.load(best_path, map_location="cpu", weights_only=False)
        torch.save({"actor": b["actor"], "critic": b["critic"], "hidden": HIDDEN}, out / "policy.pt")
        selected = {"which": "best", **{k: b[k] for k in ("iteration", "env_steps", "wall_s", "rolling_ep_len_s")}}
    else:
        torch.save(final, out / "policy.pt")
    print(f"policy.pt = {selected['which']} brain (iteration {selected['iteration']})", flush=True)
    run = {
        "run": a.run,
        "algorithm": "ppo",
        "skill": contract.APP["skill"],
        "seed": a.seed,
        "env_steps": steps,
        "iterations": it,
        "num_envs": N,
        "wall_s": round(wall, 1),
        "steps_per_s_training": round(steps / max(wall, 1e-9), 1),
        "hardware": hardware(dev),
        "mujoco": __import__("mujoco").__version__,
        "torch": torch.__version__,
        "hyperparameters": {
            "gamma": a.gamma,
            "lam": a.lam,
            "clip": a.clip,
            "lr": a.lr,
            "epochs": a.epochs,
            "minibatches": a.minibatches,
            "horizon": T,
            "entropy": a.entropy,
            "max_grad_norm": 0.5,
            "init_log_std": -0.7,
            "worlds": a.worlds,
            "robots_per_arena": 2,
            "env": G.GPU_NOTE,
            "desired_kl": a.desired_kl,
            "max_lr": a.max_lr,
            "final_lr": lr,
            "curriculum": (
                {
                    "kind": "linear envelope ramp from nominal (randomisation only; obs noise always full)",
                    "minutes": a.curriculum_minutes,
                    "final_difficulty": venv.difficulty,
                }
                if a.curriculum_minutes > 0
                else None
            ),
        },
        "network": {"kind": "mlp", "export": "deterministic_mean", "hidden": HIDDEN, "activation": "elu"},
        "banner": contract.banner(iface, envl),
        "training_note": E.TRAINING_NOTE,
        "trainer": "docs/unite/tasks/poboxunreal/gpu_ppo.py",
        "selected_policy": selected,
    }
    (out / "run.json").write_text(json.dumps(run, indent=2) + "\n", encoding="utf-8")
    print(f"done: {steps:,} env steps in {wall:.0f} s -> {out}", flush=True)
    return out


def parser():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--run", default="footwork_r1_gpu")
    ap.add_argument("--worlds", type=int, default=2048, help="arenas on the GPU (x2 robots = agents)")
    ap.add_argument("--device", default="cuda")
    ap.add_argument("--minutes", type=float, default=12.0, help="wall-clock budget (the smoke/dev cap is 15)")
    ap.add_argument("--max-steps", type=int, default=10**10)
    ap.add_argument("--horizon", type=int, default=24)
    ap.add_argument("--epochs", type=int, default=5)
    ap.add_argument("--minibatches", type=int, default=4)
    ap.add_argument("--gamma", type=float, default=0.99)
    ap.add_argument("--lam", type=float, default=0.95)
    ap.add_argument("--clip", type=float, default=0.2)
    ap.add_argument("--lr", type=float, default=3e-4)
    ap.add_argument("--entropy", type=float, default=0.0)
    ap.add_argument("--seed", type=int, default=0)
    ap.add_argument("--log-every", type=int, default=5)
    ap.add_argument("--save-every", type=int, default=25, help="iterations between checkpoint.pt saves (0 = never)")
    ap.add_argument("--resume", action="store_true", help="continue from runs/<run>/checkpoint.pt if it exists")
    ap.add_argument(
        "--curriculum-minutes",
        type=float,
        default=0.0,
        help="ramp the randomisation from nominal to the full envelope over this many minutes (0 = full at once)",
    )
    ap.add_argument("--desired-kl", type=float, default=0.01, help="adaptive lr target KL per update (0 = fixed lr)")
    ap.add_argument("--best-warmup", type=int, default=50, help="iterations at full difficulty before tracking best")
    ap.add_argument("--max-lr", type=float, default=1e-3, help="ceiling for the adaptive lr")
    ap.add_argument(
        "--export-best",
        action=argparse.BooleanOptionalAction,
        default=True,
        help="policy.pt = the best rolling-episode-length brain at full difficulty (the last one is policy_final.pt)",
    )
    ap.add_argument("--allow-long", action="store_true", help="allow > 15 minutes (owner-approved release training)")
    return ap


def main(argv=None):
    a = parser().parse_args(argv)
    if a.minutes > 15 and not a.allow_long:
        raise SystemExit("runs longer than 15 minutes need the owner's approval: pass --allow-long")
    train(a)


if __name__ == "__main__":
    main()
