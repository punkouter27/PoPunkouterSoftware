# /// script
# requires-python = "==3.12.*"
# dependencies = [
#   "numpy==2.5.5",
#   "onnx==1.23.2",
#   "onnxruntime==1.32.0",
#   "torch>=2.14.1",
# ]
# ///
"""Reusable GPC Discrete Latent Motion Prior + PEFT (LoRA) Per-App Skill Adapters (Item #8).

Modeled on ProtoMotions' FSQ discrete latent prior + PEFT adapter module:
  1. `FSQQuantizer` & `GpcMotionPrior`: compact Finite Scalar Quantization discrete latent prior
     trained once on core whole-body motion data (zero codebook collapse).
  2. `LoRALinear` + `inject_peft_adapters(actor, rank, alpha)`: freezes base actor layers and
     trains only tiny zero-initialized low-rank skill adapters per app (`PoBoxUnreal`,
     `PoBasketballUnreal`, `PoSlapUnreal`, `PoOlympicUnreal`, `PoHillKingUnreal`, `PoRaceUnreal`).
  3. `merge_peft_adapters(actor)`: folds trained adapters directly back into plain `nn.Linear`
     weights before ONNX export so UE 5.8 NNE CPU, browser MuJoCo WASM, and `PoRobotTrain` run a
     standard plain-MLP graph with zero extra ops and <1e-6 parity.

    python unite/tools/peft_adapters.py --selftest
"""

from __future__ import annotations

import argparse
import copy
import math
import sys
import tempfile
from pathlib import Path

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F


class FSQQuantizer(nn.Module):
    """Finite Scalar Quantization (Mentzer et al. / ProtoMotions GPC) with straight-through gradients."""

    def __init__(self, levels: tuple[int, ...] = (8, 5, 5, 5)):
        super().__init__()
        self.levels = tuple(int(v) for v in levels)
        self.register_buffer("_levels", torch.tensor(self.levels, dtype=torch.float32))
        self.register_buffer("_half", (self._levels - 1.0) * 0.5)

    @property
    def dim(self) -> int:
        return len(self.levels)

    def forward(self, z: torch.Tensor) -> torch.Tensor:
        bounded = torch.tanh(z) * self._half
        quantized = torch.round(bounded)
        # Straight-through estimator preserves smooth gradients through quantization
        st = bounded + (quantized - bounded).detach()
        return st / self._half.clamp_min(1.0)


class GpcMotionPrior(nn.Module):
    """Compact whole-body motion prior with FSQ discrete latent bottleneck."""

    def __init__(
        self,
        n_obs: int,
        n_act: int,
        *,
        levels: tuple[int, ...] = (8, 5, 5, 5),
        hidden: tuple[int, int] = (256, 128),
    ):
        super().__init__()
        self.n_obs = int(n_obs)
        self.n_act = int(n_act)
        self.fsq = FSQQuantizer(levels)
        self.encoder = nn.Sequential(
            nn.Linear(self.n_obs, hidden[0]),
            nn.ELU(),
            nn.Linear(hidden[0], self.fsq.dim),
        )
        self.decoder = nn.Sequential(
            nn.Linear(self.n_obs + self.fsq.dim, hidden[0]),
            nn.ELU(),
            nn.Linear(hidden[0], hidden[1]),
            nn.ELU(),
            nn.Linear(hidden[1], self.n_act),
        )

    def forward(self, obs: torch.Tensor) -> torch.Tensor:
        code = self.fsq(self.encoder(obs))
        return self.decoder(torch.cat([obs, code], dim=-1))


class LoRALinear(nn.Module):
    """Frozen base nn.Linear + trainable zero-init low-rank adapter (folds cleanly back to nn.Linear)."""

    def __init__(self, base: nn.Linear, *, rank: int = 8, alpha: float = 16.0):
        super().__init__()
        if rank <= 0:
            raise ValueError(f"PEFT rank must be > 0, got {rank}")
        self.in_features = int(base.in_features)
        self.out_features = int(base.out_features)
        self.rank = int(rank)
        self.alpha = float(alpha)
        self.scaling = self.alpha / float(self.rank)

        self.base = base
        for p in self.base.parameters():
            p.requires_grad_(False)

        dev = base.weight.device
        dt = base.weight.dtype
        self.lora_a = nn.Parameter(torch.empty(self.rank, self.in_features, device=dev, dtype=dt))
        self.lora_b = nn.Parameter(torch.zeros(self.out_features, self.rank, device=dev, dtype=dt))
        nn.init.kaiming_uniform_(self.lora_a, a=math.sqrt(5))

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        if not torch.is_grad_enabled():
            eff_w = self.base.weight + (self.lora_b @ self.lora_a) * self.scaling
            return F.linear(x, eff_w, self.base.bias)
        return self.base(x) + F.linear(F.linear(x, self.lora_a), self.lora_b) * self.scaling

    def merge_to_linear(self) -> nn.Linear:
        """Fold adapter delta into a standard plain nn.Linear (zero extra ONNX ops)."""
        merged = nn.Linear(
            self.in_features,
            self.out_features,
            bias=self.base.bias is not None,
            device=self.base.weight.device,
            dtype=self.base.weight.dtype,
        )
        with torch.no_grad():
            delta = (self.lora_b @ self.lora_a) * self.scaling
            merged.weight.copy_(self.base.weight + delta)
            if self.base.bias is not None and merged.bias is not None:
                merged.bias.copy_(self.base.bias)
        return merged


