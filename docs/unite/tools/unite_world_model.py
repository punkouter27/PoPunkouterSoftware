# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "numpy==2.5.5",
#   "torch>=2.5.0",
# ]
# ///
"""SuperMimic differentiable world model + SHAC analytic BPTT for UNITE (PoPunkouterSoftware/docs/unite).

Learns one shared differentiable residual dynamics surrogate per UNITE creature (`unitree_r1_a5`, `worm3`, ...)
from MuJoCo / MuJoCo Warp rollout transitions, then runs Short-Horizon Actor-Critic (SHAC) backpropagation-through-
time over H imagined steps with SuperMimic soft termination weights `c_{t+1} = c_t * (1 - sigmoid(fall_logit_t))`
and direct obs-only critic bootstrapping (no EMA target network).

A trained world model (`world_model.pt`) pins `creature`, `morphology_sha256`, `physics_sha256`, `n_obs`, and `n_act`,
so one dynamics model trained on `unitree_r1_a5` can be reused across any `unitree_r1_a5` skill via `--wm-load`.
All normalisation stays inside the world model during training; the exported policy ONNX remains a plain UNITE MLP
(RULES.md R9).

    python unite_world_model.py --selftest
"""

from __future__ import annotations

import argparse
import sys
import tempfile
from collections.abc import Callable
from pathlib import Path

import numpy as np
import torch
import torch.nn as nn


class RunningMeanStd(nn.Module):
    """Online diagonal mean/variance normaliser (stored in state_dict for world-model persistence)."""

    def __init__(self, shape: int, eps: float = 1e-4):
        super().__init__()
        self.register_buffer("mean", torch.zeros(shape, dtype=torch.float32))
        self.register_buffer("var", torch.ones(shape, dtype=torch.float32))
        self.register_buffer("count", torch.tensor(eps, dtype=torch.float64))

    @torch.no_grad()
    def update(self, x: torch.Tensor) -> None:
        if x.numel() == 0:
            return
        xf = x.detach().to(device=self.mean.device, dtype=torch.float64)
        if xf.ndim == 1:
            xf = xf.unsqueeze(0)
        b_cnt = float(xf.shape[0])
        b_mean = xf.mean(dim=0)
        b_var = xf.var(dim=0, unbiased=False)
        delta = b_mean - self.mean.to(torch.float64)
        tot = self.count + b_cnt
        new_mean = self.mean.to(torch.float64) + delta * (b_cnt / tot)
        m_a = self.var.to(torch.float64) * self.count
        m_b = b_var * b_cnt
        m2 = m_a + m_b + delta.pow(2) * (self.count * b_cnt / tot)
        self.mean.copy_(new_mean.to(torch.float32))
        self.var.copy_((m2 / tot).clamp(min=1e-6).to(torch.float32))
        self.count.copy_(tot)

    def normalize(self, x: torch.Tensor, clip: float = 10.0) -> torch.Tensor:
        out = (x - self.mean) / torch.sqrt(self.var + 1e-6)
        return out.clamp(-clip, clip) if clip > 0 else out


def _median_sample_weights(per_sample: torch.Tensor, mult: float) -> torch.Tensor:
    """Down-weight outlier contact transitions above `mult * median(loss)` without dropping gradients."""
    if mult <= 0.0 or per_sample.numel() < 4:
        return torch.ones_like(per_sample)
    med = torch.median(per_sample.detach()).clamp(min=1e-6)
    cap = float(mult) * med
    return torch.clamp(cap / per_sample.detach().clamp(min=1e-6), max=1.0)


def _build_mlp(in_dim: int, hidden: tuple[int, ...], out_dim: int) -> nn.Sequential:
    layers: list[nn.Module] = []
    d = in_dim
    for h in hidden:
        layers += [nn.Linear(d, h), nn.ELU()]
        d = h
    layers.append(nn.Linear(d, out_dim))
    return nn.Sequential(*layers)


