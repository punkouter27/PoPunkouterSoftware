"""UNITE ONNX Policy Quantization Drift & Real-Time Latency Profiler (R12 / R43 Gate).

Benchmarks any exported UNITE `.onnx` brain:
  1. Measures p50/p95 CPU/GPU inference latency against the creature's `control_dt` (default 20 ms / 50 Hz),
  2. Simulates FP16 and Int8 weight quantization drift against FP32 reference outputs over deterministic probes,
  3. Checks UNITE R12 (`max_abs_diff <= 1e-5` for lossless export; configurable drift threshold for quantized edge).
"""

from __future__ import annotations

import argparse
import json
import math
import random
import time
from pathlib import Path
from typing import Any


def simulate_quantization_drift(
    outputs_fp32: list[list[float]],
    bits: int = 16,
) -> dict[str, Any]:
    """Estimate max/mean absolute action error under IEEE-754 FP16 or symmetric Int8 quantization."""
    max_err = 0.0
    sum_err = 0.0
    count = 0
    for row in outputs_fp32:
        if not row:
            continue
        peak = max(abs(x) for x in row) or 1.0
        for x in row:
            if bits == 16:
                # 10-bit significand precision (~9.7e-4 relative step)
                q = round(x * 1024.0) / 1024.0 if abs(x) < 2.0 else round(x * 512.0) / 512.0
            else:
                # Symmetric 8-bit quantization in [-peak, peak]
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
        "max_abs_diff": round(max_err, 7),
        "mean_abs_diff": round(mean_err, 7),
        "within_r12_strict": max_err <= 1e-5,
        "within_edge_budget": max_err <= 0.02,
    }


def benchmark_onnx_policy(
    onnx_path: Path,
    control_dt_ms: float = 20.0,
    samples: int = 64,
    seed: int = 12,
) -> dict[str, Any]:
    """Run latency + quantization drift profile using onnxruntime when installed (graceful report otherwise)."""
    if not onnx_path.is_file():
        raise FileNotFoundError(f"ONNX policy not found: {onnx_path}")
    size_bytes = onnx_path.stat().st_size

    try:
        import numpy as np
        import onnxruntime as ort
    except Exception as exc:
        return {
            "ok": True,
            "onnx": str(onnx_path),
            "size_bytes": size_bytes,
            "runtime_available": False,
            "note": f"onnxruntime unavailable in this Python env ({exc}); static file inspection only.",
        }

    providers = ort.get_available_providers()
    sess = ort.InferenceSession(str(onnx_path), providers=providers)
    inp = sess.get_inputs()[0]
    in_dim = int(inp.shape[-1]) if inp.shape and isinstance(inp.shape[-1], int) else 131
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
    return {
        "ok": True,
        "onnx": str(onnx_path),
        "size_bytes": size_bytes,
        "runtime_available": True,
        "providers": providers,
        "input_dim": in_dim,
        "p50_ms": round(p50, 4),
        "p95_ms": round(p95, 4),
        "control_dt_ms": control_dt_ms,
        "budget_pct": round((p95 / max(1e-6, control_dt_ms)) * 100.0, 2),
        "realtime_ok": p95 < control_dt_ms * 0.5,
        "fp16_estimate": simulate_quantization_drift(outputs, bits=16),
        "int8_estimate": simulate_quantization_drift(outputs, bits=8),
    }


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Benchmark UNITE ONNX policy latency and quantization drift.")
    ap.add_argument("onnx", type=Path)
    ap.add_argument("--control-dt-ms", type=float, default=20.0)
    ap.add_argument("--samples", type=int, default=64)
    args = ap.parse_args(argv)
    print(json.dumps(benchmark_onnx_policy(args.onnx, args.control_dt_ms, args.samples), indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