def has_peft_adapters(module: nn.Module) -> bool:
    return any(isinstance(m, LoRALinear) for m in module.modules())


def inject_peft_adapters(module: nn.Module, *, rank: int = 8, alpha: float = 16.0) -> dict[str, int]:
    """Replace all nn.Linear submodules in-place with frozen-base LoRALinear adapters."""
    wrapped = 0
    for name, child in list(module.named_children()):
        if isinstance(child, LoRALinear):
            continue
        if isinstance(child, nn.Linear):
            setattr(module, name, LoRALinear(child, rank=rank, alpha=alpha))
            wrapped += 1
        else:
            sub = inject_peft_adapters(child, rank=rank, alpha=alpha)
            wrapped += sub["wrapped_layers"]
    trainable = sum(p.numel() for p in module.parameters() if p.requires_grad)
    total = sum(p.numel() for p in module.parameters())
    return {"wrapped_layers": wrapped, "trainable_params": trainable, "total_params": total}


def merge_peft_adapters(module: nn.Module, *, inplace: bool = False) -> nn.Module:
    """Fold all LoRALinear adapters back into standard nn.Linear modules for plain-MLP ONNX export."""
    target = module if inplace else copy.deepcopy(module)
    for name, child in list(target.named_children()):
        if isinstance(child, LoRALinear):
            setattr(target, name, child.merge_to_linear())
        else:
            merge_peft_adapters(child, inplace=True)
    return target


def selftest() -> int:
    import onnxruntime as ort

    torch.manual_seed(0)
    n_obs, n_act = 32, 12
    x = torch.randn(8, n_obs)

    # 1. GPC FSQ latent prior forward + STE backward
    prior = GpcMotionPrior(n_obs, n_act)
    y_prior = prior(x)
    assert y_prior.shape == (8, n_act) and torch.isfinite(y_prior).all()
    y_prior.pow(2).mean().backward()
    assert prior.encoder[0].weight.grad is not None

    # 2. PEFT LoRA injection starts bit-exact and freezes base weights
    actor = nn.Sequential(nn.Linear(n_obs, 64), nn.ELU(), nn.Linear(64, n_act))
    with torch.no_grad():
        base_out = actor(x).clone()
        base_w0 = actor[0].weight.clone()
    stats = inject_peft_adapters(actor, rank=4, alpha=8.0)
    assert stats["wrapped_layers"] == 2 and stats["trainable_params"] < stats["total_params"]
    with torch.no_grad():
        assert float((actor(x) - base_out).abs().max()) == 0.0

    # 3. Adapter fine-tuning step moves output while base weights remain frozen
    opt = torch.optim.Adam([p for p in actor.parameters() if p.requires_grad], lr=1e-2)
    for _ in range(5):
        loss = (actor(x) - 0.5).pow(2).mean()
        opt.zero_grad()
        loss.backward()
        opt.step()
    assert torch.allclose(actor[0].base.weight, base_w0)

    # 4. Merge back to plain nn.Linear + verify ONNX export parity < 1e-6
    actor.eval()
    merged = merge_peft_adapters(actor).eval()
    assert not has_peft_adapters(merged)
    with torch.no_grad():
        diff_pt = float((actor(x) - merged(x)).abs().max())
    assert diff_pt < 1e-6, f"merged parity diff too high: {diff_pt}"

    with tempfile.TemporaryDirectory(prefix="po-peft-") as tmp:
        onnx_path = Path(tmp) / "merged.onnx"
        torch.onnx.export(
            merged,
            torch.zeros(1, n_obs),
            str(onnx_path),
            input_names=["obs"],
            output_names=["actions"],
            opset_version=17,
            dynamic_axes={"obs": {0: "batch"}, "actions": {0: "batch"}},
            dynamo=False,
        )
        sess = ort.InferenceSession(str(onnx_path), providers=["CPUExecutionProvider"])
        got = sess.run(None, {"obs": x.numpy()})[0]
        diff_ort = float(np.abs(got - merged(x).detach().numpy()).max())
        assert diff_ort < 1e-5, f"ORT parity diff too high: {diff_ort}"

    print(
        f"PEFT + GPC PRIOR SELFTEST OK (wrapped={stats['wrapped_layers']}, "
        f"trainable={stats['trainable_params']}/{stats['total_params']}, "
        f"merge_diff={diff_pt:.2e}, ort_diff={diff_ort:.2e})"
    )
    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--selftest", action="store_true")
    a = ap.parse_args(argv)
    if a.selftest:
        return selftest()
    ap.error("pass --selftest or import peft_adapters from unite_train.py")
    return 2


if __name__ == "__main__":
    sys.exit(main())