class UniteWorldModel(nn.Module):
    """Differentiable residual dynamics surrogate: (obs_t, act_t) -> (obs_{t+1}, rew_t, fall_logit_t)."""

    def __init__(self, n_obs: int, n_act: int, hidden: tuple[int, ...] = (256, 256)):
        super().__init__()
        self.n_obs = int(n_obs)
        self.n_act = int(n_act)
        self.hidden = tuple(int(h) for h in hidden)
        self.in_rms = RunningMeanStd(self.n_obs + self.n_act)
        self.delta_rms = RunningMeanStd(self.n_obs)
        trunk_layers: list[nn.Module] = []
        d = self.n_obs + self.n_act
        for h in self.hidden:
            trunk_layers += [nn.Linear(d, h), nn.ELU()]
            d = h
        self.trunk = nn.Sequential(*trunk_layers)
        self.delta_head = nn.Linear(d, self.n_obs)
        self.reward_head = nn.Linear(d, 1)
        self.fall_head = nn.Linear(d, 1)

    def forward(
        self, obs: torch.Tensor, act: torch.Tensor
    ) -> tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        x = self.in_rms.normalize(torch.cat([obs, act], dim=-1), clip=10.0)
        h = self.trunk(x)
        delta_n = self.delta_head(h)
        delta = delta_n * torch.sqrt(self.delta_rms.var + 1e-6) + self.delta_rms.mean
        rew = self.reward_head(h).squeeze(-1)
        fall_logit = self.fall_head(h).squeeze(-1)
        return obs + delta, rew, fall_logit


class UniteImaginedCritic(nn.Module):
    """Obs-only critic V_img(obs) for SHAC terminal bootstrapping (no EMA target network, per SuperMimic)."""

    def __init__(self, n_obs: int, hidden: tuple[int, ...] = (256, 128)):
        super().__init__()
        self.n_obs = int(n_obs)
        self.net = _build_mlp(self.n_obs, hidden, 1)

    def forward(self, obs: torch.Tensor) -> torch.Tensor:
        return self.net(obs).squeeze(-1)


def imagine_rollout_diff(
    world_model: UniteWorldModel,
    actor_fn: Callable[[torch.Tensor], torch.Tensor],
    init_obs: torch.Tensor,
    horizon: int = 8,
    rew_clip: float = 10.0,
) -> dict[str, torch.Tensor]:
    """Differentiable H-step imagined rollout through UniteWorldModel with soft survival weights."""
    B = init_obs.shape[0]
    obs = init_obs
    surv = torch.ones((B,), device=init_obs.device, dtype=init_obs.dtype)
    states_list: list[torch.Tensor] = []
    rewards_list: list[torch.Tensor] = []
    falls_list: list[torch.Tensor] = []
    surv_list: list[torch.Tensor] = []

    for _ in range(max(1, int(horizon))):
        act = actor_fn(obs)
        nxt_obs, rew, fall_logit = world_model(obs, act)
        fall_p = torch.sigmoid(fall_logit)
        surv_list.append(surv)
        states_list.append(nxt_obs)
        rewards_list.append(rew.clamp(-rew_clip, rew_clip))
        falls_list.append(fall_p)
        surv = surv * (1.0 - fall_p).clamp(0.0, 1.0)
        obs = nxt_obs

    return {
        "states": torch.stack(states_list, dim=0),
        "rewards": torch.stack(rewards_list, dim=0),
        "fall_prob": torch.stack(falls_list, dim=0),
        "survival": torch.stack(surv_list, dim=0),
        "final_survival": surv,
        "final_obs": obs,
    }


def shac_imagined_return(
    rewards: torch.Tensor,
    survival: torch.Tensor,
    final_survival: torch.Tensor,
    final_value: torch.Tensor,
    gamma: float = 0.99,
) -> torch.Tensor:
    """SuperMimic SHAC objective: sum_{t=0}^{H-1} gamma^t c_t r_t + gamma^H c_H V_img(o_H)."""
    H = rewards.shape[0]
    gammas = torch.pow(
        torch.tensor(gamma, device=rewards.device, dtype=rewards.dtype),
        torch.arange(H, device=rewards.device, dtype=rewards.dtype),
    ).view(H, 1)
    return (gammas * survival * rewards).sum(dim=0) + (gamma**H) * final_survival * final_value


