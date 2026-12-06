"""UNITE Automated 360-Degree Polar Push-Envelope Mapper (Item #11).

Discovers a policy's exact survivable impulse boundary across N compass angles (default 16, 0..337.5 deg)
using deterministic binary search, verifies compliance with the UNITE R37 push floor (0.8 m/s),
identifies the weakest directional sector, and renders a compact SVG polar radar diagram for reports.
"""

from __future__ import annotations

import argparse
import json
import math
from collections.abc import Callable
from dataclasses import asdict, dataclass

R37_MIN_PUSH_MPS = 0.80

SECTORS = (
    (0.0, "front"),
    (45.0, "front-left"),
    (90.0, "left"),
    (135.0, "back-left"),
    (180.0, "back"),
    (225.0, "back-right"),
    (270.0, "right"),
    (315.0, "front-right"),
)


@dataclass(frozen=True)
class PushRayResult:
    angle_deg: float
    sector: str
    max_survivable_mps: float
    passes_r37: bool


@dataclass(frozen=True)
class PushEnvelopeReport:
    creature: str
    angles: int
    min_survivable_mps: float
    mean_survivable_mps: float
    max_survivable_mps: float
    weakest_angle_deg: float
    weakest_sector: str
    r37_threshold_mps: float
    r37_envelope_pass: bool
    rays: list[PushRayResult]


def sector_for_angle(angle_deg: float) -> str:
    """Map an angle in degrees (0 = +X front, 90 = +Y left) to a readable 8-way sector name."""
    norm = float(angle_deg) % 360.0
    best_name = "front"
    best_diff = 360.0
    for deg, name in SECTORS:
        diff = abs(((norm - deg + 180.0) % 360.0) - 180.0)
        if diff < best_diff:
            best_diff = diff
            best_name = name
    return best_name


def binary_search_angle(
    probe_fn: Callable[[float, float], bool],
    angle_deg: float,
    *,
    low_mps: float = 0.0,
    high_mps: float = 2.0,
    iterations: int = 7,
) -> float:
    """Binary-search the maximum push speed (m/s) the policy survives along `angle_deg`."""
    if high_mps <= low_mps:
        raise ValueError("high_mps must be greater than low_mps.")
    if iterations < 1:
        raise ValueError("iterations must be >= 1.")

    rad = math.radians(angle_deg)
    cx, cy = math.cos(rad), math.sin(rad)
    lo = float(low_mps)
    hi = float(high_mps)

    if not probe_fn(lo * cx, lo * cy):
        return round(lo, 3)
    if probe_fn(hi * cx, hi * cy):
        return round(hi, 3)

    for _ in range(iterations):
        mid = 0.5 * (lo + hi)
        if probe_fn(mid * cx, mid * cy):
            lo = mid
        else:
            hi = mid
    return round(lo, 3)


def sweep_push_envelope(
    probe_fn: Callable[[float, float], bool],
    *,
    creature: str = "unitree_r1_a5",
    num_angles: int = 16,
    max_push_mps: float = 2.0,
    iterations: int = 7,
    r37_threshold_mps: float = R37_MIN_PUSH_MPS,
) -> PushEnvelopeReport:
    """Run a deterministic 360-degree binary-search push sweep around the creature."""
    if num_angles < 4 or num_angles > 64:
        raise ValueError("num_angles must be between 4 and 64.")

    step = 360.0 / num_angles
    rays: list[PushRayResult] = []
    for i in range(num_angles):
        ang = round(i * step, 2)
        mps = binary_search_angle(probe_fn, ang, low_mps=0.0, high_mps=max_push_mps, iterations=iterations)
        rays.append(
            PushRayResult(
                angle_deg=ang,
                sector=sector_for_angle(ang),
                max_survivable_mps=mps,
                passes_r37=mps >= r37_threshold_mps,
            )
        )

    weakest = min(rays, key=lambda r: r.max_survivable_mps)
    strongest = max(rays, key=lambda r: r.max_survivable_mps)
    mean_mps = sum(r.max_survivable_mps for r in rays) / len(rays)

    return PushEnvelopeReport(
        creature=creature,
        angles=len(rays),
        min_survivable_mps=round(weakest.max_survivable_mps, 3),
        mean_survivable_mps=round(mean_mps, 3),
        max_survivable_mps=round(strongest.max_survivable_mps, 3),
        weakest_angle_deg=weakest.angle_deg,
        weakest_sector=weakest.sector,
        r37_threshold_mps=r37_threshold_mps,
        r37_envelope_pass=weakest.max_survivable_mps >= r37_threshold_mps,
        rays=rays,
    )


