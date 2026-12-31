# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "torch>=2.14.1",
# ]
# ///
"""Composable MuJoCo-Warp 4.x Manager Primitives (Item #14).

MJLab / MuJoCo-Playground style decoupled registries for Rewards, Terminations, Curricula,
and branchless Events. Every hot-path method operates purely on preallocated GPU/torch
tensors with zero host-device syncs (no `.item()`, `.tolist()`, `.cpu()`, or `.nonzero()`).

    python unite/tools/warp_managers.py --selftest
"""

from __future__ import annotations

import argparse
import sys
from collections.abc import Callable
from dataclasses import dataclass, field
from typing import Any


@dataclass
class TermSpec:
    """Declarative term definition for Reward / Termination / Event managers."""

    name: str
    fn: Callable[[dict[str, Any]], Any]
    weight: float = 1.0
    enabled: bool = True
    clamp_non_finite: bool = True
    meta: dict[str, Any] = field(default_factory=dict)


class RewardManager:
    """Composable vectorized reward registry (zero CPU syncs inside compute())."""

    def __init__(self, terms: list[TermSpec] | None = None):
        self._terms: list[TermSpec] = []
        if terms:
            for t in terms:
                self.register(t)

    def register(self, spec: TermSpec) -> None:
        if any(t.name == spec.name for t in self._terms):
            raise ValueError(f"RewardManager: duplicate term '{spec.name}'")
        self._terms.append(spec)

    def set_weight(self, name: str, weight: float) -> None:
        for t in self._terms:
            if t.name == name:
                t.weight = float(weight)
                return
        raise KeyError(f"RewardManager: unknown term '{name}'")

    @property
    def names(self) -> list[str]:
        return [t.name for t in self._terms if t.enabled and t.weight != 0.0]

    def compute(self, state: dict[str, Any], *, n_envs: int, device, dtype=None) -> tuple[Any, dict[str, Any]]:
        """Return (total_reward (N,), per_term_weighted_dict) purely on `device`."""
        import torch

        dt = dtype or torch.float64
        total = torch.zeros(n_envs, dtype=dt, device=device)
        out: dict[str, Any] = {}
        for spec in self._terms:
            if not spec.enabled or spec.weight == 0.0:
                continue
            val = spec.fn(state)
            if not isinstance(val, torch.Tensor):
                val = torch.as_tensor(val, dtype=dt, device=device)
            elif val.dtype != dt or val.device != device:
                val = val.to(device=device, dtype=dt)
            if val.ndim == 0:
                val = val.expand(n_envs)
            if spec.clamp_non_finite:
                val = torch.nan_to_num(val, nan=0.0, posinf=0.0, neginf=0.0)
            weighted = val * spec.weight
            out[spec.name] = weighted
            total = total + weighted
        return total, out


class TerminationManager:
    """Composable vectorized boolean termination & truncation registry."""

    def __init__(self, terms: list[TermSpec] | None = None):
        self._terms: list[TermSpec] = []
        if terms:
            for t in terms:
                self.register(t)

    def register(self, spec: TermSpec) -> None:
        if any(t.name == spec.name for t in self._terms):
            raise ValueError(f"TerminationManager: duplicate term '{spec.name}'")
        self._terms.append(spec)

    def compute(self, state: dict[str, Any], *, n_envs: int, device) -> tuple[Any, dict[str, Any]]:
        """Return (any_terminated (N,) bool, per_reason_bool_dict) purely on `device`."""
        import torch

        any_done = torch.zeros(n_envs, dtype=torch.bool, device=device)
        reasons: dict[str, Any] = {}
        for spec in self._terms:
            if not spec.enabled:
                continue
            flag = spec.fn(state)
            if not isinstance(flag, torch.Tensor):
                flag = torch.as_tensor(flag, dtype=torch.bool, device=device)
            elif flag.dtype != torch.bool or flag.device != device:
                flag = flag.to(device=device, dtype=torch.bool)
            if flag.ndim == 0:
                flag = flag.expand(n_envs)
            reasons[spec.name] = flag
            any_done = any_done | flag
        return any_done, reasons


@dataclass
class CurriculumStage:
    name: str
    start_step: int
    end_step: int
    start_val: float
    end_val: float


class CurriculumManager:
    """Declarative piecewise-linear step/metric curriculum (DR scale, push hardening, terrain tier)."""

    def __init__(self, stages: dict[str, CurriculumStage] | None = None):
        self.stages: dict[str, CurriculumStage] = dict(stages or {})

    def add(self, name: str, start_step: int, end_step: int, start_val: float, end_val: float) -> None:
        self.stages[name] = CurriculumStage(name, int(start_step), int(end_step), float(start_val), float(end_val))

    def value(self, name: str, step: int) -> float:
        st = self.stages[name]
        if step <= st.start_step or st.end_step <= st.start_step:
            return st.start_val
        if step >= st.end_step:
            return st.end_val
        frac = (step - st.start_step) / float(st.end_step - st.start_step)
        return st.start_val + frac * (st.end_val - st.start_val)

    def snapshot(self, step: int) -> dict[str, float]:
        return {name: round(self.value(name, step), 6) for name in self.stages}


class EventManager:
    """Branchless mask-based interval / reset event hooks (CUDA-graph safe)."""

    def __init__(self) -> None:
        self._hooks: list[tuple[str, Callable[[dict[str, Any], Any], None]]] = []

    def register(self, name: str, fn: Callable[[dict[str, Any], Any], None]) -> None:
        self._hooks.append((name, fn))

    def apply(self, state: dict[str, Any], active_mask: Any) -> None:
        for _, fn in self._hooks:
            fn(state, active_mask)


def selftest() -> int:
    import torch

    dev = torch.device("cpu")
    n = 16
    st = {
        "upright": torch.linspace(0.5, 1.0, n, dtype=torch.float64),
        "bad": torch.tensor([float("nan")] + [1.0] * (n - 1), dtype=torch.float64),
        "z": torch.linspace(0.1, 0.9, n, dtype=torch.float64),
        "qvel": torch.zeros(n, 3, dtype=torch.float64),
    }
    rm = RewardManager(
        [
            TermSpec("upright", lambda s: s["upright"], weight=2.0),
            TermSpec("safe_nan", lambda s: s["bad"], weight=-1.0),
        ]
    )
    tot, terms = rm.compute(st, n_envs=n, device=dev)
    assert tot.shape == (n,) and torch.isfinite(tot).all()
    assert float(terms["safe_nan"][0]) == 0.0

    tm = TerminationManager([TermSpec("low_z", lambda s: s["z"] < 0.3)])
    done, reasons = tm.compute(st, n_envs=n, device=dev)
    assert done.dtype == torch.bool and int(done.sum()) == int((st["z"] < 0.3).sum())
    assert "low_z" in reasons

    cm = CurriculumManager()
    cm.add("dr_scale", 0, 1000, 0.0, 1.0)
    assert abs(cm.value("dr_scale", 500) - 0.5) < 1e-9
    assert cm.value("dr_scale", 2000) == 1.0

    em = EventManager()
    em.register("push_x", lambda s, m: s["qvel"][:, 0].add_(m.double() * 0.5))
    mask = torch.arange(n) % 2 == 0
    em.apply(st, mask)
    assert float(st["qvel"][0, 0]) == 0.5 and float(st["qvel"][1, 0]) == 0.0

    print("WARP MANAGERS SELFTEST OK (Reward, Termination, Curriculum, Event)")
    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args(argv)
    if a.selftest:
        return selftest()
    ap.error("pass --selftest or import warp_managers from a Warp env")
    return 2


if __name__ == "__main__":
    sys.exit(main())
