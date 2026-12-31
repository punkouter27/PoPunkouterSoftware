# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "numpy==2.5.5",
#   "torch>=2.14.1",
# ]
# ///
"""Lightweight PyTorch Adversarial Motion Prior (AMP) style discriminator (Item #9).

Adapted from LocoMuJoCo's AMP formulation (Peng et al. 2021): a 2-layer MLP discriminator
scoring consecutive state transitions (s_t, s_{t+1}) with a least-squares GAN objective and
gradient penalty on expert transitions, providing a bounded [0, 1] athletic-style reward.

    python unite/tools/amp_style.py --selftest
"""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

import numpy as np
import torch
import torch.nn as nn


LOCOMOTION_SKILLS = frozenset({
    "walk", "walk_slow", "base_walk", "trot", "trotting_pace", "run", "sprint",
    "race_sprint", "track_sprint", "sprint_start", "banked_turn", "hurdle_jump",
    "slope_climb", "move_forward", "crawl", "crawl_patrol", "footwork", "scuttle",
})


def is_locomotion_skill(skill: str | None) -> bool:
    s = (skill or "").strip().lower()
    if s in LOCOMOTION_SKILLS:
        return True
    return any(tok in s for tok in ("walk", "trot", "run", "sprint", "crawl", "scuttle", "stride"))