def render_polar_svg(report: PushEnvelopeReport, *, size: int = 220, max_scale_mps: float = 2.0) -> str:
    """Render a standalone, accessible polar push-resistance radar SVG for reports."""
    cx = cy = size / 2.0
    radius = size * 0.38
    scale = max(0.5, float(max_scale_mps))
    r37_r = min(radius, (report.r37_threshold_mps / scale) * radius)

    pts: list[str] = []
    for ray in report.rays:
        rad = math.radians(ray.angle_deg - 90.0)
        rr = min(radius, (ray.max_survivable_mps / scale) * radius)
        x = cx + rr * math.cos(rad)
        y = cy + rr * math.sin(rad)
        pts.append(f"{x:.1f},{y:.1f}")

    poly = " ".join(pts)
    status = "PASS" if report.r37_envelope_pass else "FAIL"
    return (
        f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {size} {size}" width="{size}" height="{size}" '
        f'role="img" aria-label="Polar push envelope ({status}: min {report.min_survivable_mps:.2f} m/s)">'
        f'<circle cx="{cx:.1f}" cy="{cy:.1f}" r="{radius:.1f}" '
        f'fill="none" stroke="currentColor" stroke-opacity="0.22" />'
        f'<circle cx="{cx:.1f}" cy="{cy:.1f}" r="{r37_r:.1f}" '
        f'fill="none" stroke="currentColor" stroke-dasharray="4 3" stroke-opacity="0.55" />'
        f'<polygon points="{poly}" fill="currentColor" fill-opacity="0.18" stroke="currentColor" stroke-width="2" />'
        f'<text x="{cx:.1f}" y="14" text-anchor="middle" font-size="10" fill="currentColor">F</text>'
        f'<text x="{cx:.1f}" y="{size - 6}" text-anchor="middle" font-size="10" fill="currentColor">B</text>'
        f'<text x="10" y="{cy + 3:.1f}" text-anchor="middle" font-size="10" fill="currentColor">L</text>'
        f'<text x="{size - 10}" y="{cy + 3:.1f}" text-anchor="middle" font-size="10" fill="currentColor">R</text>'
        f"</svg>"
    )


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="UNITE 360-degree polar push-envelope sweeper.")
    parser.add_argument("--selftest", action="store_true", help="Run built-in anisotropic ellipse probe self-test")
    parser.add_argument("--angles", type=int, default=16, help="Number of compass angles (4..64)")
    parser.add_argument("--svg", action="store_true", help="Print SVG polar diagram instead of JSON")
    args = parser.parse_args(argv)

    if not args.selftest:
        parser.error("Run with --selftest or import sweep_push_envelope() from a MuJoCo evaluation harness.")

    # Synthetic humanoid model: stronger front/back (1.4 m/s) than lateral left/right (0.95 m/s)
    def synthetic_probe(vx: float, vy: float) -> bool:
        return (vx / 1.40) ** 2 + (vy / 0.95) ** 2 <= 1.0

    report = sweep_push_envelope(synthetic_probe, num_angles=args.angles)
    if args.svg:
        print(render_polar_svg(report))
    else:
        print(json.dumps(asdict(report), indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
