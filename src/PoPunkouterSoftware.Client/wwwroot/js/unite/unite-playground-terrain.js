// Shared deterministic landscape definition for THE PLAYGROUND (MuJoCo Z-up coordinates).
// Imported by BOTH unite-playground-worker.js (physics XML + hfield) and unite-playground.js
// (Three.js visual meshes), so every ramp, stair, hurdle, pillar, and bumpy hill matches 1:1.

export const PLAYGROUND_ZONES = Object.freeze([
  { id: "flat", label: "Flat Plaza", spawn: [0, 0, 0.02], yaw: 0, color: 0x3b82f6, desc: "Nominal flat ground" },
  { id: "stands", label: "Gantry Stands", spawn: [0, -6.7, 0.0], yaw: -Math.PI / 2, color: 0xf59e0b, desc: "Row of mounted test stands" },
  { id: "bumpy", label: "Bumpy Hills", spawn: [11.0, 0, 0.14], yaw: Math.PI, color: 0xd97706, desc: "Rough undulating terrain" },
  { id: "ramps", label: "8°–12° Ramps", spawn: [-11.8, 0, 0.62], yaw: 0, color: 0x10b981, desc: "8° incline & 12° slope" },
  { id: "stairs", label: "Stairs & Curbs", spawn: [0, 12.2, 0.22], yaw: -Math.PI / 2, color: 0x8b5cf6, desc: "Progressive curb steps" },
  { id: "obstacles", label: "Obstacle Yard", spawn: [0, -10.5, 0.02], yaw: Math.PI / 2, color: 0xec4899, desc: "Pillars, hurdles & props" },
]);

/** Adjacent row where all stand-only (gantry) behaviors line up side by side. */
export const GANTRY_STAND_ROW = Object.freeze({
  y: -6.7,
  spacing: 1.35,
  yaw: -Math.PI / 2,
  padWidth: 18.6,
  padDepth: 1.45,
});

/** Bumpy rough-terrain heightfield config (East zone, centered at x=12, y=0). */
export const BUMPY_HFIELD = Object.freeze({
  name: "pg_bumpy_hf",
  n: 65,
  centerX: 12.0,
  centerY: 0.0,
  halfX: 5.5,
  halfY: 5.5,
  maxZ: 0.12,
  baseZ: 0.08,
});

/** Deterministic height in [0, 1] for the bumpy rough-terrain zone (smoothly fades to 0 at edges). */
export function sampleBumpyNorm(ix, iy, n = BUMPY_HFIELD.n) {
  const u = ix / (n - 1); // 0..1 along x
  const v = iy / (n - 1); // 0..1 along y
  const edgeX = Math.min(u, 1 - u) * 5.0;
  const edgeY = Math.min(v, 1 - v) * 5.0;
  const fade = Math.max(0, Math.min(1, edgeX)) * Math.max(0, Math.min(1, edgeY));
  const x = (u - 0.5) * BUMPY_HFIELD.halfX * 2;
  const y = (v - 0.5) * BUMPY_HFIELD.halfY * 2;
  const h =
    0.42 * (0.5 + 0.5 * Math.sin(x * 1.35 + 0.4) * Math.cos(y * 1.25 - 0.2)) +
    0.33 * (0.5 + 0.5 * Math.sin(x * 2.7 - y * 2.1 + 1.1)) +
    0.25 * (0.5 + 0.5 * Math.cos(x * 4.2 + y * 3.8));
  return Math.max(0, Math.min(1, h * fade));
}

/** Generate normalized Float32Array [nrow * ncol] for MuJoCo hfield_data (row-major: row=y, col=x). */
export function buildBumpyHeights() {
  const n = BUMPY_HFIELD.n;
  const out = new Float32Array(n * n);
  for (let iy = 0; iy < n; iy++) {
    for (let ix = 0; ix < n; ix++) {
      out[iy * n + ix] = sampleBumpyNorm(ix, iy, n);
    }
  }
  return out;
}