class UniteSHACTrainer:
    """Joint online world-model + SHAC BPTT booster for `unite_train.py` (CPU or Warp GPU)."""

    def __init__(
        self,
        n_obs: int,
        n_act: int,
        device: torch.device | str = "cpu",
        hidden: tuple[int, ...] = (256, 256),
        capacity: int = 131_072,
        horizon: int = 8,
        branches: int = 256,
        coef: float = 0.25,
        wm_steps: int = 4,
        wm_lr: float = 1e-3,
        critic_lr: float = 1e-3,
        median_clip: float = 5.0,
        meta: dict[str, object] | None = None,
    ):
        self.n_obs = int(n_obs)
        self.n_act = int(n_act)
        self.device = torch.device(device)
        self.capacity = max(256, int(capacity))
        self.horizon = max(1, int(horizon))
        self.branches = max(8, int(branches))
        self.coef = float(coef)
        self.wm_steps = max(1, int(wm_steps))
        self.median_clip = float(median_clip)
        self.meta = dict(meta or {})

        self.world_model = UniteWorldModel(self.n_obs, self.n_act, hidden=hidden).to(self.device)
        self.imagined_critic = UniteImaginedCritic(self.n_obs).to(self.device)
        self.opt_wm = torch.optim.Adam(self.world_model.parameters(), lr=wm_lr)
        self.opt_crit = torch.optim.Adam(self.imagined_critic.parameters(), lr=critic_lr)

        self.buf_s = torch.zeros((self.capacity, self.n_obs), dtype=torch.float32, device=self.device)
        self.buf_a = torch.zeros((self.capacity, self.n_act), dtype=torch.float32, device=self.device)
        self.buf_ns = torch.zeros((self.capacity, self.n_obs), dtype=torch.float32, device=self.device)
        self.buf_r = torch.zeros((self.capacity,), dtype=torch.float32, device=self.device)
        self.buf_f = torch.zeros((self.capacity,), dtype=torch.float32, device=self.device)
        self.buf_pos = 0
        self.buf_n = 0

    @torch.no_grad()
    def observe(
        self,
        obs: torch.Tensor,
        act: torch.Tensor,
        next_obs: torch.Tensor,
        rew: torch.Tensor,
        done: torch.Tensor,
        max_take: int = 4096,
    ) -> None:
        """Append real simulator transitions (policy obs slice only) to the replay ring buffer."""
        n = int(obs.shape[0])
        if n == 0:
            return
        take = min(n, int(max_take))
        if n > take:
            idx = torch.randperm(n, device=obs.device)[:take]
            s, a, ns, r, f = obs[idx, : self.n_obs], act[idx], next_obs[idx, : self.n_obs], rew[idx], done[idx]
        else:
            s, a, ns, r, f = obs[:, : self.n_obs], act, next_obs[:, : self.n_obs], rew, done
        s = s.detach().to(device=self.device, dtype=torch.float32)
        a = a.detach().to(device=self.device, dtype=torch.float32)
        ns = ns.detach().to(device=self.device, dtype=torch.float32)
        r = r.detach().to(device=self.device, dtype=torch.float32)
        f = f.detach().to(device=self.device, dtype=torch.float32)

        self.world_model.in_rms.update(torch.cat([s, a], dim=-1))
        self.world_model.delta_rms.update(ns - s)

        end = self.buf_pos + take
        if end <= self.capacity:
            sl = slice(self.buf_pos, end)
            self.buf_s[sl], self.buf_a[sl], self.buf_ns[sl] = s, a, ns
            self.buf_r[sl], self.buf_f[sl] = r, f
        else:
            first = self.capacity - self.buf_pos
            rem = take - first
            self.buf_s[self.buf_pos :], self.buf_a[self.buf_pos :], self.buf_ns[self.buf_pos :] = (
                s[:first],
                a[:first],
                ns[:first],
            )
            self.buf_r[self.buf_pos :], self.buf_f[self.buf_pos :] = r[:first], f[:first]
            self.buf_s[:rem], self.buf_a[:rem], self.buf_ns[:rem] = s[first:], a[first:], ns[first:]
            self.buf_r[:rem], self.buf_f[:rem] = r[first:], f[first:]
        self.buf_pos = end % self.capacity
        self.buf_n = min(self.capacity, self.buf_n + take)

    def fit_world_model(self, steps: int | None = None, batch_size: int = 512) -> float:
        """Fit UniteWorldModel on buffered simulator transitions with median-relative outlier weighting."""
        if self.buf_n < 16:
            return 0.0
        n_steps = max(1, int(steps if steps is not None else self.wm_steps))
        bs = min(int(batch_size), self.buf_n)
        loss_sum = 0.0
        for _ in range(n_steps):
            idx = torch.randint(0, self.buf_n, (bs,), device=self.device)
            pred_ns, pred_r, fall_logit = self.world_model(self.buf_s[idx], self.buf_a[idx])
            s_err = (pred_ns - self.buf_ns[idx]).pow(2).mean(dim=-1)
            r_err = (pred_r - self.buf_r[idx]).pow(2)
            f_err = nn.functional.binary_cross_entropy_with_logits(fall_logit, self.buf_f[idx], reduction="none")
            per_sample = s_err + 0.25 * r_err + 0.1 * f_err
            per_sample = per_sample * _median_sample_weights(per_sample, self.median_clip)
            loss = per_sample.mean()
            if torch.isfinite(loss):
                self.opt_wm.zero_grad(set_to_none=True)
                loss.backward()
                torch.nn.utils.clip_grad_norm_(self.world_model.parameters(), 1.0)
                self.opt_wm.step()
                loss_sum += float(loss.detach().item())
        return loss_sum / n_steps

    def fit_imagined_critic(
        self, obs: torch.Tensor, returns: torch.Tensor, epochs: int = 2, batch_size: int = 512
    ) -> float:
        """Fit the obs-only SHAC critic V_img(obs) directly on real rollout returns (no EMA target network)."""
        n = int(obs.shape[0])
        if n < 8:
            return 0.0
        o = obs[:, : self.n_obs].detach().to(device=self.device, dtype=torch.float32)
        ret = returns.detach().to(device=self.device, dtype=torch.float32).clamp(-200.0, 200.0)
        bs = min(int(batch_size), n)
        loss_sum, count = 0.0, 0
        for _ in range(max(1, int(epochs))):
            perm = torch.randperm(n, device=self.device)
            for start in range(0, n, bs):
                idx = perm[start : start + bs]
                pred = self.imagined_critic(o[idx])
                loss = (pred - ret[idx]).pow(2).mean()
                if torch.isfinite(loss):
                    self.opt_crit.zero_grad(set_to_none=True)
                    loss.backward()
                    torch.nn.utils.clip_grad_norm_(self.imagined_critic.parameters(), 1.0)
                    self.opt_crit.step()
                    loss_sum += float(loss.detach().item())
                    count += 1
        return loss_sum / max(1, count)

    def shac_actor_step(
        self,
        actor: nn.Module,
        trainable_actor_params: list[nn.Parameter],
        opt_actor: torch.optim.Optimizer,
        gamma: float = 0.99,
        update_actor: bool = True,
    ) -> dict[str, float]:
        """Run H-step differentiable SHAC BPTT through the frozen world model into trainable actor parameters."""
        if self.buf_n < 16:
            return {"wm_loss": 0.0, "wm_shac_ret": 0.0, "wm_imag_fall": 0.0}
        wm_loss = self.fit_world_model()
        B = min(self.branches, self.buf_n)
        idx = torch.randint(0, self.buf_n, (B,), device=self.device)
        init_obs = self.buf_s[idx].detach()

        wm_req = [p.requires_grad for p in self.world_model.parameters()]
        crit_req = [p.requires_grad for p in self.imagined_critic.parameters()]
        for p in self.world_model.parameters():
            p.requires_grad_(False)
        for p in self.imagined_critic.parameters():
            p.requires_grad_(False)
        try:
            roll = imagine_rollout_diff(self.world_model, actor, init_obs, horizon=self.horizon)
            final_v = self.imagined_critic(roll["final_obs"]).clamp(-200.0, 200.0)
            shac_ret = shac_imagined_return(
                roll["rewards"],
                roll["survival"],
                roll["final_survival"],
                final_v,
                gamma=gamma,
            )
            shac_loss = -self.coef * shac_ret.mean()
            if update_actor and trainable_actor_params and torch.isfinite(shac_loss):
                opt_actor.zero_grad(set_to_none=True)
                shac_loss.backward()
                torch.nn.utils.clip_grad_norm_(trainable_actor_params, 1.0)
                opt_actor.step()
            return {
                "wm_loss": wm_loss,
                "wm_shac_ret": float(shac_ret.detach().mean().item()),
                "wm_imag_fall": float(roll["fall_prob"].detach().mean().item()),
            }
        finally:
            for p, req in zip(self.world_model.parameters(), wm_req, strict=True):
                p.requires_grad_(req)
            for p, req in zip(self.imagined_critic.parameters(), crit_req, strict=True):
                p.requires_grad_(req)

    def state_dict(self) -> dict[str, object]:
        return {
            "format": "unite_world_model_v1",
            "n_obs": self.n_obs,
            "n_act": self.n_act,
            "hidden": list(self.world_model.hidden),
            "meta": dict(self.meta),
            "world_model": self.world_model.state_dict(),
            "imagined_critic": self.imagined_critic.state_dict(),
            "opt_wm": self.opt_wm.state_dict(),
            "opt_crit": self.opt_crit.state_dict(),
        }

    def load_state_dict(
        self,
        sd: dict[str, object],
        *,
        load_critic: bool = True,
        expected_creature: str | None = None,
        expected_morphology_sha: str | None = None,
        expected_physics_sha: str | None = None,
    ) -> None:
        meta = dict(sd.get("meta") or {})  # type: ignore[arg-type]
        if expected_creature and meta.get("creature") and meta["creature"] != expected_creature:
            raise ValueError(f"world model creature {meta['creature']!r} != {expected_creature!r}")
        if (
            expected_morphology_sha
            and meta.get("morphology_sha256")
            and meta["morphology_sha256"] != expected_morphology_sha
        ):
            raise ValueError("world model morphology_sha256 mismatch (refusing mismatched creature body)")
        if expected_physics_sha and meta.get("physics_sha256") and meta["physics_sha256"] != expected_physics_sha:
            raise ValueError("world model physics_sha256 mismatch (refusing mismatched MuJoCo physics)")
        if int(sd["n_obs"]) != self.n_obs or int(sd["n_act"]) != self.n_act:  # type: ignore[arg-type]
            raise ValueError(
                f"world model shape ({sd['n_obs']}, {sd['n_act']}) != expected ({self.n_obs}, {self.n_act})"
            )
        self.world_model.load_state_dict(sd["world_model"])  # type: ignore[arg-type]
        if load_critic and "imagined_critic" in sd:
            self.imagined_critic.load_state_dict(sd["imagined_critic"])  # type: ignore[arg-type]
        if "opt_wm" in sd:
            try:
                self.opt_wm.load_state_dict(sd["opt_wm"])  # type: ignore[arg-type]
            except Exception:
                pass
        if load_critic and "opt_crit" in sd:
            try:
                self.opt_crit.load_state_dict(sd["opt_crit"])  # type: ignore[arg-type]
            except Exception:
                pass

    def save(self, path: Path) -> Path:
        path = Path(path)
        path.parent.mkdir(parents=True, exist_ok=True)
        tmp = path.with_suffix(path.suffix + ".tmp")
        torch.save(self.state_dict(), str(tmp))
        tmp.replace(path)
        return path

    def load_file(
        self,
        path: Path,
        *,
        load_critic: bool = False,
        expected_creature: str | None = None,
        expected_morphology_sha: str | None = None,
        expected_physics_sha: str | None = None,
    ) -> dict[str, object]:
        sd = torch.load(str(path), map_location=self.device, weights_only=False)
        self.load_state_dict(
            sd,
            load_critic=load_critic,
            expected_creature=expected_creature,
            expected_morphology_sha=expected_morphology_sha,
            expected_physics_sha=expected_physics_sha,
        )
        return dict(sd.get("meta") or {})


