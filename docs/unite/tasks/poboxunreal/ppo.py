"""PPO for the R1 footwork skill on the real-Earth env (R35-R39): two R1s per arena, one shared policy.

    uv run --no-project --python 3.12 --with mujoco==4.1.0 --with numpy --with torch python ppo.py \
        --minutes 12 --run footwork_r1

Prints the contract/interface/envelope banner first (R24), then trains until --minutes or --max-steps, writing
runs/<run>/train_log.csv (iter, env_steps, wall_s, mean_return, mean_ep_len_s, fall_rate, r_<term>...),
policy.pt (actor + critic) and run.json (everything the card needs). The actor is a plain MLP whose deterministic mean
is exported by export.py; there is no observation normaliser anywhere (R9: the contract scales the slots).

Hyperparameters follow PoPunkouterSoftware/docs/unite/tools/role_ppo.py's reference (gamma 0.99, lam 0.95, clip 0.2,
lr 3e-4, grad-norm 0.5), with a wider network and more envs.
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

import numpy as np
import torch
from torch import nn

sys.path.insert(0, str(Path(__file__).resolve().parent))
import contract  # noqa: E402
import env as E  # noqa: E402

RUNS = Path(__file__).resolve().parent / "runs"  # in this task folder (gitignored), never in the app
HIDDEN = [256, 256, 128]


class Actor(nn.Module):
    """obs -> action mean. Plain Linear/ELU stack: exactly what is exported (R9)."""

    def __init__(self, n_obs, n_act, hidden=HIDDEN, log_std=-0.7):
        super().__init__()
        layers, d = [], n_obs
        for h in hidden:
            layers += [nn.Linear(d, h), nn.ELU()]
            d = h
        last = nn.Linear(d, n_act)
        nn.init.uniform_(last.weight, -0.01, 0.01)
        nn.init.zeros_(last.bias)
        self.net = nn.Sequential(*layers, last)
        self.log_std = nn.Parameter(torch.full((n_act,), float(log_std)))

    def forward(self, obs):
        return self.net(obs)


class Critic(nn.Module):
    def __init__(self, n_obs, hidden=HIDDEN):
        super().__init__()
        layers, d = [], n_obs
        for h in hidden:
            layers += [nn.Linear(d, h), nn.ELU()]
            d = h
        self.net = nn.Sequential(*layers, nn.Linear(d, 1))

    def forward(self, obs):
        return self.net(obs).squeeze(-1)


def hardware() -> str:
    cpu = platform.processor() or "cpu"
    return (
        f"{platform.node()} {cpu} x{os.cpu_count()} (CPU MuJoCo {E.mujoco.__version__}, torch {torch.__version__} cpu)"
    )


def train(a) -> Path:
    iface = contract.interface()
    envl = contract.load_envelope()
    print(contract.banner(iface, envl), flush=True)  # R24
    torch.manual_seed(a.seed)
    np.random.seed(a.seed)
    torch.set_num_threads(a.torch_threads)
    out = RUNS / a.run
    out.mkdir(parents=True, exist_ok=True)

    venv = E.VecEnv(a.workers, a.arenas_per_worker, seed=a.seed)
    N, T = venv.num_envs, a.horizon
    n_obs, n_act = iface.n_obs, iface.n_action
    actor, critic = Actor(n_obs, n_act), Critic(n_obs)
    opt = torch.optim.Adam(list(actor.parameters()) + list(critic.parameters()), lr=a.lr)

    steps, it, wall0 = 0, 0, 0.0
    ckpt = out / "checkpoint.pt"
    resumed = a.resume and ckpt.is_file()
    if resumed:  # continue a run (a Spot VM taken back mid-run): weights, optimizer, counters, log
        c = torch.load(ckpt, weights_only=False)
        actor.load_state_dict(c["actor"])
        critic.load_state_dict(c["critic"])
        opt.load_state_dict(c["opt"])
        steps, it, wall0 = int(c["steps"]), int(c["it"]), float(c["wall_s"])
        print(f"resumed {ckpt}: iteration {it}, {steps:,} env steps, {wall0:.0f} s", flush=True)

    t0 = time.time() - wall0  # wall_s in the log is the run's total, across resumes
    obs = torch.as_tensor(venv.reset())
    ep_ret = np.zeros(N)
    cols = ["iter", "env_steps", "wall_s", "mean_return", "mean_ep_len_s", "fall_rate"] + [
        f"r_{k}" for k in E.CORE_TERMS
    ]
    f = open(out / "train_log.csv", "a" if resumed else "w", newline="", encoding="utf-8")
    w = csv.writer(f)
    if not resumed:
        w.writerow(cols)
    deadline = time.time() + 60.0 * a.minutes
    try:
        while time.time() < deadline and steps < a.max_steps:
            it += 1
            B_obs = torch.zeros(T, N, n_obs)
            B_act = torch.zeros(T, N, n_act)
            B_logp = torch.zeros(T, N)
            B_rew = torch.zeros(T, N)
            B_done = torch.zeros(T, N)
            B_val = torch.zeros(T + 1, N)
            term_sum = np.zeros(len(E.CORE_TERMS))
            finished = []
            t_sim = 0.0
            for t in range(T):
                with torch.no_grad():
                    mu = actor(obs)
                    std = actor.log_std.exp()
                    dist = torch.distributions.Normal(mu, std)
                    act = dist.sample()
                    B_logp[t] = dist.log_prob(act).sum(-1)
                    B_val[t] = critic(obs)
                ts = time.time()
                nobs, rew, terms, term, trunc, final = venv.step(act.numpy())
                t_sim += time.time() - ts
                rew = rew.astype(np.float64)
                if trunc.any():  # timeout is a truncation: bootstrap from the true final observation (R36)
                    with torch.no_grad():
                        vb = critic(torch.as_tensor(final[trunc])).numpy()
                    rew[trunc] += a.gamma * vb
                ep_ret += rew
                done = term | trunc
                for k in np.where(done)[0]:
                    finished.append((ep_ret[k], bool(term[k])))
                ep_ret[done] = 0.0
                B_obs[t], B_act[t] = obs, act
                B_rew[t] = torch.as_tensor(rew, dtype=torch.float32)
                B_done[t] = torch.as_tensor(done, dtype=torch.float32)
                term_sum += terms.sum(0)
                obs = torch.as_tensor(nobs)
            with torch.no_grad():
                B_val[T] = critic(obs)
            adv = torch.zeros(T, N)
            last = torch.zeros(N)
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
            for _ in range(a.epochs):
                perm = torch.randperm(n)
                for s in range(0, n - mb + 1, mb):
                    idx = perm[s : s + mb]
                    mu = actor(bo[idx])
                    dist = torch.distributions.Normal(mu, actor.log_std.exp())
                    logp = dist.log_prob(ba[idx]).sum(-1)
                    ratio = (logp - bl[idx]).exp()
                    pl = -torch.min(ratio * badv[idx], ratio.clamp(1 - a.clip, 1 + a.clip) * badv[idx]).mean()
                    vl = (critic(bo[idx]) - bret[idx]).pow(2).mean()
                    ent = dist.entropy().sum(-1).mean()
                    loss = pl + 0.5 * vl - a.entropy * ent
                    if not torch.isfinite(loss):  # never step on a poisoned batch (a diverged world)
                        continue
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
            if finished:
                mean_ret = float(np.mean([r for r, _ in finished]))
                fall_rate = float(np.mean([fl for _, fl in finished]))
            else:
                mean_ret, fall_rate = float("nan"), 0.0
            # mean episode length estimated from the step count over episodes finished (or the horizon)
            mean_len = (N * T * iface.control_dt / len(finished)) if finished else T * iface.control_dt
            per_term = term_sum / (N * T)
            w.writerow(
                [it, steps, round(wall, 2), round(mean_ret, 4), round(mean_len, 3), round(fall_rate, 4)]
                + [f"{v:.6g}" for v in per_term]
            )
            f.flush()
            if a.bench_cb:
                a.bench_cb(t_sim, t_learn, T)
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
                    },
                    tmp,
                )
                for attempt in range(5):  # Windows: a scanner can hold the fresh file for a moment
                    try:
                        os.replace(tmp, ckpt)
                        break
                    except PermissionError:
                        time.sleep(0.2 * (attempt + 1))
                else:
                    print(f"warning: checkpoint at iteration {it} not saved (file locked)", flush=True)
            if it % a.log_every == 0 or it == 1:
                print(
                    f"it {it:4d} steps {steps:9,d} wall {wall:6.0f}s  {steps / wall:6.0f} sps  ret {mean_ret:8.2f}  "
                    f"len {mean_len:5.2f}s  fall {fall_rate:.2f}  std {actor.log_std.exp().mean():.3f}",
                    flush=True,
                )
    finally:
        f.close()
        venv.close()
    wall = time.time() - t0
    torch.save({"actor": actor.state_dict(), "critic": critic.state_dict(), "hidden": HIDDEN}, out / "policy.pt")
    run = {
        "run": a.run,
        "algorithm": "ppo",
        "skill": contract.APP["skill"],
        "seed": a.seed,
        "env_steps": steps,
        "iterations": it,
        "num_envs": N,
        "wall_s": round(wall, 1),
        "steps_per_s_training": round(steps / wall, 1),
        "hardware": hardware(),
        "mujoco": E.mujoco.__version__,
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
            "workers": a.workers,
            "arenas_per_worker": a.arenas_per_worker,
            "robots_per_arena": 2,
        },
        "network": {"kind": "mlp", "export": "deterministic_mean", "hidden": HIDDEN, "activation": "elu"},
        "banner": contract.banner(iface, envl),
        "training_note": E.TRAINING_NOTE,
    }
    (out / "run.json").write_text(json.dumps(run, indent=2) + "\n", encoding="utf-8")
    print(f"done: {steps:,} env steps in {wall:.0f} s -> {out}", flush=True)
    return out


def parser():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--run", default="footwork_r1")
    ap.add_argument("--minutes", type=float, default=12.0, help="wall-clock budget (the smoke/dev cap is 15)")
    ap.add_argument("--max-steps", type=int, default=10**9)
    ap.add_argument("--workers", type=int, default=max(1, (os.cpu_count() or 4) - 2))
    ap.add_argument("--arenas-per-worker", type=int, default=6, help="each arena holds two R1s (red_, blue_)")
    ap.add_argument("--horizon", type=int, default=32)
    ap.add_argument("--epochs", type=int, default=5)
    ap.add_argument("--minibatches", type=int, default=4)
    ap.add_argument("--gamma", type=float, default=0.99)
    ap.add_argument("--lam", type=float, default=0.95)
    ap.add_argument("--clip", type=float, default=0.2)
    ap.add_argument("--lr", type=float, default=3e-4)
    ap.add_argument("--entropy", type=float, default=0.0)
    ap.add_argument("--seed", type=int, default=0)
    ap.add_argument("--torch-threads", type=int, default=2)
    ap.add_argument("--log-every", type=int, default=5)
    ap.add_argument("--save-every", type=int, default=25, help="iterations between checkpoint.pt saves (0 = never)")
    ap.add_argument("--resume", action="store_true", help="continue from runs/<run>/checkpoint.pt if it exists")
    ap.add_argument(
        "--allow-long",
        action="store_true",
        help="allow runs longer than 15 minutes (only with the owner's approval: cloud/release training)",
    )
    return ap


def main(argv=None):
    a = parser().parse_args(argv)
    a.bench_cb = None
    if a.minutes > 15 and not a.allow_long:
        raise SystemExit(
            "runs longer than 15 minutes need the owner's approval: pass --allow-long (cloud-train.ps1 does)"
        )
    train(a)


if __name__ == "__main__":
    main()
