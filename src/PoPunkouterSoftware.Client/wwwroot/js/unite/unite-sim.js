// UNITE live simulation core: one creature in MuJoCo WASM, driven by one brain, stepped exactly as the
// UNITE trainer steps it (docs/unite/tools/unite_train.py RealEarthEnv at dr_scale = 0, the nominal Earth).
//
// No DOM here, so the same file runs in the browser (unite-live.js draws it) and in Node, where
// scripts/unite-live/parity.mjs replays a brain and compares every qpos with the trainer-side reference
// that docs/unite/tools/render_brain.py wrote. What has to match the trainer:
//   - the model: scene.xml with the contract's physics option reapplied (unite_eval._build_eval_model, R15);
//   - the reset: home keyframe, every role joint at its contract default, qvel 0, no noise;
//   - the observation: the generated runtime's buildObs (emit_contract.py --emit-js), fed in role order;
//   - the action: clip(a, contract clip), target = default + a * action_scale, clamped to the soft limits
//     (mid +- half range * soft_limit_factor, as unite_eval._joint_maps computes them, in float64);
//     masked roles are PD-held at their default; then `decimation` mj_steps per control step;
//   - termination (R36): pelvis below fall_height_frac * home height, or |projected gravity z| below
//     fall_upright_min. The page only reports it; the creature keeps simulating on the floor.
//
// Conditions (setConditions) reproduce unite_eval._apply_corner and its rollout, so the page can show each of
// the 10 envelope corners: friction on every geom, payload on the root body, motor force-range scale, action
// latency as a delay queue, slope as tilted gravity, rough ground as the trainer's rocky heightfield (below), a push
// every 5 s, and sensor
// noise (min_std on joints, gyro and gravity, plus a gyro bias). Nominal is the untouched path the parity
// check measures; the eval draws random headings and noise, so a corner here is one sample of it.

// training-envelope.json env.termination (v3); overridden per creature by contract.locomotion.termination.
import {
  AsyncActionBuffer, computeSupportMarginM, evaluateJointLimitProximity, predictFallImminence,
} from "./unite-autonomy.js";

const FALL_DEFAULTS = { fallHeightFrac: 0.55, fallUprightMin: 0.3 };

/** Nominal Earth: every condition off. */
export const NOMINAL = Object.freeze({
  friction: null, payloadMassFrac: 0, motorScale: 1, latencyMs: 0, slopeDeg: 0, slopeHeadingDeg: 0,
  pushMps: 0, roughM: 0, noise: false,
});

/** training-envelope.json obs_noise_min_std (v2) and the sensor_noise corner's gyro bias, when the page passes none. */
const NOISE_DEFAULTS = { joint_pos_rel: 0.01, joint_vel: 0.15, base_ang_vel: 0.2, projected_gravity: 0.05, gyro_bias: 0.02 };

/** One sample of N(0, std). */
function gauss(std) {
  let u = 0;
  while (u === 0) u = Math.random();
  return std * Math.sqrt(-2 * Math.log(u)) * Math.cos(2 * Math.PI * Math.random());
}

/** An eval corner from training-envelope.json (eval.corners.<name>) as page conditions. */
export function conditionsFromCorner(spec) {
  const c = { ...NOMINAL };
  for (const [k, v] of Object.entries(spec ?? {})) {
    if (k === "floor_friction") c.friction = Number(v);
    else if (k === "base_payload_mass_frac") c.payloadMassFrac = Number(v);
    else if (k === "motor_strength_scale") c.motorScale = Number(v);
    else if (k === "action_latency_ms") c.latencyMs = Number(v);
    else if (k === "push_max_mps") c.pushMps = Number(v);
    else if (k === "terrain_slope_max_deg") c.slopeDeg = Number(v);
    else if (k === "terrain_rough_max_m") c.roughM = Number(v);
    else if (k === "obs_noise" || k === "imu_gyro_bias_rad_s") c.noise = true;
  }
  return c;
}

// Rough ground (docs/unite/tools/unite_terrain.py, 2026-12-02): one 32 x 32 m rocky heightfield on a mocap body, parked
// 1 m under the floor; an episode with roughness r raises it so its highest r metres poke through, shifted up to 8 m
// sideways, and lifts the creature r clear of it, exactly as unite_eval's rough corner does. The heights come from
// wwwroot/data/unite (unite_terrain.py --web: the trainer's field as uint16) and the body goes last in the model, so
// every creature body and geom keeps its id. Without the terrain files the model is the bare scene and rough
// ground falls back to the old drop onto the flat floor.
export const TERRAIN_NAME = "unite_terrain";
export const GANTRY_BODY = "unite_gantry";

// UNITE v3.2 posture physics constants (docs/unite/postures.json, posture_version 3).
const POSTURE_DEFAULTS = Object.freeze({
  gantry: { hangClearanceM: 0.18, weldSolref: [0.03, 1.0], anchorDriftMaxM: 0.05 },
  supine: { dropClearanceM: 0.02, settleS: 1.5, upMin: 0.5 },
});

