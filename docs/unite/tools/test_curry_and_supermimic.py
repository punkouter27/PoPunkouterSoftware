"""End-to-end tests for UNITE CURRY frozen-base residual mode and SuperMimic world-model + SHAC training."""

from __future__ import annotations

import argparse
import subprocess
import sys
import tempfile
from pathlib import Path

import numpy as np

try:
    import pytest
except ImportError:  # Allow running directly under the robottrain venv without pytest installed.
    pytest = None

import onnxruntime as ort
import torch

TOOLS = Path(__file__).resolve().parent
if str(TOOLS) not in sys.path:
    sys.path.insert(0, str(TOOLS))

import check_training as CT  # noqa: E402
import unite_train as UT  # noqa: E402
import unite_world_model as WM  # noqa: E402


def _base_ns(out: Path, **overrides) -> argparse.Namespace:
    defaults = dict(
        creature="unitree_r1_a5",
        skill="stand",
        app="UNITE",
        out=str(out),
        iters=2,
        num_envs=2,
        steps=16,
        lr=1e-3,
        seed=0,
        workers=1,
        epochs=2,
        minibatches=2,
        desired_kl=0.01,
        init_std=0.6,
        entropy_coef=0.005,
        critic_lr=1e-3,
        torch_threads=2,
        resume_from=None,
        base_policy=None,
        residual_scale=1.0,
        wm_shac=False,
        wm_horizon=4,
        wm_branches=16,
        wm_coef=0.2,
        wm_steps=2,
        wm_load=None,
        parent_sha=None,
        reset_optimizer=False,
        task_reward=None,
        eval_episodes=1,
        smoke=True,
        cpu=True,
        backend="cpu",
    )
    defaults.update(overrides)
    return argparse.Namespace(**defaults)


def test_unite_world_model_selftest() -> None:
    assert WM.selftest() == 0


def test_curry_frozen_base_residual_dribble_and_continue(tmp_path: Path) -> None:
    # 1. Train a smoke 131->28 stand base brain.
    base_dir = tmp_path / "stand_base"
    assert UT.train(_base_ns(base_dir, skill="stand")) == 0
    base_pt = base_dir / "latest.pt"
    base_ckpt = torch.load(str(base_pt), map_location="cpu", weights_only=False)
    base_w0 = base_ckpt["model"]["actor.0.weight"].clone()

    # 2. Verify zero-init ResidualActor reproduces the base policy identically at step 0.
    res_model = UT._make_mlp(131 + 17, 28, init_std=0.6, residual_base_dim=131, residual_scale=0.5)
    base_actor_sd = {k[len("actor."):]: v for k, v in base_ckpt["model"].items() if k.startswith("actor.")}
    res_model.actor.base.load_state_dict(base_actor_sd)
    x_full = torch.randn(8, 148)
    with torch.no_grad():
        base_model = UT._make_mlp(131, 28, init_std=0.6)
        base_model.load_state_dict(base_ckpt["model"])
        want = base_model.actor(x_full[:, :131])
        got = res_model.actor(x_full)
    assert float((got - want).abs().max().item()) < 1e-6

    # 3. Train a CURRY frozen-base residual app brain for PoBasketballUnreal dribble (131 + 17 -> 28).
    drib_dir = tmp_path / "dribble_curry"
    assert (
        UT.train(
            _base_ns(
                drib_dir,
                skill="dribble",
                base_policy=base_pt,
                residual_scale=0.5,
            )
        )
        == 0
    )
    drib_ckpt = torch.load(str(drib_dir / "latest.pt"), map_location="cpu", weights_only=False)
    # Frozen base weights must remain bit-identical after training.
    assert torch.equal(drib_ckpt["model"]["actor.base.0.weight"], base_w0)
    # Residual head must have learned non-zero corrections.
    assert float(drib_ckpt["model"]["actor.residual.6.weight"].abs().max().item()) > 0.0

    # 4. Card and sidecar pass UNITE R39/R53 checks, and ONNX runs cleanly in ORT.
    card, errs, _notp, _notr = CT.check_card_file(drib_dir / "policy.training.json")
    assert not errs, errs
    assert card["lineage"]["parent_sha256"] == base_ckpt["policy_sha256"]
    assert card["trainer"]["hyperparameters"]["curry_residual"]["base_obs_dim"] == 131
    assert card["trainer"]["hyperparameters"]["curry_residual"]["residual_scale"] == 0.5
    assert card["trainer"]["ort_vs_torch_max_abs_diff"] < 1e-5

    vp = TOOLS / "verify_policy.py"
    r = subprocess.run(
        [
            sys.executable,
            str(vp),
            str(drib_dir / "policy.onnx"),
            "--creature",
            "unitree_r1_a5",
            "--verify-sidecar",
            "--require-app",
            "PoBasketballUnreal",
        ],
        capture_output=True,
        text=True,
    )
    assert r.returncode == 0, f"{r.stdout}\n{r.stderr}"

    sess = ort.InferenceSession(str(drib_dir / "policy.onnx"), providers=["CPUExecutionProvider"])
    y = sess.run(None, {"obs": np.zeros((2, 148), dtype=np.float32)})[0]
    assert y.shape == (2, 28) and np.all(np.isfinite(y))

    # 5. Stop -> continue-from -> export-from round-trip preserves ResidualActor & frozen base.
    part1 = tmp_path / "drib_part1"
    part1.mkdir()
    (part1 / "STOP").write_text("", encoding="utf-8")
    assert UT.train(_base_ns(part1, skill="dribble", base_policy=base_pt, residual_scale=0.5)) == 0
    assert (part1 / "checkpoint.pt").is_file() and not (part1 / "policy.onnx").exists()

    part2 = tmp_path / "drib_part2"
    assert UT.train(_base_ns(part2, skill="dribble", continue_from=part1 / "checkpoint.pt")) == 0
    p2_ckpt = torch.load(str(part2 / "latest.pt"), map_location="cpu", weights_only=False)
    assert torch.equal(p2_ckpt["model"]["actor.base.0.weight"], base_w0)
    assert (part2 / "policy.onnx").is_file()

    assert UT.train(_base_ns(part1, skill="dribble", export_from=part1 / "checkpoint.pt")) == 0
    assert (part1 / "policy.onnx").is_file()

    # 6. Chunked pipeline resume (`--resume-from` on a CURRY latest.pt) keeps ResidualActor and frozen base intact.
    chunk2 = tmp_path / "drib_chunk2"
    assert UT.train(_base_ns(chunk2, skill="dribble", resume_from=drib_dir / "latest.pt")) == 0
    c2_ckpt = torch.load(str(chunk2 / "latest.pt"), map_location="cpu", weights_only=False)
    assert torch.equal(c2_ckpt["model"]["actor.base.0.weight"], base_w0)
    assert c2_ckpt["residual_base"]["base_obs_dim"] == 131


