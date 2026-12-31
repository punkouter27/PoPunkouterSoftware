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
        policy_pairs: torch.Tensor,
        expert_bank: torch.Tensor,
        *,
        batch_size: int = 256,
        steps: int = 2,
    ) -> dict[str, float]:
        """Train discriminator on policy vs expert transitions with gradient penalty on expert samples."""
        self.train()
        n_pol = policy_pairs.shape[0]
        n_exp = expert_bank.shape[0]
        bs = max(1, min(int(batch_size), n_pol, n_exp))
        loss_tot = gp_tot = exp_acc_tot = pol_acc_tot = 0.0

        for _ in range(max(1, int(steps))):
            p_idx = torch.randint(0, n_pol, (bs,), device=policy_pairs.device)
            e_idx = torch.randint(0, n_exp, (bs,), device=expert_bank.device)
            pol_x = policy_pairs[p_idx].detach()
            exp_x = expert_bank[e_idx].detach().requires_grad_(True)

            exp_d = self.forward(exp_x)
            pol_d = self.forward(pol_x)
            loss_exp = 0.5 * ((exp_d - 1.0) ** 2).mean()
            loss_pol = 0.5 * ((pol_d + 1.0) ** 2).mean()

            grad = torch.autograd.grad(
                outputs=exp_d.sum(),
                inputs=exp_x,
                create_graph=True,
                retain_graph=True,
                only_inputs=True,
            )[0]
            gp = (grad.pow(2).sum(dim=-1)).mean()
            loss = loss_exp + loss_pol + self.grad_penalty * gp

            self.opt.zero_grad(set_to_none=True)
            loss.backward()
            nn.utils.clip_grad_norm_(self.parameters(), 1.0)
            self.opt.step()

            loss_tot += float(loss.item())
            gp_tot += float(gp.item())
            exp_acc_tot += float((exp_d.detach() > 0.0).float().mean().item())
            pol_acc_tot += float((pol_d.detach() < 0.0).float().mean().item())

        n = float(max(1, int(steps)))
        return {
            "amp_loss": round(loss_tot / n, 5),
            "amp_gp": round(gp_tot / n, 5),
            "amp_exp_acc": round(exp_acc_tot / n, 4),
            "amp_pol_acc": round(pol_acc_tot / n, 4),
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