/** Static architectural boxes (ramps, plateaus, stairs, curbs, hurdles, pillars) in MuJoCo Z-up coords. */
export const PLAYGROUND_BOXES = Object.freeze([
  // ── West Zone: 8° incline ramp -> elevated plateau -> 12° descent ramp ──
  // 8° ramp: length 4.0m (half 2.0), rises 0.56m from x=-6.8 to x=-10.8 (center x=-8.8, z=0.22)
  { name: "pg_ramp_8deg", pos: [-8.8, 0, 0.20], size: [2.05, 3.8, 0.08], eulerDeg: [0, 8, 0], rgba: [0.22, 0.56, 0.46, 1] },
  // Solid under-ramp supports tucked strictly below the 8° top face so no creature can go under the ramp
  { name: "pg_ramp_8deg_fill_1", pos: [-10.30, 0, 0.21], size: [0.40, 3.79, 0.21], eulerDeg: [0, 0, 0], rgba: [0.19, 0.49, 0.41, 1] },
  { name: "pg_ramp_8deg_fill_2", pos: [-9.50, 0, 0.155], size: [0.40, 3.79, 0.155], eulerDeg: [0, 0, 0], rgba: [0.19, 0.49, 0.41, 1] },
  { name: "pg_ramp_8deg_fill_3", pos: [-8.70, 0, 0.095], size: [0.40, 3.79, 0.095], eulerDeg: [0, 0, 0], rgba: [0.19, 0.49, 0.41, 1] },
  { name: "pg_ramp_8deg_fill_4", pos: [-7.90, 0, 0.04], size: [0.40, 3.79, 0.04], eulerDeg: [0, 0, 0], rgba: [0.19, 0.49, 0.41, 1] },
  // Plateau top at z = 0.56m (center z = 0.28, half-height 0.28)
  { name: "pg_ramp_plateau", pos: [-12.0, 0, 0.28], size: [1.35, 3.8, 0.28], eulerDeg: [0, 0, 0], rgba: [0.18, 0.48, 0.40, 1] },
  // 12° descent ramp from x=-13.2 to x=-15.9 (length 2.75m, half 1.38)
  { name: "pg_ramp_12deg", pos: [-14.55, 0, 0.20], size: [1.42, 3.8, 0.08], eulerDeg: [0, -12, 0], rgba: [0.16, 0.44, 0.38, 1] },
  // Solid under-ramp supports tucked strictly below the 12° top face
  { name: "pg_ramp_12deg_fill_1", pos: [-13.625, 0, 0.195], size: [0.325, 3.79, 0.195], eulerDeg: [0, 0, 0], rgba: [0.14, 0.39, 0.34, 1] },
  { name: "pg_ramp_12deg_fill_2", pos: [-14.275, 0, 0.125], size: [0.325, 3.79, 0.125], eulerDeg: [0, 0, 0], rgba: [0.14, 0.39, 0.34, 1] },
  { name: "pg_ramp_12deg_fill_3", pos: [-14.925, 0, 0.058], size: [0.325, 3.79, 0.058], eulerDeg: [0, 0, 0], rgba: [0.14, 0.39, 0.34, 1] },

  // ── North Zone: Progressive Stairs & Curbs (4 risers of 4cm up to 16cm deck) ──
  { name: "pg_step_1", pos: [0, 7.2, 0.02], size: [4.2, 0.45, 0.02], eulerDeg: [0, 0, 0], rgba: [0.46, 0.42, 0.68, 1] },
  { name: "pg_step_2", pos: [0, 8.1, 0.04], size: [4.2, 0.45, 0.04], eulerDeg: [0, 0, 0], rgba: [0.42, 0.38, 0.64, 1] },
  { name: "pg_step_3", pos: [0, 9.0, 0.06], size: [4.2, 0.45, 0.06], eulerDeg: [0, 0, 0], rgba: [0.38, 0.34, 0.60, 1] },
  { name: "pg_step_4", pos: [0, 9.9, 0.08], size: [4.2, 0.45, 0.08], eulerDeg: [0, 0, 0], rgba: [0.34, 0.30, 0.56, 1] },
  { name: "pg_stair_deck", pos: [0, 12.6, 0.08], size: [4.4, 2.3, 0.08], eulerDeg: [0, 0, 0], rgba: [0.30, 0.27, 0.52, 1] },

  // ── South Zone: Obstacle & Prop Yard (hurdles, speed bumps, pillars) ──
  { name: "pg_hurdle_low", pos: [-2.2, -8.5, 0.035], size: [1.6, 0.14, 0.035], eulerDeg: [0, 0, 0], rgba: [0.85, 0.32, 0.48, 1] },
  { name: "pg_hurdle_mid", pos: [2.2, -8.5, 0.06], size: [1.6, 0.14, 0.06], eulerDeg: [0, 0, 0], rgba: [0.78, 0.24, 0.42, 1] },
  { name: "pg_bump_1", pos: [0, -12.6, 0.025], size: [3.4, 0.22, 0.025], eulerDeg: [0, 0, 0], rgba: [0.82, 0.48, 0.24, 1] },
  { name: "pg_pillar_1", pos: [-4.6, -10.5, 0.75], size: [0.35, 0.35, 0.75], eulerDeg: [0, 0, 0], rgba: [0.42, 0.48, 0.56, 1] },
  { name: "pg_pillar_2", pos: [4.6, -10.5, 0.75], size: [0.35, 0.35, 0.75], eulerDeg: [0, 0, 0], rgba: [0.42, 0.48, 0.56, 1] },
  { name: "pg_pillar_3", pos: [-4.6, -14.2, 0.75], size: [0.35, 0.35, 0.75], eulerDeg: [0, 0, 0], rgba: [0.42, 0.48, 0.56, 1] },
  { name: "pg_pillar_4", pos: [4.6, -14.2, 0.75], size: [0.35, 0.35, 0.75], eulerDeg: [0, 0, 0], rgba: [0.42, 0.48, 0.56, 1] },
]);