def test_unite_pipeline_flags_and_chunk_handoff() -> None:
    pipe_dir = TOOLS.parents[2] / "scripts" / "global"
    if str(pipe_dir) not in sys.path:
        sys.path.insert(0, str(pipe_dir))
    import unite_pipeline as UP

    job = UP.dynamic_job(
        "unitree_r1_a5",
        "dribble",
        device="gpu",
        base_policy="docs/unite/behaviour_runs/r1_stand/latest.pt",
        residual_scale=0.5,
        wm_shac=True,
        wm_horizon=8,
        wm_branches=128,
        wm_load="docs/unite/behaviour_runs/r1_stand/world_model.pt",
    )
    argv0 = [str(x) for x in UP.train_argv(job, "python", "r1_drib_test", it=0, target=500)]
    assert "--base-policy" in argv0 and "--residual-scale" in argv0 and "0.5" in argv0
    assert "--wm-shac" in argv0 and "--wm-load" in argv0

    argv1 = [str(x) for x in UP.train_argv(job, "python", "r1_drib_test", it=500, target=1000)]
    assert "--base-policy" not in argv1 and "--residual-scale" not in argv1
    assert "--resume-from" in argv1 and "docs/unite/behaviour_runs/r1_drib_test/latest.pt" in argv1
    assert "--wm-shac" in argv1 and "--wm-load" in argv1
    assert "docs/unite/behaviour_runs/r1_drib_test/world_model.pt" in argv1


def test_supermimic_world_model_shac_and_cross_skill_reuse(tmp_path: Path) -> None:
    # 1. Train stand with SuperMimic world-model + SHAC BPTT; saves world_model.pt.
    run1 = tmp_path / "r1_stand_shac"
    assert UT.train(_base_ns(run1, skill="stand", wm_shac=True, wm_horizon=4, wm_branches=16, wm_steps=2)) == 0
    wm_pt = run1 / "world_model.pt"
    assert wm_pt.is_file()
    card1, errs1, _, _ = CT.check_card_file(run1 / "policy.training.json")
    assert not errs1, errs1
    assert card1["trainer"]["hyperparameters"]["world_model_shac"]["horizon"] == 4

    # 2. Reuse the shared unitree_r1_a5 world_model.pt on a second skill (walk).
    run2 = tmp_path / "r1_walk_shac"
    assert (
        UT.train(
            _base_ns(
                run2,
                skill="walk",
                wm_shac=True,
                wm_load=wm_pt,
                wm_horizon=4,
                wm_branches=16,
                wm_steps=2,
            )
        )
        == 0
    )
    card2, errs2, _, _ = CT.check_card_file(run2 / "policy.training.json")
    assert not errs2, errs2
    assert card2["trainer"]["hyperparameters"]["world_model_shac"]["loaded_from"] == str(wm_pt)

    # 3. Combine CURRY frozen-base residual + SuperMimic SHAC on dribble: frozen base stays unchanged under SHAC BPTT.
    base_pt = run1 / "latest.pt"
    base_w0 = torch.load(str(base_pt), map_location="cpu", weights_only=False)["model"]["actor.0.weight"].clone()
    run3 = tmp_path / "r1_dribble_curry_shac"
    assert (
        UT.train(
            _base_ns(
                run3,
                skill="dribble",
                base_policy=base_pt,
                residual_scale=0.5,
                wm_shac=True,
                wm_horizon=4,
                wm_branches=16,
                wm_steps=2,
            )
        )
        == 0
    )
    ckpt3 = torch.load(str(run3 / "latest.pt"), map_location="cpu", weights_only=False)
    assert torch.equal(ckpt3["model"]["actor.base.0.weight"], base_w0)
    card3, errs3, _, _ = CT.check_card_file(run3 / "policy.training.json")
    assert not errs3, errs3
    assert "curry_residual" in card3["trainer"]["hyperparameters"]
    assert "world_model_shac" in card3["trainer"]["hyperparameters"]


if __name__ == "__main__":
    test_unite_world_model_selftest()
    test_unite_pipeline_flags_and_chunk_handoff()
    with tempfile.TemporaryDirectory() as _t1:
        test_curry_frozen_base_residual_dribble_and_continue(Path(_t1))
    with tempfile.TemporaryDirectory() as _t2:
        test_supermimic_world_model_shac_and_cross_skill_reuse(Path(_t2))
    print("UNITE CURRY + SUPERMIMIC E2E TESTS OK")
