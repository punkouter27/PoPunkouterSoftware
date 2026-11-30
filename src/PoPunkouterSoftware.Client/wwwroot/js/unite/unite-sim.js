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

// training-envelope.json env.termination (v2); the page passes the live values from gallery.json.
const FALL_DEFAULTS = { fallHeightFrac: 0.55, fallUprightMin: 0.3 };

/** Write the creature's files into the WASM file system under /unite/<id>/ and load scene.xml. */
export function loadModel(mujoco, creatureId, files) {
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
  return mujoco.MjModel.from_xml_path(`${root}/scene.xml`);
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
  constructor({ mujoco, model, contract, runtime, policy = null, command = [0, 0, 0], termination = FALL_DEFAULTS }) {
    this.mujoco = mujoco;
    this.model = model;
    this.contract = contract;
    this.runtime = runtime;
    this.policy = policy;
    this.command = Float64Array.from(command);
    this.term = termination;
    applyContractPhysics(model, contract);
    this.data = new mujoco.MjData(model);
    this.maps = jointMaps(mujoco, model, contract);
    this.controlDt = Number(contract.physics.control_dt);
    this.decimation = Number(contract.physics.decimation);
    const n = this.maps.n;
    this.prevAction = new Float32Array(n);
    this.obs = new Float32Array(runtime.N_OBS);
    this.jp = new Float64Array(n);
    this.jv = new Float64Array(n);
    this.reset();
    this.homeZ = model.nq >= 3 ? this.data.qpos[2] : 0.7;
  }

  /** Home keyframe, role joints at their defaults, no noise: the reset render_brain.py uses. */
  reset() {
    const { mujoco, model, data, maps } = this;
    mujoco.mj_resetData(model, data);
    if (model.nkey > 0) mujoco.mj_resetDataKeyframe(model, data, 0);
    const qpos = data.qpos;
    for (let i = 0; i < maps.n; i++) if (maps.qpos[i] >= 0) qpos[maps.qpos[i]] = maps.def[i];
    data.qvel.fill(0);
    mujoco.mj_forward(model, data);
    this.prevAction.fill(0);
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
    return runtime.buildObs(this.jp, this.jv, quat, angvel, this.prevAction, this.command, this.gaitPhase, this.obs);
  }

  /** One control step: observe, ask the brain, write the PD targets, `decimation` physics steps. */
  async step() {
    const { mujoco, model, data, maps } = this;
    const obs = this.observe();
    const act = this.policy ? await this.policy(obs) : new Float32Array(maps.n);
    const ctrl = data.ctrl;
    for (let i = 0; i < maps.n; i++) {
      const ai = maps.act[i];
      if (ai < 0) continue;
      if (maps.mask[i] === 0) {
        ctrl[ai] = maps.def[i];
      } else {
        const a = Math.min(maps.clipHi, Math.max(maps.clipLo, act[i]));
        const q = maps.def[i] + a * maps.scale[i];
        ctrl[ai] = Math.min(maps.softHi[i], Math.max(maps.softLo[i], q));
      }
    }
    this.prevAction.set(act.subarray ? act.subarray(0, maps.n) : act);
    for (let k = 0; k < this.decimation; k++) mujoco.mj_step(model, data);
    this.steps += 1;
    this.gaitPhase = (this.gaitPhase + this.controlDt / 0.8) % 1.0;
    if (this.fellAtStep === null && this.fallen()) this.fellAtStep = this.steps;
  }

  /** R36 termination test (reported, not acted on). */
  fallen() {
    const q = this.data.qpos;
    if (this.model.nq < 7) return false;
    const gz = projectedGravityZ(q[3], q[4], q[5], q[6]);
    return q[2] < this.term.fallHeightFrac * this.homeZ || Math.abs(gz) < this.term.fallUprightMin
      || !Number.isFinite(q[2]);
  }

  /** A shove: add a horizontal velocity to the root, as the trainer's push does. */
  push(vx, vy) {
    if (this.model.nv < 2) return;
    this.data.qvel[0] += vx;
    this.data.qvel[1] += vy;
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
  sim.reset();
  return { steps, worstDeg, worstStep, worstRole, simFellAtStep: fell, refFellAtStep: ref.fell_at_step };
}

/** Read the R36 termination thresholds out of training-envelope.json's env block, if the caller has it. */
export function terminationFrom(envelope) {
  const t = envelope?.env?.termination;
  return t ? { fallHeightFrac: Number(t.fall_height_frac), fallUprightMin: Number(t.fall_upright_min) } : FALL_DEFAULTS;
}