const CRATE_VARIANTS = Object.freeze([
  { size: [0.22, 0.22, 0.22], mass: 3.5, rgba: [0.88, 0.56, 0.22, 1] },
  { size: [0.26, 0.26, 0.26], mass: 5.0, rgba: [0.76, 0.44, 0.18, 1] },
  { size: [0.20, 0.20, 0.20], mass: 2.8, rgba: [0.82, 0.50, 0.20, 1] },
  { size: [0.24, 0.24, 0.24], mass: 4.2, rgba: [0.70, 0.40, 0.16, 1] },
]);

const BALL_PROPS = Object.freeze([
  { name: "pg_ball_0", kind: "sphere", size: [0.22], mass: 1.6, rgba: [0.95, 0.34, 0.26, 1] },
  { name: "pg_ball_1", kind: "sphere", size: [0.26], mass: 2.2, rgba: [0.20, 0.72, 0.92, 1] },
]);

export const DEFAULT_CRATE_COUNT = 4;

/** Build the dynamic prop specs for a given crate capacity (plus the two pooled balls). */
export function buildPlaygroundProps(crateCount = DEFAULT_CRATE_COUNT) {
  const n = Math.max(1, Math.floor(crateCount));
  const props = [];
  for (let i = 0; i < n; i++) {
    const v = CRATE_VARIANTS[i % CRATE_VARIANTS.length];
    props.push({ name: `pg_crate_${i}`, kind: "box", size: v.size, mass: v.mass, rgba: v.rgba });
  }
  props.push(...BALL_PROPS);
  return props;
}

/** Which named Playground zone contains MuJoCo (x, y). */
export function zoneAt(x, y) {
  if (y >= -7.45 && y <= -5.85 && x >= -10.5 && x <= 10.5) return "Gantry Stands";
  if (x >= 6.0 && y >= -5.7 && y <= 6.5) return "Bumpy Hills";
  if (x <= -6.5 && y >= -5.0 && y <= 5.0) return "8°–12° Ramps";
  if (y >= 6.5 && x >= -5.5 && x <= 5.5) return "Stairs & Curbs";
  if (y <= -7.5 && x >= -8.0 && x <= 8.0) return "Obstacle Yard";
  return "Flat Plaza";
}

