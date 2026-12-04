"""UNITE ONNX Policy Output-Rounding Sensitivity & Real-Time Latency Profiler.

Benchmarks any exported UNITE `.onnx` brain on CPUExecutionProvider (R34):
  1. Measures p50/p95 inference latency against the creature's `control_dt` (default 20 ms / 50 Hz),
  2. Computes exact IEEE-754 FP16 and symmetric Int8 output-activation rounding error over deterministic probes
     (note: this measures output precision sensitivity, not full weight quantization; R12 export parity between
     PyTorch and ONNX Runtime is verified separately by `verify_policy.py`),
  3. Checks real-time latency headroom (`p95 < 0.5 * control_dt_ms`).
"""

from __future__ import annotations

import argparse
import json
import math
import random
import struct
import time
from pathlib import Path
from typing import Any

FP16_MAX = 65504.0


def _round_fp16(x: float) -> float:
    """Exact IEEE-754 binary16 round-to-nearest-even (clamping finite values past FP16_MAX)."""
    if not math.isfinite(x):
        return x
    clamped = max(-FP16_MAX, min(FP16_MAX, float(x)))
    return float(struct.unpack("<e", struct.pack("<e", clamped))[0])


def simulate_quantization_drift(
    outputs_fp32: list[list[float]],
    bits: int = 16,
) -> dict[str, Any]:
    """Compute exact IEEE-754 FP16 or symmetric Int8 output-activation rounding error."""
    if bits not in (8, 16):
        raise ValueError(f"Unsupported quantization bit width: {bits} (expected 8 or 16).")
    max_err = 0.0
    sum_err = 0.0
    count = 0
    for row in outputs_fp32:
        if not row:
            continue
        peak = max(abs(float(x)) for x in row) or 1.0
        for raw in row:
            x = float(raw)
            if not math.isfinite(x):
                return {
                    "bits": bits,
                    "scope": "output_activation_rounding",
                    "max_abs_diff": None,
                    "mean_abs_diff": None,
                    "within_tight_tol": False,
                    "within_edge_budget": False,
                    "error": "non-finite output encountered",
                }
            if bits == 16:
                q = _round_fp16(x)
            else:
                step = peak / 127.0
                q = round(x / step) * step
            err = abs(x - q)
            if err > max_err:
                max_err = err
            sum_err += err
            count += 1
    mean_err = sum_err / max(1, count)
    return {
        "bits": bits,
        "scope": "output_activation_rounding",
        "max_abs_diff": round(max_err, 7),
        "mean_abs_diff": round(mean_err, 7),
        "within_tight_tol": count > 0 and max_err <= 1e-5,
        "within_edge_budget": count > 0 and max_err <= 0.02,
    }


def benchmark_onnx_policy(
    onnx_path: Path,
    control_dt_ms: float = 20.0,
    samples: int = 64,
    seed: int = 12,
    input_dim_override: int | None = None,
) -> dict[str, Any]:
    """Run CPU latency + output rounding profile using onnxruntime when installed."""
    if samples < 1:
        raise ValueError(f"samples must be >= 1, got {samples}")
    if not onnx_path.is_file():
        raise FileNotFoundError(f"ONNX policy not found: {onnx_path}")
    size_bytes = onnx_path.stat().st_size

    try:
        import numpy as np
        import onnxruntime as ort
    except Exception as exc:
        return {
            "ok": False,
            "onnx": str(onnx_path),
            "size_bytes": size_bytes,
            "runtime_available": False,
            "note": f"onnxruntime unavailable in this Python env ({exc}); static file inspection only.",
        }

    # R34: benchmark on CPUExecutionProvider to match Unreal NNE CPU and unite_eval.py.
    providers = ["CPUExecutionProvider"]
    sess = ort.InferenceSession(str(onnx_path), providers=providers)
    inp = sess.get_inputs()[0]
    if input_dim_override is not None:
        in_dim = int(input_dim_override)
    elif inp.shape and isinstance(inp.shape[-1], int) and inp.shape[-1] > 0:
        in_dim = int(inp.shape[-1])
    else:
        raise ValueError(f"Cannot infer static input feature dim from ONNX input shape {inp.shape!r}; pass --in-dim.")

    rng = random.Random(seed)
    probes = [np.array([[rng.gauss(0.0, 0.5) for _ in range(in_dim)]], dtype=np.float32) for _ in range(samples)]

    # Warmup
    sess.run(None, {inp.name: probes[0]})

    latencies_ms: list[float] = []
    outputs: list[list[float]] = []
    for x in probes:
        t0 = time.perf_counter()
        y = sess.run(None, {inp.name: x})[0]
        latencies_ms.append((time.perf_counter() - t0) * 1000.0)
        outputs.append([float(v) for v in y.reshape(-1)])

    latencies_ms.sort()
    p50 = latencies_ms[len(latencies_ms) // 2]
    p95 = latencies_ms[min(len(latencies_ms) - 1, math.floor(len(latencies_ms) * 0.95))]
    realtime_ok = p95 < control_dt_ms * 0.5
    return {
        "ok": realtime_ok,
        "onnx": str(onnx_path),
        "size_bytes": size_bytes,
        "runtime_available": True,
        "providers": providers,
        "input_dim": in_dim,
        "p50_ms": round(p50, 4),
        "p95_ms": round(p95, 4),
        "control_dt_ms": control_dt_ms,
        "budget_pct": round((p95 / max(1e-6, control_dt_ms)) * 100.0, 2),
        "realtime_ok": realtime_ok,
        "fp16_output_rounding": simulate_quantization_drift(outputs, bits=16),
        "int8_output_rounding": simulate_quantization_drift(outputs, bits=8),
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Benchmark UNITE ONNX policy latency and output rounding drift.")
    ap.add_argument("onnx", type=Path)
    ap.add_argument("--control-dt-ms", type=float, default=20.0)
    ap.add_argument("--samples", type=int, default=64)
    ap.add_argument("--in-dim", type=int, default=None, help="Explicit input feature dim if ONNX input is dynamic")
    args = ap.parse_args(argv)
    res = benchmark_onnx_policy(args.onnx, args.control_dt_ms, args.samples, input_dim_override=args.in_dim)
    print(json.dumps(res, indent=2))
    return 0 if res.get("ok") else 1


if __name__ == "__main__":
    raise SystemExit(main())