/** Default commands and live-player presets for UNITE v3.2 posture skills (docs/unite/postures.json). */
export const POSTURE_COMMANDS = Object.freeze({
  arm_wave: {
    default: [0.225, 0.5, 0.0],
    presets: [
      { label: "Right arm", cmd: [0.225, 0.5, 0.0] },
      { label: "Left arm", cmd: [0.225, -0.5, 0.0] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  leg_swing: {
    default: [0.425, 0.7, 0.0],
    presets: [
      { label: "Hip pitch", cmd: [0.425, 0.7, 0.0] },
      { label: "Hip roll", cmd: [0.425, 0.7, 0.8] },
      { label: "Hip yaw", cmd: [0.425, 0.7, -0.8] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  air_step: {
    default: [0.45, 0.0, 0.0],
    presets: [
      { label: "Step", cmd: [0.45, 0.0, 0.0] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  gantry_hold: {
    default: [0.0, 0.0, 0.0],
    presets: [{ label: "Hold still", cmd: [0.0, 0.0, 0.0] }],
  },
  head_look: {
    default: [0.12, 0.7, 0.0],
    presets: [
      { label: "Nod", cmd: [0.12, 0.7, 0.0] },
      { label: "Look around", cmd: [0.12, 0.7, 0.8] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  waist_twist: {
    default: [0.3, 0.7, 0.0],
    presets: [
      { label: "Twist", cmd: [0.3, 0.7, 0.0] },
      { label: "Lean side to side", cmd: [0.3, 0.7, 0.8] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  arm_reach: {
    default: [0.17, 0.5, 0.0],
    presets: [
      { label: "Right arm", cmd: [0.17, 0.5, 0.0] },
      { label: "Left arm", cmd: [0.17, -0.5, 0.0] },
      { label: "Both arms", cmd: [0.17, 0.2, 0.0] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  cheer: {
    default: [0.225, 0.0, 0.0],
    presets: [
      { label: "Cheer", cmd: [0.225, 0.0, 0.0] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  elbow_curl: {
    default: [0.3, 0.7, 0.0],
    presets: [
      { label: "Curl", cmd: [0.3, 0.7, 0.0] },
      { label: "Full curl", cmd: [0.3, 1.0, 0.0] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  wrist_turn: {
    default: [0.3, 0.7, 0.0],
    presets: [
      { label: "Wrists", cmd: [0.3, 0.7, 0.0] },
      { label: "Upper arms", cmd: [0.3, 0.7, 0.8] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  air_squat: {
    default: [0.3, 0.75, 0.0],
    presets: [
      { label: "Squat", cmd: [0.3, 0.75, 0.0] },
      { label: "Deep squat", cmd: [0.3, 1.0, 0.0] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  ankle_flex: {
    default: [0.375, 0.7, 0.0],
    presets: [
      { label: "Point and flex", cmd: [0.375, 0.7, 0.0] },
      { label: "Tilt", cmd: [0.375, 0.7, 0.8] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  air_march: {
    default: [0.45, 0.0, 0.0],
    presets: [
      { label: "March", cmd: [0.45, 0.0, 0.0] },
      { label: "Fast march", cmd: [0.6, 0.0, 0.0] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  air_kick: {
    default: [0.3, 0.5, 0.0],
    presets: [
      { label: "Right kick", cmd: [0.3, 0.5, 0.0] },
      { label: "Left kick", cmd: [0.3, -0.5, 0.0] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  supine_leg_cycle: {
    default: [0.275, 0.75, 0.0],
    presets: [
      { label: "Pedal", cmd: [0.275, 0.75, 0.0] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  supine_arm_raise: {
    default: [0.275, 0.5, 0.0],
    presets: [
      { label: "Right arm", cmd: [0.275, 0.5, 0.0] },
      { label: "Left arm", cmd: [0.275, -0.5, 0.0] },
      { label: "Still", cmd: [0.0, 0.0, 0.0] },
    ],
  },
  supine_hold: {
    default: [0.0, 0.0, 0.0],
    presets: [{ label: "Hold still", cmd: [0.0, 0.0, 0.0] }],
  },
});

/** scene.xml with a gantry mocap anchor and pelvis weld equality appended (unite_posture.add_to_spec). */
export function sceneWithGantry(sceneXml, rootBody, solref = POSTURE_DEFAULTS.gantry.weldSolref) {
  const add =
    `<worldbody><body name="${GANTRY_BODY}" mocap="true" pos="0 0 1"/></worldbody>` +
    `<equality><weld name="unite_gantry_weld" body1="${GANTRY_BODY}" body2="${rootBody}" ` +
    `relpose="0 0 0 1 0 0 0" solref="${solref[0]} ${solref[1]}"/></equality>`;
  const end = sceneXml.lastIndexOf("</mujoco>");
  if (end < 0) throw new Error("scene.xml has no </mujoco>");
  return sceneXml.slice(0, end) + add + sceneXml.slice(end);
}

function firstBodyName(creatureXml) {
  const m = creatureXml.match(/<worldbody\b[^>]*>[\s\S]*?<body\b[^>]*\bname=["']([^"']+)["']/);
  return m ? m[1] : null;
}

function quatMul(a, b) {
  const [w1, x1, y1, z1] = a, [w2, x2, y2, z2] = b;
  return [
    w1 * w2 - x1 * x2 - y1 * y2 - z1 * z2,
    w1 * x2 + x1 * w2 + y1 * z2 - z1 * y2,
    w1 * y2 - x1 * z2 + y1 * w2 + z1 * x2,
    w1 * z2 + x1 * y2 - y1 * x2 + z1 * w2,
  ];
}

function lowestCollisionZ(model, data) {
  let low = Infinity;
  const body = model.geom_bodyid, mocap = model.body_mocapid;
  const contype = model.geom_contype, conaff = model.geom_conaffinity;
  const aabb = model.geom_aabb, xpos = data.geom_xpos, xmat = data.geom_xmat;
  for (let g = 0; g < model.ngeom; g++) {
    const b = body[g];
    if (b === 0 || mocap[b] >= 0 || (contype[g] === 0 && conaff[g] === 0)) continue;
    const g6 = g * 6, g3 = g * 3, g9 = g * 9;
    const cx = aabb[g6], cy = aabb[g6 + 1], cz = aabb[g6 + 2];
    const hx = aabb[g6 + 3], hy = aabb[g6 + 4], hz = aabb[g6 + 5];
    const zCentre = xpos[g3 + 2] + xmat[g9 + 6] * cx + xmat[g9 + 7] * cy + xmat[g9 + 8] * cz;
    const zHalf = Math.abs(xmat[g9 + 6]) * hx + Math.abs(xmat[g9 + 7]) * hy + Math.abs(xmat[g9 + 8]) * hz;
    if (zCentre - zHalf < low) low = zCentre - zHalf;
  }
  return low;
}

/** scene.xml with the terrain's hfield asset and parked mocap body appended (unite_terrain.add_to_spec). */
export function sceneWithTerrain(sceneXml, meta) {
  const n = meta.n, h = meta.half_size_m, name = meta.name ?? TERRAIN_NAME;
  const add =
    `<asset><hfield name="${name}" nrow="${n}" ncol="${n}" size="${h} ${h} ${meta.top_m} ${meta.base_m}"/></asset>` +
    `<worldbody><body name="${name}" mocap="true" pos="0 0 ${meta.off_z_m}">` +
    `<geom name="${name}" type="hfield" hfield="${name}" group="${meta.group}" rgba="${meta.rgba.join(" ")}"/>` +
    `</body></worldbody>`;
  const end = sceneXml.lastIndexOf("</mujoco>");
  if (end < 0) throw new Error("scene.xml has no </mujoco>");
  return sceneXml.slice(0, end) + add + sceneXml.slice(end);
}

/** Write the heights into the compiled model and give the terrain the floor's contact, as unite_terrain does. */
function fillTerrain(mujoco, model, meta, heights) {
  const hid = mujoco.mj_name2id(model, mujoco.mjtObj.mjOBJ_HFIELD.value, meta.name ?? TERRAIN_NAME);
  const tg = mujoco.mj_name2id(model, mujoco.mjtObj.mjOBJ_GEOM.value, meta.name ?? TERRAIN_NAME);
  const fl = mujoco.mj_name2id(model, mujoco.mjtObj.mjOBJ_GEOM.value, "floor");
  if (hid < 0 || tg < 0 || fl < 0) return false;
  const adr = model.hfield_adr[hid], data = model.hfield_data;
  for (let i = 0; i < heights.length; i++) data[adr + i] = heights[i] / 65535;
  const copy = (field, width) => {
    const a = model[field];
    for (let k = 0; k < width; k++) a[tg * width + k] = a[fl * width + k];
  };
  copy("geom_contype", 1); copy("geom_conaffinity", 1); copy("geom_condim", 1); copy("geom_priority", 1);
  copy("geom_friction", 3); copy("geom_solref", 2); copy("geom_solimp", 5); copy("geom_margin", 1); copy("geom_gap", 1);
  return true;
}

/**
 * Write the creature's files into the WASM file system under /unite/<id>/ and load scene.xml.
 * terrain = { meta: terrain.json, heights: Uint16Array } adds the rocky ground (see TERRAIN_NAME); null = bare scene.
 * posture = "standing" | "gantry" | "supine" (UNITE v3.2): gantry appends the mocap anchor + pelvis weld.
 */
export function loadModel(mujoco, creatureId, files, terrain = null, posture = "standing") {
  const root = `/unite/${creatureId}`;
  const fs = mujoco.FS;
  const mkdirs = (dir) => {
    let cur = "";
    for (const part of dir.split("/").filter(Boolean)) {
      cur += `/${part}`;
      try { fs.mkdir(cur); } catch { /* exists */ }
    }
  };
  for (const [rel, body] of Object.entries(files)) {
    const full = `${root}/${rel}`;
    mkdirs(full.slice(0, full.lastIndexOf("/")));
    fs.writeFile(full, body);
  }
  const needGantry = posture === "gantry";
  if (!terrain && !needGantry) return mujoco.MjModel.from_xml_path(`${root}/scene.xml`);
  let scene = typeof files["scene.xml"] === "string" ? files["scene.xml"] : new TextDecoder().decode(files["scene.xml"]);
  if (terrain) scene = sceneWithTerrain(scene, terrain.meta);
  if (needGantry) {
    const cxml = files["creature.xml"]
      ? (typeof files["creature.xml"] === "string" ? files["creature.xml"] : new TextDecoder().decode(files["creature.xml"]))
      : "";
    const rootBody = firstBodyName(cxml) ?? firstBodyName(scene);
    if (!rootBody) throw new Error("gantry posture: could not find root body name in creature.xml");
    scene = sceneWithGantry(scene, rootBody);
  }
  fs.writeFile(`${root}/scene_runtime.xml`, scene);
  const model = mujoco.MjModel.from_xml_path(`${root}/scene_runtime.xml`);
  if (terrain) fillTerrain(mujoco, model, terrain.meta, terrain.heights);
  return model;
}

/** Reapply the contract's physics option, as unite_eval._build_eval_model does (R15). */
export function applyContractPhysics(model, contract) {
  const opt = contract.physics.option;
  const o = model.opt;
  o.timestep = Number(opt.timestep);
  o.integrator = Number(opt.integrator);
  o.cone = Number(opt.cone);
  o.solver = Number(opt.solver);
  o.iterations = Number(opt.iterations);
  o.ls_iterations = Number(opt.ls_iterations);
  const g = o.gravity;
  g[0] = Number(opt.gravity[0]); g[1] = Number(opt.gravity[1]); g[2] = Number(opt.gravity[2]);
}

/** Role -> joint/qpos/qvel/actuator maps and float64 limits, mirroring unite_eval._joint_maps. */
export function jointMaps(mujoco, model, contract) {
  const roles = contract.roles.canonical_order;
  const n = roles.length;
  const mask = Int32Array.from(contract.roles.mask);
  const softF = Number(contract.action.soft_limit_factor ?? 0.9);
  const clip = contract.action.clip ?? [-5.0, 5.0];
  const m = {
    n, mask, roles,
    qpos: new Int32Array(n).fill(-1), qvel: new Int32Array(n).fill(-1), act: new Int32Array(n).fill(-1),
    def: new Float64Array(n), scale: new Float64Array(n).fill(0.25),
    softLo: new Float64Array(n).fill(-3.14), softHi: new Float64Array(n).fill(3.14),
    clipLo: Number(clip[0]), clipHi: Number(clip[1]),
  };
  const objJoint = mujoco.mjtObj.mjOBJ_JOINT.value;
  const trn = model.actuator_trnid; // nu x 2, row-major
  const actByJoint = new Map();
  for (let a = 0; a < model.nu; a++) actByJoint.set(trn[a * 2], a);
  const qposadr = model.jnt_qposadr;
  const dofadr = model.jnt_dofadr;
  for (const j of contract.morphology.joints) {
    const ri = roles.indexOf(j.role);
    if (!j.role || ri < 0) continue;
    const jid = mujoco.mj_name2id(model, objJoint, j.name);
    if (jid < 0) continue;
    m.qpos[ri] = qposadr[jid];
    m.qvel[ri] = dofadr[jid];
    if (actByJoint.has(jid)) m.act[ri] = actByJoint.get(jid);
    m.def[ri] = Number(j.default ?? 0) || 0;
    m.scale[ri] = Number(j.action_scale ?? 0.25) || 0.25;
    const lim = j.limits ?? j.range;
    if (lim && lim.length === 2) {
      const lo = Number(lim[0]), hi = Number(lim[1]);
      const mid = 0.5 * (lo + hi), half = 0.5 * (hi - lo) * softF;
      m.softLo[ri] = mid - half;
      m.softHi[ri] = mid + half;
    }
  }
  return m;
}

/** Projected gravity z, as role_obs.projected_gravity computes it from the pelvis quaternion. */
function projectedGravityZ(w, x, y, z) {
  const n = w * w + x * x + y * y + z * z;
  if (n < 1e-12) return -1;
  return -(1 - (2 / n) * (x * x + y * y));
}

/**
 * The model's actual gravity direction in the pelvis frame (R^T g/|g|), what a real IMU reads. A slope is gravity
 * tilted under a flat floor, so the quaternion-only projected gravity would call the floor normal "down"; the eval
 * (unite_eval.gravity_in_body) and trainer use this since 2026-12-01. Only used while a slope is set, so the flat
 * path stays bit-identical to the generated runtime.
 */
function gravityInBody(w, x, y, z, g) {
  const n = w * w + x * x + y * y + z * z;
  const gn = Math.hypot(g[0], g[1], g[2]);
  if (n < 1e-12 || gn < 1e-12) return [0, 0, -1];
  const s = 2 / n;
  // Rotation matrix R (body -> world) from the quaternion; R^T v takes a world vector into the body frame.
  const r00 = 1 - s * (y * y + z * z), r01 = s * (x * y - z * w), r02 = s * (x * z + y * w);
  const r10 = s * (x * y + z * w), r11 = 1 - s * (x * x + z * z), r12 = s * (y * z - x * w);
  const r20 = s * (x * z - y * w), r21 = s * (y * z + x * w), r22 = 1 - s * (x * x + y * y);
  const vx = g[0] / gn, vy = g[1] / gn, vz = g[2] / gn;
  return [r00 * vx + r10 * vy + r20 * vz, r01 * vx + r11 * vy + r21 * vz, r02 * vx + r12 * vy + r22 * vz];
}

export class UniteSim {
  /**
   * @param {object} o
   * @param {any} o.mujoco      the loaded @mujoco/mujoco module
   * @param {any} o.model       MjModel from loadModel()
   * @param {object} o.contract the creature's contract.json
   * @param {object} o.runtime  the generated runtime module (buildObs, N_OBS, ...)
   * @param {(obs: Float32Array) => Promise<Float32Array>|Float32Array} [o.policy] brain; omitted = zero action
   * @param {number[]} [o.command] [vx, vy, wz], constant (render_brain.py uses a constant command too)
   * @param {{fallHeightFrac:number, fallUprightMin:number}} [o.termination]
   */
  constructor({ mujoco, model, contract, runtime, policy = null, command = [0, 0, 0], termination = FALL_DEFAULTS,
    noiseStd = NOISE_DEFAULTS, posture = "standing" }) {
    this.mujoco = mujoco;
    this.model = model;
    this.contract = contract;
    this.runtime = runtime;
    this.policy = policy;
    this.posture = posture || "standing";
    this.command = Float64Array.from(command);
    const locoTerm = contract.locomotion?.termination;
    this.term = locoTerm
      ? { fallHeightFrac: Number(locoTerm.fall_height_frac), fallUprightMin: Number(locoTerm.fall_upright_min) }
      : termination;
    applyContractPhysics(model, contract);
    this.data = new mujoco.MjData(model);
    this.maps = jointMaps(mujoco, model, contract);
    this.controlDt = Number(contract.physics.control_dt);
    this.decimation = Number(contract.physics.decimation);
    const n = this.maps.n;
    const gSlot = contract.observation?.slots?.find((s) => s.name === "projected_gravity");
    this.gravitySlot = gSlot ? Number(gSlot.start) : 3 * n + 3;
    this.prevAction = new Float32Array(n);
    this.obs = new Float32Array(runtime.N_OBS);
    this.jp = new Float64Array(n);
    this.jv = new Float64Array(n);
    this.noiseStd = { ...NOISE_DEFAULTS, ...noiseStd };
    this.base = {
      friction: Float64Array.from(model.geom_friction),
      mass: Float64Array.from(model.body_mass),
      forcerange: Float64Array.from(model.actuator_forcerange),
      gravity: Float64Array.from(model.opt.gravity),
      solref: Float64Array.from(model.geom_solref),
    };
    this.safetySling = false;
    this.hardwareFidelity = false;
    this.autonomyGuard = false;
    this.arenaPreset = "lab";
    this.baseHeights = null;
    this.lastAction = new Float32Array(n);
    this.jitterEma = 0;
    this.actionBuf = new AsyncActionBuffer(n, this.maps.def, 16.0);
    this.safeStopActive = false;
    this._bioEnergyJ = 0;
    this._bioDistM = 0;
    this._bioPrevX = null;
    this._bioPrevY = null;
    this._bioLeftLoad = 0;
    this._bioRightLoad = 0;
    this._lrPairs = [];
    const roleIndex = new Map();
    this.maps.roles.forEach((r, idx) => roleIndex.set(String(r).toLowerCase(), idx));
    const seenPairs = new Set();
    for (const [rName, idx] of roleIndex) {
      if (seenPairs.has(idx)) continue;
      const mirror = rName.startsWith("left_") ? `right_${rName.slice(5)}`
        : rName.startsWith("l_") ? `r_${rName.slice(2)}`
          : rName.includes("_left_") ? rName.replace("_left_", "_right_") : null;
      if (mirror && roleIndex.has(mirror) && roleIndex.get(mirror) !== idx) {
        const j = roleIndex.get(mirror);
        this._lrPairs.push([idx, j]);
        seenPairs.add(idx);
        seenPairs.add(j);
      }
    }
    let tm = 0;
    for (let i = 1; i < this.base.mass.length; i++) tm += this.base.mass[i];
    this.totalMass = tm > 0 ? tm : 1;
    const bodyScaleM = Number(contract.locomotion?.body_scale_m ?? 0.7);
    this.sizeScale = Math.min(1.0, Math.max(0.15, bodyScaleM / 0.5));
    const tb = mujoco.mj_name2id(model, mujoco.mjtObj.mjOBJ_BODY.value, TERRAIN_NAME);
    const th = mujoco.mj_name2id(model, mujoco.mjtObj.mjOBJ_HFIELD.value, TERRAIN_NAME);
    this.terrain = tb >= 0 && th >= 0 && model.body_mocapid[tb] >= 0
      ? {
        body: tb, mocap: model.body_mocapid[tb], hfield: th,
        adr: model.hfield_adr[th], nrow: model.hfield_nrow[th], ncol: model.hfield_ncol[th],
        top: model.hfield_size[th * 4 + 2], offZ: model.body_pos[tb * 3 + 2], shiftMax: 8.0,
      }
      : null;
    if (this.terrain) {
      const len = this.terrain.nrow * this.terrain.ncol;
      this.baseHeights = Float32Array.from(model.hfield_data.subarray(this.terrain.adr, this.terrain.adr + len));
    }
    const gb = mujoco.mj_name2id(model, mujoco.mjtObj.mjOBJ_BODY.value, GANTRY_BODY);
    this.gantryMocap = gb >= 0 ? model.body_mocapid[gb] : -1;
    this.supineState = this.posture === "supine" ? this._computeSupineState() : null;
    this.cond = { ...NOMINAL };
    this.gyroBias = [0, 0, 0];
    this.queue = [];
    this.reset();
    this.homeZ = model.nq >= 3 ? this.data.qpos[2] : 0.7;
  }

  /** Settle the standing keyframe rotated onto its back, matching unite_posture.key_state(..., "supine"). */
  _computeSupineState() {
    const { mujoco, model, data, maps } = this;
    mujoco.mj_resetData(model, data);
    if (model.nkey > 0) mujoco.mj_resetDataKeyframe(model, data, 0);
    if (this.terrain) {
      const i3 = this.terrain.mocap * 3;
      data.mocap_pos[i3] = 0; data.mocap_pos[i3 + 1] = 0; data.mocap_pos[i3 + 2] = this.terrain.offZ;
    }
    mujoco.mj_forward(model, data);
    const half = -0.25 * Math.PI;
    const q = data.qpos;
    const rotQ = quatMul([q[3], q[4], q[5], q[6]], [Math.cos(half), 0, Math.sin(half), 0]);
    q[3] = rotQ[0]; q[4] = rotQ[1]; q[5] = rotQ[2]; q[6] = rotQ[3];
    mujoco.mj_forward(model, data);
    const low = lowestCollisionZ(model, data);
    if (Number.isFinite(low)) q[2] -= low - POSTURE_DEFAULTS.supine.dropClearanceM;
    mujoco.mj_forward(model, data);
    for (let i = 0; i < maps.n; i++) if (maps.act[i] >= 0) data.ctrl[maps.act[i]] = maps.def[i];
    const settleSteps = Math.round(POSTURE_DEFAULTS.supine.settleS / model.opt.timestep);
    for (let s = 0; s < settleSteps; s++) mujoco.mj_step(model, data);
    data.qvel.fill(0);
    // Body 1 rotation matrix R (row-major 3x3): up_body = R^T [0, 0, 1] = third row of R.
    const xmat = data.xmat;
    const ux = xmat[9 + 6], uy = xmat[9 + 7], uz = xmat[9 + 8];
    const un = Math.max(1e-9, Math.hypot(ux, uy, uz));
    return { qpos: Float64Array.from(data.qpos), upBody: [ux / un, uy / un, uz / un] };
  }

  /**
   * Put the body in an envelope condition (see the header). Model changes apply at once; the latency queue and
   * the rough-ground drop take effect from the next reset, as in the eval.
   */
  setConditions(c) {
    const cond = { ...NOMINAL, ...c };
    if (this.posture !== "standing") {
      // postures.json not_applicable: no push, slope, or rough ground for gantry or supine; gantry also ignores floor friction
      cond.pushMps = 0;
      cond.slopeDeg = 0;
      cond.roughM = 0;
      if (this.posture === "gantry") cond.friction = null;
    }
    const m = this.model, b = this.base;
    const fr = m.geom_friction, mass = m.body_mass, frange = m.actuator_forcerange, g = m.opt.gravity;
    fr.set(b.friction);
    if (cond.friction != null) for (let i = 0; i < m.ngeom; i++) fr[i * 3] = cond.friction;
    mass.set(b.mass);
    if (m.nbody > 1) mass[1] = Math.max(0.05 * b.mass[1], b.mass[1] + cond.payloadMassFrac * this.totalMass);
    for (let i = 0; i < frange.length; i++) frange[i] = b.forcerange[i] * cond.motorScale;
    const gz = Math.abs(b.gravity[2]), rad = cond.slopeDeg * Math.PI / 180, hdg = cond.slopeHeadingDeg * Math.PI / 180;
    if (cond.slopeDeg > 0) {
      g[0] = gz * Math.sin(rad) * Math.cos(hdg); g[1] = gz * Math.sin(rad) * Math.sin(hdg); g[2] = -gz * Math.cos(rad);
    } else {
      g[0] = b.gravity[0]; g[1] = b.gravity[1]; g[2] = b.gravity[2];
    }
    const gb = this.noiseStd.gyro_bias;
    this.gyroBias = cond.noise ? [0, 1, 2].map(() => (Math.random() * 2 - 1) * gb) : [0, 0, 0];
    this.cond = cond;
  }

  get conditions() { return { ...this.cond }; }

  /** Home keyframe (or posture reset pose), role joints at their defaults, no noise. */
  reset() {
    const { mujoco, model, data, maps } = this;
    mujoco.mj_resetData(model, data);
    if (this.posture === "supine" && this.supineState) {
      data.qpos.set(this.supineState.qpos);
    } else if (model.nkey > 0) {
      mujoco.mj_resetDataKeyframe(model, data, 0);
    }
    const qpos = data.qpos;
    if (this.posture === "gantry" && model.nq >= 3) {
      qpos[2] += POSTURE_DEFAULTS.gantry.hangClearanceM;
    }
    for (let i = 0; i < maps.n; i++) if (maps.qpos[i] >= 0) qpos[maps.qpos[i]] = maps.def[i];
    data.qvel.fill(0);
    const rough = this.posture === "standing" ? this.cond.roughM * this.sizeScale : 0;
    if (this.terrain) {
      // unite_eval's rough corner: the field risen `rough` through the floor at a random shift, the body lifted clear
      const t = this.terrain, mp = data.mocap_pos, i3 = t.mocap * 3;
      if (this.arenaPreset === "stairs") {
        mp[i3] = 0; mp[i3 + 1] = 0; mp[i3 + 2] = 0;
        if (model.nq >= 3) qpos[2] += 0.02;
      } else if (rough > 0) {
        const s = Math.min(1, rough / t.top);
        mp[i3] = (2 * Math.random() - 1) * t.shiftMax;
        mp[i3 + 1] = (2 * Math.random() - 1) * t.shiftMax;
        mp[i3 + 2] = -(1 - s) * t.top;
        if (model.nq >= 3) qpos[2] += rough;
      } else {
        mp[i3] = 0; mp[i3 + 1] = 0; mp[i3 + 2] = t.offZ;
      }
    } else if (rough > 0 && model.nq >= 3) {
      qpos[2] += Math.random() * rough; // no terrain files: the pre-2026-12-02 drop onto the flat floor
    }
    if (this.gantryMocap >= 0 && model.nq >= 7) {
      const m3 = this.gantryMocap * 3, m4 = this.gantryMocap * 4;
      data.mocap_pos[m3] = qpos[0]; data.mocap_pos[m3 + 1] = qpos[1]; data.mocap_pos[m3 + 2] = qpos[2];
      data.mocap_quat[m4] = qpos[3]; data.mocap_quat[m4 + 1] = qpos[4];
      data.mocap_quat[m4 + 2] = qpos[5]; data.mocap_quat[m4 + 3] = qpos[6];
    }
    mujoco.mj_forward(model, data);
    this.prevAction.fill(0);
    this.lastAction.fill(0);
    this.jitterEma = 0;
    this.actionBuf.reset();
    this.safeStopActive = false;
    this._bioEnergyJ = 0;
    this._bioDistM = 0;
    this._bioPrevX = model.nq >= 2 ? data.qpos[0] : 0;
    this._bioPrevY = model.nq >= 2 ? data.qpos[1] : 0;
    this._bioLeftLoad = 0;
    this._bioRightLoad = 0;
    const delay = Math.round(this.cond.latencyMs / (this.controlDt * 1000));
    this.queue = Array.from({ length: delay }, () => new Float32Array(maps.n));
    this.pushIn = Math.max(1, Math.round(5.0 / this.controlDt));
    this.gaitPhase = 0;
    this.steps = 0;
    this.fellAtStep = null;
  }

  /** The 131-float observation for the current state. */
  observe() {
    const { data, maps, runtime } = this;
    const qpos = data.qpos, qvel = data.qvel;
    for (let i = 0; i < maps.n; i++) {
      this.jp[i] = maps.qpos[i] >= 0 ? qpos[maps.qpos[i]] : maps.def[i];
      this.jv[i] = maps.qvel[i] >= 0 ? qvel[maps.qvel[i]] : 0;
    }
    const quat = this.model.nq >= 7 ? [qpos[3], qpos[4], qpos[5], qpos[6]] : [1, 0, 0, 0];
    const angvel = this.model.nv >= 6 ? [qvel[3], qvel[4], qvel[5]] : [0, 0, 0];
    const ns = this.noiseStd;
    if (this.cond.noise) {
      for (let i = 0; i < maps.n; i++) {
        if (maps.qpos[i] >= 0) this.jp[i] += gauss(ns.joint_pos_rel);
        if (maps.qvel[i] >= 0) this.jv[i] += gauss(ns.joint_vel);
      }
      for (let k = 0; k < 3; k++) angvel[k] += this.gyroBias[k] + gauss(ns.base_ang_vel);
    }
    const obs = runtime.buildObs(this.jp, this.jv, quat, angvel, this.prevAction, this.command, this.gaitPhase, this.obs);
    if (this.cond.slopeDeg > 0) {
      const gb = gravityInBody(quat[0], quat[1], quat[2], quat[3], this.model.opt.gravity);
      for (let k = 0; k < 3; k++) obs[this.gravitySlot + k] = gb[k];
    }
    if (this.cond.noise) for (let k = 0; k < 3; k++) obs[this.gravitySlot + k] += gauss(ns.projected_gravity);
    return obs;
  }

  /** One control step: observe, ask the brain, write the PD targets, `decimation` physics steps. */
  async step() {
    const { mujoco, model, data, maps } = this;
    const obs = this.observe();
    let act;
    if (this.policy) {
      if (this.autonomyGuard) {
        const seq = this.actionBuf.nextDispatchSeq();
        const t0 = typeof performance !== "undefined" ? performance.now() : 0;
        const raw = await this.policy(obs);
        const dtMs = typeof performance !== "undefined" ? performance.now() - t0 : 0;
        const fresh = this.actionBuf.ingest(seq, raw, dtMs);
        const res = this.actionBuf.consume(fresh);
        act = res.action;
        this.safeStopActive = res.safeStop;
      } else {
        act = await this.policy(obs);
      }
    } else {
      act = new Float32Array(maps.n);
    }
    // Latency: the eval's deque of delay + 1 actions, oldest applied. With no delay it is the action itself.
    let applied = act;
    if (this.queue.length > 0) {
      this.queue.push(Float32Array.from(act.subarray ? act.subarray(0, maps.n) : act));
      applied = this.queue.shift();
    }
    const ctrl = data.ctrl;
    let deltaSq = 0;
    for (let i = 0; i < maps.n; i++) {
      const ai = maps.act[i];
      if (ai < 0) continue;
      if (maps.mask[i] === 0) {
        ctrl[ai] = maps.def[i];
      } else {
        let a = Math.min(maps.clipHi, Math.max(maps.clipLo, applied[i]));
        // Optional #1 deterministic action slew-rate safety filter (strictly off during parity())
        if (this.autonomyGuard) {
          const maxDelta = 0.45;
          const diff = a - this.lastAction[i];
          if (diff > maxDelta) a = this.lastAction[i] + maxDelta;
          else if (diff < -maxDelta) a = this.lastAction[i] - maxDelta;
        }
        // Optional R1 hardware fidelity: gearbox backlash deadband + BEMF actuator_forcerange roll-off
        if (this.hardwareFidelity) {
          if (Math.abs(a - this.lastAction[i]) < 0.015) a = this.lastAction[i];
          const jv = maps.qvel[i] >= 0 ? Math.abs(data.qvel[maps.qvel[i]]) : 0;
          const bemf = jv <= 6.5 ? 1.0 : Math.max(0.1, 1.0 - (jv - 6.5) / 9.5);
          const motorScale = this.cond.motorScale ?? 1.0;
          model.actuator_forcerange[ai * 2] = this.base.forcerange[ai * 2] * motorScale * bemf;
          model.actuator_forcerange[ai * 2 + 1] = this.base.forcerange[ai * 2 + 1] * motorScale * bemf;
        }
        const d = a - this.lastAction[i];
        deltaSq += d * d;
        this.lastAction[i] = a;
        const q = maps.def[i] + a * maps.scale[i];
        ctrl[ai] = Math.min(maps.softHi[i], Math.max(maps.softLo[i], q));
      }
    }
    const rmsDelta = Math.sqrt(deltaSq / Math.max(1, maps.n));
    this.jitterEma = 0.85 * this.jitterEma + 0.15 * rmsDelta;
    this.prevAction.set(act.subarray ? act.subarray(0, maps.n) : act);
    if (this.cond.pushMps > 0 && --this.pushIn <= 0) {
      const ang = Math.random() * 2 * Math.PI;
      const spd = this.cond.pushMps * this.sizeScale;
      this.push(spd * Math.cos(ang), spd * Math.sin(ang));
      this.pushIn = Math.max(1, Math.round(5.0 / this.controlDt));
    }
    for (let k = 0; k < this.decimation; k++) {
      if (this.safetySling && model.nq >= 3 && model.nv >= 3) {
        const minZ = 0.86 * this.homeZ;
        if (data.qpos[2] < minZ) {
          const pull = (minZ - data.qpos[2]) * this.totalMass * 120 - data.qvel[2] * this.totalMass * 16;
          data.qfrc_applied[2] = Math.max(0, pull);
        } else {
          data.qfrc_applied[2] = 0;
        }
      } else if (data.qfrc_applied && data.qfrc_applied.length >= 3 && data.qfrc_applied[2] !== 0) {
        data.qfrc_applied[2] = 0;
      }
      mujoco.mj_step(model, data);
    }
    this.steps += 1;
    if (this.posture !== "standing") {
      // unite_posture.advance_phase: advances at cmd[0] Hz while active (norm >= 0.1), sits at 0 while still
      if (Math.hypot(this.command[0], this.command[1], this.command[2]) >= 0.1) {
        const next = this.gaitPhase + this.controlDt * this.command[0];
        this.gaitPhase = next >= 1.0 ? next - 1.0 : next;
      } else {
        this.gaitPhase = 0;
      }
    } else {
      this.gaitPhase = (this.gaitPhase + this.controlDt / 0.8) % 1.0;
    }
    if (this.fellAtStep === null && this.fallen()) this.fellAtStep = this.steps;
  }

  /** R36 / R49 termination test (reported, not acted on). */
  fallen() {
    const q = this.data.qpos;
    if (this.model.nq < 7) return false;
    if (!Number.isFinite(q[2])) return true;
    if (this.posture === "gantry") {
      if (this.gantryMocap < 0) return false;
      const m3 = this.gantryMocap * 3, mp = this.data.mocap_pos;
      const drift = Math.hypot(q[0] - mp[m3], q[1] - mp[m3 + 1], q[2] - mp[m3 + 2]);
      return drift > POSTURE_DEFAULTS.gantry.anchorDriftMaxM;
    }
    if (this.posture === "supine") {
      const gb = gravityInBody(q[3], q[4], q[5], q[6], this.model.opt.gravity);
      const ub = this.supineState?.upBody ?? [1, 0, 0];
      const up = -(gb[0] * ub[0] + gb[1] * ub[1] + gb[2] * ub[2]);
      return up < POSTURE_DEFAULTS.supine.upMin;
    }
    const gz = this.cond.slopeDeg > 0
      ? gravityInBody(q[3], q[4], q[5], q[6], this.model.opt.gravity)[2]
      : projectedGravityZ(q[3], q[4], q[5], q[6]);
    const tooLow = this.term.fallHeightFrac > 0 && q[2] < this.term.fallHeightFrac * this.homeZ;
    const tilted = this.term.fallUprightMin > 0 && Math.abs(gz) < this.term.fallUprightMin;
    return tooLow || tilted;
  }

  /** A shove: add a horizontal velocity to the root, as the trainer's push does. */
  push(vx, vy, vz = 0) {
    if (this.model.nv < 3) return;
    this.data.qvel[0] += vx;
    this.data.qvel[1] += vy;
    if (vz) this.data.qvel[2] += vz;
  }

  /** Toggle virtual overhead gantry safety sling (prevents hard slams during R1 testing). */
  setSafetySling(enabled) {
    this.safetySling = !!enabled;
    if (!this.safetySling && this.data?.qfrc_applied?.length >= 3) this.data.qfrc_applied[2] = 0;
  }

  /** Toggle Unitree R1 actuator BEMF / backlash hardware fidelity layer. */
  setHardwareFidelity(enabled) {
    this.hardwareFidelity = !!enabled;
    if (!this.hardwareFidelity && this.model && this.base?.forcerange) {
      const motorScale = this.cond.motorScale ?? 1.0;
      for (let i = 0; i < this.base.forcerange.length; i++) {
        this.model.actuator_forcerange[i] = this.base.forcerange[i] * motorScale;
      }
    }
  }

  /** Toggle bounded autonomy safety guard (slew-rate limiter + async deadline watchdog + 3-tier stale fallback). */
  setAutonomyGuard(enabled) {
    this.autonomyGuard = !!enabled;
    this.actionBuf.reset();
    this.safeStopActive = false;
  }

  /** Update the UNITE contract's velocity_commands slot ([vx, vy, wz]) from autonomy or posture presets. */
  setCommand(vx, vy, wz) {
    if (Array.isArray(vx) || ArrayBuffer.isView(vx)) {
      [vx, vy, wz] = vx;
    }
    this.command[0] = Math.max(-1.5, Math.min(1.5, Number(vx) || 0));
    this.command[1] = Math.max(-1.0, Math.min(1.0, Number(vy) || 0));
    this.command[2] = Math.max(-1.5, Math.min(1.5, Number(wz) || 0));
    if (this.posture !== "standing" && Math.hypot(this.command[0], this.command[1], this.command[2]) < 0.1) {
      this.gaitPhase = 0;
    }
  }

  /** Switch PCG arena surface/heightfield preset ("lab", "court", "track", "stairs", "soft_mat", "night_glare"). */
  setArena(preset) {
    this.arenaPreset = preset || "lab";
    const m = this.model;
    m.geom_solref.set(this.base.solref);
    if (this.arenaPreset === "soft_mat") {
      // Soft compliant mat: longer contact time constant (0.048 s) & lower damping for springy ground response
      for (let g = 0; g < m.ngeom; g++) {
        m.geom_solref[g * 2] = 0.048;
        m.geom_solref[g * 2 + 1] = 0.72;
      }
    }
    if (this.terrain && this.baseHeights) {
      const { adr, nrow, ncol } = this.terrain;
      const hd = m.hfield_data;
      if (this.arenaPreset === "stairs") {
        // Deterministic PCG stepped curb & stair field (matches docs/unite/tools/unite_pcg.py)
        for (let r = 0; r < nrow; r++) {
          for (let c = 0; c < ncol; c++) {
            const dx = Math.abs(c - ncol / 2) * 0.04;
            const dy = Math.abs(r - nrow / 2) * 0.04;
            const dist = Math.max(dx, dy);
            const h = dist < 0.8 ? 0.0 : Math.min(1.0, Math.floor((dist - 0.8) / 0.45) * 0.34);
            hd[adr + r * ncol + c] = h;
          }
        }
      } else {
        hd.set(this.baseHeights, adr);
      }
    }
    return this.terrain
      ? Uint16Array.from(m.hfield_data.subarray(this.terrain.adr, this.terrain.adr + this.terrain.nrow * this.terrain.ncol),
        (v) => Math.max(0, Math.min(65535, Math.round(v * 65535))))
      : null;
  }

  /** Extract live biomechanical diagnostics: CoM, ZMP, contacts/GRF, torque saturation, joint vel & chatter. */
  readTelemetry() {
    const { model, data, maps } = this;
    // Center of mass from mass-weighted body positions
    let mx = 0, my = 0, mz = 0, mt = 0;
    const xpos = data.xpos, bmass = model.body_mass;
    for (let b = 1; b < model.nbody; b++) {
      const w = bmass[b];
      if (w <= 0) continue;
      mx += xpos[b * 3] * w;
      my += xpos[b * 3 + 1] * w;
      mz += xpos[b * 3 + 2] * w;
      mt += w;
    }
    const com = mt > 0 ? [mx / mt, my / mt, mz / mt] : [0, 0, this.homeZ];

    // Actuator torque saturation, per-joint ratios, mechanical power & L/R symmetry
    let peakTorqueRatio = 0;
    let velSum = 0;
    let velCount = 0;
    let stepPowerW = 0;
    const fr = model.actuator_forcerange;
    const af = data.actuator_force;
    const jointTorqueRatios = new Array(model.nu);
    for (let a = 0; a < model.nu; a++) {
      const hi = Math.max(Math.abs(fr[a * 2]), Math.abs(fr[a * 2 + 1]));
      let r = 0;
      if (hi > 1e-6 && af) {
        r = Math.min(1.5, Math.abs(af[a]) / hi);
        if (r > peakTorqueRatio) peakTorqueRatio = r;
      }
      jointTorqueRatios[a] = Math.round(r * 1000) / 1000;
    }
    for (let i = 0; i < maps.n; i++) {
      if (maps.qvel[i] >= 0) {
        const qv = Math.abs(data.qvel[maps.qvel[i]]);
        velSum += qv;
        velCount += 1;
        if (maps.act[i] >= 0 && af) {
          stepPowerW += Math.abs(af[maps.act[i]]) * qv;
        }
      }
    }
    const meanJointVel = velCount > 0 ? velSum / velCount : 0;
    if (this.steps > 0) {
      this._bioEnergyJ += stepPowerW * this.controlDt;
      if (this._bioPrevX !== null && this._bioPrevY !== null) {
        this._bioDistM += Math.hypot(com[0] - this._bioPrevX, com[1] - this._bioPrevY);
      }
      this._bioPrevX = com[0];
      this._bioPrevY = com[1];
      for (const [li, ri] of this._lrPairs) {
        const la = maps.act[li], ra = maps.act[ri];
        if (la >= 0 && ra >= 0 && la < jointTorqueRatios.length && ra < jointTorqueRatios.length) {
          this._bioLeftLoad += jointTorqueRatios[la];
          this._bioRightLoad += jointTorqueRatios[ra];
        }
      }
    }
    const cot = this._bioDistM >= 0.25 && this._bioEnergyJ > 0
      ? Math.round((this._bioEnergyJ / (this.totalMass * 9.81 * this._bioDistM)) * 100) / 100
      : null;
    const lrDenom = 0.5 * (this._bioLeftLoad + this._bioRightLoad);
    const gaitSymmetryPct = lrDenom > 1e-4
      ? Math.round((Math.abs(this._bioLeftLoad - this._bioRightLoad) / lrDenom) * 1000) / 10
      : null;

    // Ground contacts & approximate GRF / ZMP
    const contacts = [];
    const ncon = Math.min(data.ncon ?? 0, 12);
    const terrainBody = this.terrain?.body ?? -1;
    let zmpX = 0, zmpY = 0, zmpW = 0, maxSlip = 0;
    for (let i = 0; i < ncon; i++) {
      let con = null;
      try {
        con = data.contact.get(i);
        const p = con.pos;
        const f = con.frame;
        const g1 = con.geom1, g2 = con.geom2;
        const b1 = model.geom_bodyid[g1], b2 = model.geom_bodyid[g2];
        const b = (b1 === 0 || b1 === terrainBody) ? b2 : b1;
        const dist = con.dist;
        const fn = Math.max(25, Math.min(900, Math.abs(Math.min(0, dist)) * 18000 + (this.totalMass * 9.81) / Math.max(1, ncon)));
        const vx = b > 0 && b !== terrainBody && data.cvel ? data.cvel[b * 6 + 3] : 0;
        const vy = b > 0 && b !== terrainBody && data.cvel ? data.cvel[b * 6 + 4] : 0;
        const slip = Math.hypot(vx, vy);
        if (slip > maxSlip) maxSlip = slip;
        const flip = f[2] < 0 ? -1 : 1;
        let nx = f[0] * flip, ny = f[1] * flip, nz = f[2] * flip;
        if (nz <= 0.2) { nx = 0; ny = 0; nz = 1; }
        contacts.push({
          px: p[0], py: p[1], pz: p[2],
          fx: nx * fn - vx * 12, fy: ny * fn - vy * 12, fz: nz * fn,
          fn, slip,
        });
        zmpX += p[0] * fn;
        zmpY += p[1] * fn;
        zmpW += fn;
      } catch {
        break;
      } finally {
        con?.delete?.();
      }
    }
    const zmp = zmpW > 1e-3 ? [zmpX / zmpW, zmpY / zmpW] : null;
    const marginM = computeSupportMarginM(com, contacts);
    const rootVel = model.nv >= 3 ? [data.qvel[0], data.qvel[1], data.qvel[2]] : [0, 0, 0];
    const pred = predictFallImminence(com, rootVel, this.homeZ, marginM, this.cond.slopeDeg);
    const lim = evaluateJointLimitProximity(data.qpos, maps);
    // Root yaw from pelvis quaternion (qpos[3..6] = w,x,y,z)
    let rootYaw = 0;
    if (model.nq >= 7) {
      const qw = data.qpos[3], qx = data.qpos[4], qy = data.qpos[5], qz = data.qpos[6];
      rootYaw = Math.atan2(2 * (qw * qz + qx * qy), 1 - 2 * (qy * qy + qz * qz));
    }
    return {
      com, zmp, contacts, peakTorqueRatio, jointTorqueRatios, meanJointVel, maxSlip, jitter: this.jitterEma,
      marginM, fallRisk: pred.fallRisk, imminentFall: pred.imminentFall,
      worstLimitProx: lim.worstLimitProx, rootYaw,
      cot, gaitSymmetryPct, stepPowerW: Math.round(stepPowerW * 10) / 10,
      safeStop: this.safeStopActive,
      asyncStats: this.actionBuf.stats(),
    };
  }

  get time() { return this.steps * this.controlDt; }

  dispose() {
    this.data?.delete();
    this.model?.delete();
    this.data = null;
    this.model = null;
  }
}

/**
 * Compare this sim with a render_brain.py reference over `steps` control steps from reset.
 * Returns the worst per-joint angle error in degrees and where it happened. The live page runs this on
 * load (headless, before drawing), so drift between browser MuJoCo and the trainer is shown, not hidden.
 */
export async function parity(sim, ref, steps = Math.min(ref.steps, 100)) {
  const held = sim.conditions;
  const heldGuard = sim.autonomyGuard;
  const heldHw = sim.hardwareFidelity;
  const heldSling = sim.safetySling;
  sim.autonomyGuard = false;
  sim.hardwareFidelity = false;
  sim.safetySling = false;
  sim.setConditions(NOMINAL); // the reference is nominal Earth
  sim.reset();
  const { maps } = sim;
  let worstDeg = 0, worstStep = 0, worstRole = null;
  const check = (t) => {
    const q = sim.data.qpos, r = ref.qpos[t];
    for (let i = 0; i < maps.n; i++) {
      const a = maps.qpos[i];
      if (a < 0) continue;
      const d = Math.abs(q[a] - r[a]) * 180 / Math.PI;
      if (d > worstDeg) { worstDeg = d; worstStep = t; worstRole = maps.roles[i]; }
    }
  };
  check(0);
  for (let t = 1; t <= steps; t++) {
    await sim.step();
    check(t);
  }
  const fell = sim.fellAtStep;
  sim.autonomyGuard = heldGuard;
  sim.hardwareFidelity = heldHw;
  sim.safetySling = heldSling;
  sim.setConditions(held);
  sim.reset();
  return { steps, worstDeg, worstStep, worstRole, simFellAtStep: fell, refFellAtStep: ref.fell_at_step };
}

/** Read the R36 termination thresholds out of training-envelope.json's env block, if the caller has it. */
export function terminationFrom(envelope) {
  const t = envelope?.env?.termination;
  return t ? { fallHeightFrac: Number(t.fall_height_frac), fallUprightMin: Number(t.fall_upright_min) } : FALL_DEFAULTS;
}