/** Approximate ground surface Z at MuJoCo (x, y) for clean spawning / teleporting. */
export function groundHeightAt(x, y) {
  // Bumpy hfield
  const bx = (x - (BUMPY_HFIELD.centerX - BUMPY_HFIELD.halfX)) / (BUMPY_HFIELD.halfX * 2);
  const by = (y - (BUMPY_HFIELD.centerY - BUMPY_HFIELD.halfY)) / (BUMPY_HFIELD.halfY * 2);
  if (bx >= 0 && bx <= 1 && by >= 0 && by <= 1) {
    const ix = Math.round(bx * (BUMPY_HFIELD.n - 1));
    const iy = Math.round(by * (BUMPY_HFIELD.n - 1));
    return sampleBumpyNorm(ix, iy) * BUMPY_HFIELD.maxZ;
  }
  // West ramp & plateau
  if (y >= -3.8 && y <= 3.8) {
    if (x <= -10.65 && x >= -13.35) return 0.56;
    if (x < -6.8 && x > -10.65) return ((x - -6.8) / (-10.65 - -6.8)) * 0.56;
    if (x < -13.35 && x > -15.9) return ((x - -15.9) / (-13.35 - -15.9)) * 0.56;
  }
  // North stairs & deck
  if (x >= -4.4 && x <= 4.4 && y >= 6.75 && y <= 14.9) {
    if (y >= 10.3) return 0.16;
    if (y >= 9.45) return 0.16;
    if (y >= 8.55) return 0.12;
    if (y >= 7.65) return 0.08;
    return 0.04;
  }
  return 0.0;
}

/**
 * Injects the entire Playground landscape (bumpy hfield + ramps + stairs + obstacles + pooled props)
 * into a creature's MuJoCo scene.xml (appended last so all creature body/joint/geom indices stay intact).
 */
export function injectPlaygroundIntoSceneXml(sceneXml, crateCount = DEFAULT_CRATE_COUNT) {
  const hf = BUMPY_HFIELD;
  const assetAdd =
    `<asset><hfield name="${hf.name}" nrow="${hf.n}" ncol="${hf.n}" ` +
    `size="${hf.halfX} ${hf.halfY} ${hf.maxZ} ${hf.baseZ}"/></asset>`;

  const boxXml = PLAYGROUND_BOXES.map((b) => {
    const e = b.eulerDeg.some((v) => v !== 0) ? ` euler="${b.eulerDeg.join(" ")}"` : "";
    return `<geom name="${b.name}" type="box" pos="${b.pos.join(" ")}" size="${b.size.join(" ")}"${e} ` +
      `rgba="${b.rgba.join(" ")}" friction="1.0 0.005 0.0001"/>`;
  }).join("");

  const props = buildPlaygroundProps(crateCount);
  const propXml = props.map((p, idx) => {
    const geom = p.kind === "sphere"
      ? `<geom name="${p.name}_g" type="sphere" size="${p.size[0]}" mass="${p.mass}" rgba="${p.rgba.join(" ")}" friction="0.8 0.01 0.001"/>`
      : `<geom name="${p.name}_g" type="box" size="${p.size.join(" ")}" mass="${p.mass}" rgba="${p.rgba.join(" ")}" friction="0.9 0.01 0.001"/>`;
    return `<body name="${p.name}" pos="${18 + (idx % 12)} ${18 + Math.floor(idx / 12)} -12"><freejoint name="${p.name}_fj"/>${geom}</body>`;
  }).join("");

  const worldAdd =
    `<worldbody>` +
    `<geom name="${hf.name}" type="hfield" hfield="${hf.name}" pos="${hf.centerX} ${hf.centerY} 0" ` +
    `rgba="0.72 0.58 0.42 1" friction="1.0 0.005 0.0001"/>` +
    boxXml +
    propXml +
    `</worldbody>`;

  const end = sceneXml.lastIndexOf("</mujoco>");
  if (end < 0) throw new Error("scene.xml has no </mujoco>");
  return sceneXml.slice(0, end) + assetAdd + worldAdd + sceneXml.slice(end);
}