def synthesize_auto_amp_bank(
    base_obs: torch.Tensor,
    skill: str | None,
    n_obs: int,
    *,
    num_transitions: int = 256,
) -> torch.Tensor:
    """Build an automatic AMP reference bank when no `.npz` clip exists in `unite/motions/`.

    - Balance/posture skills keep the nominal upright stance bank (small ±0.01 jitter).
    - Locomotion skills synthesize a smooth cyclic alternating-joint stride instead of a frozen pose
      so auto-AMP never penalizes taking steps.
    """
    o = base_obs[:, :n_obs].detach().to(dtype=torch.float32)
    if o.shape[0] < num_transitions:
        reps = (num_transitions + o.shape[0] - 1) // max(1, o.shape[0])
        o = o.repeat(reps, 1)[:num_transitions]
    else:
        o = o[:num_transitions]

    if not is_locomotion_skill(skill):
        return torch.cat([o, o + 0.01 * torch.randn_like(o)], dim=-1).contiguous()

    # Cyclic alternating-phase trajectory over the leading joint-position channels (smooth stride).
    mean_o = o.mean(dim=0, keepdim=True)
    seq = mean_o.repeat(num_transitions + 1, 1)
    n_j = min(12, n_obs // 3)
    if n_j >= 2:
        t = torch.linspace(0.0, 4.0 * 2.0 * np.pi, num_transitions + 1, device=o.device, dtype=torch.float32)
        half = n_j // 2
        for j in range(n_j):
            phase_off = 0.0 if j < half else np.pi
            amp = 0.16 if (j % 3 == 0) else 0.10
            q_wave = amp * torch.sin(t + phase_off)
            qd_wave = amp * 0.25 * torch.cos(t + phase_off)
            seq[:, j] = seq[:, j] + q_wave
            if n_j + j < n_obs:
                seq[:, n_j + j] = seq[:, n_j + j] + qd_wave
    seq = seq + 0.005 * torch.randn_like(seq)
    return torch.cat([seq[:-1], seq[1:]], dim=-1).contiguous()


def load_amp_transitions(path: Path, obs_dim: int, device: torch.device) -> torch.Tensor:
    """Load reference motion transitions from `.npz` or `.pt` as float32 `(M, 2 * obs_dim)`.

    Accepts:
      - `transitions`: pre-paired `(M, 2 * D)`
      - `obs` / `states` / `qpos`: sequential trajectory `(T, D)` (auto-paired into `(t, t+1)`)
    Columns are sliced or zero-padded to `obs_dim` so retargeted clips match the actor slice cleanly.
    """
    if path.suffix.lower() == ".pt":
        raw = torch.load(str(path), map_location="cpu", weights_only=False)
        data = raw if isinstance(raw, dict) else {"obs": raw}
    else:
        with np.load(path, allow_pickle=False) as z:
            data = {k: z[k] for k in z.files}

    def _fit_dim(arr: np.ndarray, target_d: int) -> np.ndarray:
        arr = np.asarray(arr, dtype=np.float32)
        if arr.ndim == 1:
            arr = arr[None, :]
        if arr.shape[-1] == target_d:
            return arr
        if arr.shape[-1] > target_d:
            return arr[..., :target_d]
        pad = np.zeros((*arr.shape[:-1], target_d - arr.shape[-1]), dtype=np.float32)
        return np.concatenate([arr, pad], axis=-1)

    if "transitions" in data:
        pairs = _fit_dim(np.asarray(data["transitions"], dtype=np.float32), 2 * obs_dim)
    else:
        seq_key = next((k for k in ("obs", "states", "qpos") if k in data), None)
        if seq_key is None:
            raise ValueError(f"{path}: expected 'transitions', 'obs', 'states', or 'qpos' key")
        seq = _fit_dim(np.asarray(data[seq_key], dtype=np.float32), obs_dim)
        if seq.shape[0] < 2:
            raise ValueError(f"{path}: need at least 2 frames to form transition pairs")
        pairs = np.concatenate([seq[:-1], seq[1:]], axis=-1)

    if not np.isfinite(pairs).all():
        raise ValueError(f"{path}: reference motion transitions contain NaN/Inf")
    return torch.from_numpy(np.ascontiguousarray(pairs)).to(device=device, dtype=torch.float32)


class AmpDiscriminator(nn.Module):
    """2-layer MLP AMP style discriminator with gradient penalty (Peng et al. / LocoMuJoCo)."""

    def __init__(
        self,
        obs_dim: int,
        hidden: tuple[int, int] = (256, 128),
        *,
        lr: float = 1e-4,
        grad_penalty: float = 5.0,
        weight_decay: float = 1e-4,
    ):
        super().__init__()
        self.obs_dim = int(obs_dim)
        self.grad_penalty = float(grad_penalty)
        self.net = nn.Sequential(
            nn.Linear(2 * self.obs_dim, hidden[0]),
            nn.ELU(),
            nn.Linear(hidden[0], hidden[1]),
            nn.ELU(),
            nn.Linear(hidden[1], 1),
        )
        self.opt = torch.optim.Adam(self.parameters(), lr=float(lr), weight_decay=float(weight_decay))

    def forward(self, transitions: torch.Tensor) -> torch.Tensor:
        return self.net(transitions).squeeze(-1)

    @torch.no_grad()
    def style_reward(self, obs_t: torch.Tensor, obs_next: torch.Tensor) -> torch.Tensor:
        """Bounded [0, 1] AMP style reward: max(0, 1 - 0.25 * (D(s, s') - 1)^2)."""
        self.eval()
        pairs = torch.cat([obs_t, obs_next], dim=-1)
        logits = self.forward(pairs)
        return torch.clamp(1.0 - 0.25 * (logits - 1.0) ** 2, min=0.0, max=1.0)

    def update(
        self,
        policy_pairs: torch.Tensor | tuple[torch.Tensor, torch.Tensor],
        expert_bank: torch.Tensor,
        *,
        batch_size: int = 256,
        gp_batch_size: int = 64,
        steps: int = 1,
    ) -> dict[str, float]:
        """Train discriminator on policy vs expert transitions with gradient penalty on expert samples.

        Accepts either pre-paired `(N, 2*obs_dim)` policy transitions or a `(s_t, s_next)` tuple so
        large GPU rollouts avoid allocating a full `(N, 2*obs_dim)` copy just to sample `batch_size` rows.
        Accumulates metrics on-device to avoid per-step CUDA-CPU syncs.
        """
        self.train()
        if isinstance(policy_pairs, tuple):
            s_t, s_next = policy_pairs
            n_pol = s_t.shape[0]
            pol_dev = s_t.device
        else:
            s_t = s_next = None
            n_pol = policy_pairs.shape[0]
            pol_dev = policy_pairs.device
        n_exp = expert_bank.shape[0]
        bs = max(1, min(int(batch_size), n_pol, n_exp))
        gp_bs = max(1, min(int(gp_batch_size), bs))
        n_steps = max(1, int(steps))

        loss_acc = torch.zeros((), device=pol_dev)
        gp_acc = torch.zeros((), device=pol_dev)
        exp_acc = torch.zeros((), device=pol_dev)
        pol_acc = torch.zeros((), device=pol_dev)

        for _ in range(n_steps):
            p_idx = torch.randint(0, n_pol, (bs,), device=pol_dev)
            e_idx = torch.randint(0, n_exp, (bs,), device=expert_bank.device)
            if s_t is not None and s_next is not None:
                pol_x = torch.cat([s_t[p_idx], s_next[p_idx]], dim=-1).detach()
            else:
                pol_x = policy_pairs[p_idx].detach()
            exp_x = expert_bank[e_idx].detach()

            if self.grad_penalty > 0.0 and gp_bs < bs:
                exp_gp = exp_x[:gp_bs].requires_grad_(True)
                exp_rest = exp_x[gp_bs:]
                exp_d_gp = self.forward(exp_gp)
                exp_d = torch.cat([exp_d_gp, self.forward(exp_rest)], dim=0)
                grad = torch.autograd.grad(
                    outputs=exp_d_gp.sum(),
                    inputs=exp_gp,
                    create_graph=True,
                    retain_graph=True,
                    only_inputs=True,
                )[0]
                gp = (grad.pow(2).sum(dim=-1)).mean()
            elif self.grad_penalty > 0.0:
                exp_x = exp_x.requires_grad_(True)
                exp_d = self.forward(exp_x)
                grad = torch.autograd.grad(
                    outputs=exp_d.sum(),
                    inputs=exp_x,
                    create_graph=True,
                    retain_graph=True,
                    only_inputs=True,
                )[0]
                gp = (grad.pow(2).sum(dim=-1)).mean()
            else:
                exp_d = self.forward(exp_x)
                gp = torch.zeros((), device=pol_dev)

            pol_d = self.forward(pol_x)
            loss_exp = 0.5 * ((exp_d - 1.0) ** 2).mean()
            loss_pol = 0.5 * ((pol_d + 1.0) ** 2).mean()
            loss = loss_exp + loss_pol + self.grad_penalty * gp

            self.opt.zero_grad(set_to_none=True)
            loss.backward()
            nn.utils.clip_grad_norm_(self.parameters(), 1.0)
            self.opt.step()

            with torch.no_grad():
                loss_acc += loss.detach()
                gp_acc += gp.detach()
                exp_acc += (exp_d.detach() > 0.0).float().mean()
                pol_acc += (pol_d.detach() < 0.0).float().mean()

        vals = torch.stack([loss_acc, gp_acc, exp_acc, pol_acc]).div_(float(n_steps)).tolist()
        return {
            "amp_loss": round(float(vals[0]), 5),
            "amp_gp": round(float(vals[1]), 5),
            "amp_exp_acc": round(float(vals[2]), 4),
            "amp_pol_acc": round(float(vals[3]), 4),
        }


def selftest() -> int:
    torch.manual_seed(0)
    dev = torch.device("cpu")
    obs_dim = 16
    expert = torch.randn(128, 2 * obs_dim, device=dev) * 0.2 + 1.0
    policy = torch.randn(128, 2 * obs_dim, device=dev) * 0.2 - 1.0
    disc = AmpDiscriminator(obs_dim, hidden=(64, 32), lr=5e-3, grad_penalty=1.0).to(dev)
    stats = {}
    for _ in range(15):
        stats = disc.update(policy, expert, batch_size=64, steps=2)
    r_exp = disc.style_reward(expert[:, :obs_dim], expert[:, obs_dim:])
    r_pol = disc.style_reward(policy[:, :obs_dim], policy[:, obs_dim:])
    assert torch.isfinite(r_exp).all() and torch.isfinite(r_pol).all()
    assert float(r_exp.mean()) > float(r_pol.mean()) + 0.2
    assert stats["amp_exp_acc"] >= 0.8 and stats["amp_pol_acc"] >= 0.8
    # Verify task-aware auto-synthesis differs meaningfully between balance and locomotion skills.
    base_o = torch.zeros(32, obs_dim, device=dev)
    bank_stand = synthesize_auto_amp_bank(base_o, "stand", obs_dim, num_transitions=64)
    bank_walk = synthesize_auto_amp_bank(base_o, "walk", obs_dim, num_transitions=64)
    assert bank_stand.shape == (64, 2 * obs_dim) and bank_walk.shape == (64, 2 * obs_dim)
    assert float(bank_walk[:, :4].std()) > float(bank_stand[:, :4].std()) * 3.0
    print(
        f"AMP STYLE SELFTEST OK (exp_rew={float(r_exp.mean()):.3f} > pol_rew={float(r_pol.mean()):.3f}, "
        f"acc={stats['amp_exp_acc']:.2f}/{stats['amp_pol_acc']:.2f})"
    )
    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args(argv)
    if a.selftest:
        return selftest()
    ap.error("pass --selftest or import amp_style from unite_train.py")
    return 2


if __name__ == "__main__":
    sys.exit(main())