def selftest() -> int:
    torch.manual_seed(0)
    n_obs, n_act = 24, 6
    trainer = UniteSHACTrainer(
        n_obs,
        n_act,
        device="cpu",
        hidden=(64, 64),
        capacity=512,
        horizon=5,
        branches=32,
        coef=0.5,
        wm_steps=8,
        meta={"creature": "unitree_r1_a5", "morphology_sha256": "abc", "physics_sha256": "def"},
    )
    # Synthetic linear-ish stable dynamics: next_obs = 0.9 * obs + 0.2 * pad(act), rew = -||obs||^2
    s = torch.randn(256, n_obs)
    a = torch.randn(256, n_act)
    pad_a = torch.zeros_like(s)
    pad_a[:, :n_act] = a
    ns = 0.9 * s + 0.2 * pad_a
    r = -s.pow(2).mean(dim=-1)
    f = (s.abs().max(dim=-1).values > 3.5).float()
    trainer.observe(s, a, ns, r, f)

    l0 = trainer.fit_world_model(steps=1, batch_size=64)
    l1 = trainer.fit_world_model(steps=25, batch_size=64)
    assert np.isfinite(l0) and np.isfinite(l1) and l1 < l0, (l0, l1)

    c_loss = trainer.fit_imagined_critic(s, r * 5.0, epochs=4, batch_size=64)
    assert np.isfinite(c_loss)

    actor = _build_mlp(n_obs, (64, 64), n_act)
    w_before = actor[0].weight.detach().clone()
    opt_a = torch.optim.Adam(actor.parameters(), lr=1e-2)
    stats = trainer.shac_actor_step(actor, list(actor.parameters()), opt_a, gamma=0.99)
    assert all(np.isfinite(v) for v in stats.values()), stats
    assert not torch.allclose(actor[0].weight.detach(), w_before), "SHAC step did not update actor weights"

    with tempfile.TemporaryDirectory() as tmp:
        wm_path = Path(tmp) / "world_model.pt"
        trainer.save(wm_path)
        t2 = UniteSHACTrainer(n_obs, n_act, device="cpu", hidden=(64, 64))
        t2.load_file(wm_path, expected_creature="unitree_r1_a5", expected_morphology_sha="abc")
        with torch.no_grad():
            o1 = trainer.world_model(s[:4], a[:4])
            o2 = t2.world_model(s[:4], a[:4])
        for x1, x2 in zip(o1, o2, strict=True):
            assert torch.allclose(x1, x2, atol=1e-6)
        try:
            t2.load_file(wm_path, expected_creature="worm3")
        except ValueError:
            pass
        else:
            raise AssertionError("expected ValueError on mismatched creature")
    print("UNITE_WORLD_MODEL SELFTEST OK (dynamics fit -> imagined critic -> SHAC BPTT -> save/load hash check)")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description="UNITE SuperMimic differentiable world model + SHAC")
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args()
    if a.selftest:
        return selftest()
    ap.print_help()
    return 0


if __name__ == "__main__":
    sys.exit(main())
