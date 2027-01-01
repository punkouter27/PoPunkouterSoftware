// THE PLAYGROUND multi-agent physics worker: hosts multiple live MuJoCo+ONNX creatures
// inside one shared MuJoCo WASM + ONNX Runtime WASM module so spawning 14+ brains uses
// a tiny worker pool instead of crashing the browser renderer with per-brain WASM heaps.
// Served with its own worker-only CSP ('unsafe-eval' for MuJoCo Embind) in SecurityHeaders.cs.

import loadMujoco from "../../lib/unite/mujoco/mujoco.js";
import * as ort from "../../lib/unite/ort/ort.wasm.min.mjs";
import {
  UniteSim, POSTURE_COMMANDS, GANTRY_BODY, sceneWithGantry, stripMissingVisualMeshes,
} from "./unite-sim.js";
import {
  BUMPY_HFIELD, DEFAULT_CRATE_COUNT, PLAYGROUND_BOXES,
  buildBumpyHeights, buildPlaygroundProps, groundHeightAt, injectPlaygroundIntoSceneXml, zoneAt,
} from "./unite-playground-terrain.js";

const API = "/api/global/playground";

let mujoco = null;
let mujocoPromise = null;
let ortConfigured = false;
let bumpyHeights = null;

const creatureCache = new Map(); // creatureId -> Promise<{ contract, files, runtime, rootBody }>
const fsWrittenCreatures = new Set();
const fsWrittenScenes = new Set();
const agents = new Map(); // agentId -> agentState

let timer = 0;
let tickActive = false;
let stepInFlight = Promise.resolve();
let msgQueue = Promise.resolve();

const post = (msg, transfer) => self.postMessage(msg, transfer ?? []);

async function ensureMujoco() {
  if (mujoco) return mujoco;
  mujocoPromise ??= loadMujoco().then((m) => {
    mujoco = m;
    return m;
  });
  return mujocoPromise;
}

function ensureOrtConfigured() {
  if (ortConfigured) return;
  ort.env.wasm.numThreads = 1;
  ort.env.logLevel = "error";
  ort.env.wasm.wasmPaths = new URL("../../lib/unite/ort/", import.meta.url).href;
  ortConfigured = true;
}

async function fetchOk(url, as = "json") {
  const r = await fetch(url, { credentials: "same-origin" });
  if (!r.ok) throw new Error(`${url}: HTTP ${r.status}`);
  return as === "json" ? r.json() : as === "text" ? r.text() : new Uint8Array(await r.arrayBuffer());
}

function isLocomotionSkill(s) {
  return s === "walk" || s === "walk_slow" || s === "base_walk" || s === "run" || s === "trot"
    || s === "trotting_pace" || s === "sprint" || s === "race_sprint" || s === "move_forward"
    || s === "crawl" || s === "crawl_patrol" || s === "footwork" || s === "scuttle";
}

function isLowPostureSkill(s) {
  return typeof s === "string" && (
    s.includes("crouch") || s.includes("bow") || s.includes("sit") || s.includes("lie")
    || s.includes("getup") || s.includes("get_up") || s.includes("prone")
  );
}

function defaultCommandFor(s) {
  if (POSTURE_COMMANDS[s]?.default) return POSTURE_COMMANDS[s].default.slice();
  if (s === "walk_slow") return [0.2, 0, 0];
  if (s === "crawl" || s === "crawl_patrol" || s === "scuttle") return [0.18, 0, 0];
  if (s === "footwork") return [0.2, 0, 0];
  if (s === "move_forward") return [0.35, 0, 0];
  if (s === "walk" || s === "base_walk" || s === "trot" || s === "trotting_pace") return [0.55, 0, 0];
  if (s === "run" || s === "sprint" || s === "race_sprint") return [0.9, 0, 0];
  return [0, 0, 0];
}

function describeCreatureGeoms(model, playgroundGeomIds) {
  const geoms = [];
  const type = model.geom_type, size = model.geom_size, rgba = model.geom_rgba, group = model.geom_group;
  const matid = model.geom_matid, matRgba = model.mat_rgba, dataid = model.geom_dataid, body = model.geom_bodyid;
  const vert = model.mesh_vert, face = model.mesh_face;
  const vadr = model.mesh_vertadr, vnum = model.mesh_vertnum, fadr = model.mesh_faceadr, fnum = model.mesh_facenum;

  const visibleBodies = new Set();
  const primaryVisualBodies = new Set();
  for (let g = 0; g < model.ngeom; g++) {
    if (body[g] === 0 || playgroundGeomIds.has(g)) continue;
    if (group[g] <= 2 && rgba[g * 4 + 3] > 0) visibleBodies.add(body[g]);
    if (group[g] <= 1 && rgba[g * 4 + 3] > 0) primaryVisualBodies.add(body[g]);
  }
  for (let g = 0; g < model.ngeom; g++) {
    // Skip worldbody static ground/playground geoms and prop geoms — drawn once by main scene
    if (body[g] === 0 || playgroundGeomIds.has(g)) continue;
    // Prevent coplanar z-fighting between visual geoms (group 0/1) and collision geoms (group 2) on the same body
    if (group[g] === 2 && primaryVisualBodies.has(body[g])) continue;
    const bare = group[g] === 3 && body[g] > 0 && !visibleBodies.has(body[g]);
    if (group[g] > 2 && !bare) continue;
    const m = matid[g];
    const color = bare ? [0.62, 0.66, 0.72, 1]
      : m >= 0 ? Array.from(matRgba.subarray(m * 4, m * 4 + 4))
      : Array.from(rgba.subarray(g * 4, g * 4 + 4));
    const desc = { id: g, body: body[g], type: type[g], size: Array.from(size.subarray(g * 3, g * 3 + 3)), color };
    if (type[g] === 7 && dataid[g] >= 0) {
      const mid = dataid[g];
      desc.vertices = vert.slice(vadr[mid] * 3, (vadr[mid] + vnum[mid]) * 3);
      desc.faces = face.slice(fadr[mid] * 3, (fadr[mid] + fnum[mid]) * 3);
    }
    geoms.push(desc);
  }
  return geoms;
}

function bodyNames(model) {
  const raw = model.names, dec = new TextDecoder();
  const out = new Array(model.nbody);
  for (let b = 0; b < model.nbody; b++) {
    const start = model.name_bodyadr[b];
    let end = start;
    while (end < raw.length && raw[end] !== 0) end++;
    const name = dec.decode(raw.subarray(start, end));
    out[b] = name === GANTRY_BODY ? "" : name;
  }
  return out;
}

function findRootBody(contract, files) {
  if (contract?.morphology?.root_body) return contract.morphology.root_body;
  const raw = files["creature.xml"] ?? files["scene.xml"];
  if (!raw) return null;
  const xml = typeof raw === "string" ? raw : new TextDecoder().decode(raw);
  const m = xml.match(/<worldbody\b[^>]*>[\s\S]*?<body\b[^>]*\bname=["']([^"']+)["']/);
  return m ? m[1] : null;
}

function loadCreatureBundle(cid, modelInfo) {
  let pending = creatureCache.get(cid);
  if (!pending) {
    pending = (async () => {
      const modelBase = `${API}/models/${encodeURIComponent(cid)}`;
      const contract = await fetchOk(`${modelBase}/contract.json`);
      const files = {};
      const hasSkin = Boolean(modelInfo.skinFile);
      const toFetch = modelInfo.files.filter((rel) => {
        if (rel === "contract.json") return false;
        if (hasSkin && /^meshes\/.*\.(?:stl|obj)$/i.test(rel)) return false;
        return true;
      });
      const loaded = await Promise.all(toFetch.map(async (rel) => [rel, await fetchOk(`${modelBase}/${rel}`, "bytes")]));
      for (const [rel, bytes] of loaded) files[rel] = bytes;
      const runtime = await import(`${modelBase}/${modelInfo.runtimeFile}`);
      const rootBody = findRootBody(contract, files);
      return { modelBase, contract, files, runtime, rootBody };
    })().catch((err) => {
      creatureCache.delete(cid);
      throw err;
    });
    creatureCache.set(cid, pending);
  }
  return pending;
}

function loadPlaygroundModel(mj, cid, files, modelPosture = "standing", rootBody = null, crateCount = DEFAULT_CRATE_COUNT) {
  const root = `/pg/${cid}`;
  const fs = mj.FS;
  const mkdirs = (dir) => {
    let cur = "";
    for (const part of dir.split("/").filter(Boolean)) {
      cur += `/${part}`;
      try { fs.mkdir(cur); } catch { /* exists */ }
    }
  };
  if (!fsWrittenCreatures.has(cid)) {
    for (const [rel, rawBody] of Object.entries(files)) {
      const full = `${root}/${rel}`;
      mkdirs(full.slice(0, full.lastIndexOf("/")));
      let body = rawBody;
      if (rel === "creature.xml") {
        const text = typeof rawBody === "string" ? rawBody : new TextDecoder().decode(rawBody);
        body = stripMissingVisualMeshes(text, files);
      }
      fs.writeFile(full, body);
    }
    fsWrittenCreatures.add(cid);
  }
  const sceneKey = `${cid}:${modelPosture}:${crateCount}`;
  const patchedPath = `${root}/__pg_scene_${modelPosture}_c${crateCount}.xml`;
  if (!fsWrittenScenes.has(sceneKey)) {
    const sceneRaw = typeof files["scene.xml"] === "string"
      ? files["scene.xml"]
      : new TextDecoder().decode(files["scene.xml"]);
    let patched = injectPlaygroundIntoSceneXml(sceneRaw, crateCount);
    if (modelPosture === "gantry") {
      if (!rootBody) throw new Error("gantry posture: could not find root body name in creature.xml");
      patched = sceneWithGantry(patched, rootBody);
    }
    fs.writeFile(patchedPath, patched);
    fsWrittenScenes.add(sceneKey);
  }
  const model = mj.MjModel.from_xml_path(patchedPath);

  // Fill the bumpy rough-terrain heightfield data
  const hid = mj.mj_name2id(model, mj.mjtObj.mjOBJ_HFIELD.value, BUMPY_HFIELD.name);
  if (hid >= 0) {
    const adr = model.hfield_adr[hid];
    bumpyHeights ??= buildBumpyHeights();
    for (let i = 0; i < bumpyHeights.length; i++) {
      model.hfield_data[adr + i] = bumpyHeights[i];
    }
  }

  const propSpecs = buildPlaygroundProps(crateCount);

  // Record playground static + prop geom IDs so we don't duplicate them as creature meshes
  const playgroundGeomIds = new Set();
  const skipNames = [
    "floor",
    BUMPY_HFIELD.name,
    ...PLAYGROUND_BOXES.map((b) => b.name),
    ...propSpecs.map((p) => `${p.name}_g`),
  ];
  for (const n of skipNames) {
    const gid = mj.mj_name2id(model, mj.mjtObj.mjOBJ_GEOM.value, n);
    if (gid >= 0) playgroundGeomIds.add(gid);
  }

  // Inherit contact bitmasks/solver properties from the creature's own "floor" geom onto every injected
  // Playground geom (ramps, stairs, bumpy heightfield, hurdles, crates, balls) so creatures with custom
  // foot contype/conaffinity physically collide with all terrain zones and props.
  const floorGid = mj.mj_name2id(model, mj.mjtObj.mjOBJ_GEOM.value, "floor");
  if (floorGid >= 0) {
    const copyFromFloor = (field, width) => {
      const arr = model[field];
      if (!arr) return;
      for (const gid of playgroundGeomIds) {
        if (gid === floorGid) continue;
        for (let k = 0; k < width; k++) arr[gid * width + k] = arr[floorGid * width + k];
      }
    };
    copyFromFloor("geom_contype", 1);
    copyFromFloor("geom_conaffinity", 1);
    copyFromFloor("geom_condim", 1);
    copyFromFloor("geom_priority", 1);
    copyFromFloor("geom_solref", 2);
    copyFromFloor("geom_solimp", 5);
    copyFromFloor("geom_margin", 1);
    copyFromFloor("geom_gap", 1);
  }

  // Locate pooled dynamic prop bodies
  const propInfos = [];
  for (const p of propSpecs) {
    const bid = mj.mj_name2id(model, mj.mjtObj.mjOBJ_BODY.value, p.name);
    const jid = mj.mj_name2id(model, mj.mjtObj.mjOBJ_JOINT.value, `${p.name}_fj`);
    if (bid >= 0 && jid >= 0) {
      propInfos.push({
        name: p.name,
        kind: p.kind,
        size: p.size,
        rgba: p.rgba,
        bodyId: bid,
        qposAdr: model.jnt_qposadr[jid],
        qvelAdr: model.jnt_dofadr[jid],
        active: false,
      });
    }
  }
  return { model, playgroundGeomIds, propInfos };
}

function snapshotActiveProps(ag, onlyKind = null) {
  if (!ag.sim) return [];
  const d = ag.sim.data;
  const saved = [];
  for (const p of ag.propInfos) {
    if (!p.active) continue;
    if (onlyKind && p.kind !== onlyKind) continue;
    saved.push({
      name: p.name,
      qpos: Float64Array.from(d.qpos.subarray(p.qposAdr, p.qposAdr + 7)),
      qvel: Float64Array.from(d.qvel.subarray(p.qvelAdr, p.qvelAdr + 6)),
    });
  }
  return saved;
}

function restoreSavedProps(ag, saved) {
  if (!ag.sim || !saved.length) return;
  const d = ag.sim.data;
  const byName = new Map(ag.propInfos.map((p) => [p.name, p]));
  for (const s of saved) {
    const p = byName.get(s.name);
    if (!p) continue;
    p.active = true;
    d.qpos.set(s.qpos, p.qposAdr);
    d.qvel.set(s.qvel, p.qvelAdr);
  }
}

function parkAllProps(ag) {
  if (!ag.sim) return;
  const d = ag.sim.data;
  for (let i = 0; i < ag.propInfos.length; i++) {
    const p = ag.propInfos[i];
    p.active = false;
    d.qpos[p.qposAdr] = 18 + (i % 12);
    d.qpos[p.qposAdr + 1] = 18 + Math.floor(i / 12);
    d.qpos[p.qposAdr + 2] = -12;
    d.qpos[p.qposAdr + 3] = 1;
    d.qpos[p.qposAdr + 4] = 0;
    d.qpos[p.qposAdr + 5] = 0;
    d.qpos[p.qposAdr + 6] = 0;
    for (let k = 0; k < 6; k++) d.qvel[p.qvelAdr + k] = 0;
  }
}

function placeAtSpawn(ag, pos, yaw, preserveCrates = true) {
  if (!ag.sim) return;
  const savedCrates = preserveCrates ? snapshotActiveProps(ag, "box") : [];
  ag.spawnPos = pos.slice();
  ag.spawnYaw = yaw;
  ag.stayInFlatPlaza = ag.sim.posture === "standing" && Math.hypot(pos[0], pos[1]) < 5.0;
  ag.sim.reset();
  const baseCmd = defaultCommandFor(ag.skill);
  ag.sim.setCommand(baseCmd[0], baseCmd[1], baseCmd[2]);
  const d = ag.sim.data;
  const gz = groundHeightAt(pos[0], pos[1]);
  const isGantry = ag.sim.posture === "gantry";
  const keyframeZ = ag.sim.model.nq >= 3 && d.qpos[2] > 0.02
    ? d.qpos[2]
    : (ag.sim.homeZ > 0.05 ? ag.sim.homeZ : 0.08);
  const baseZ = isGantry
    ? gz + (ag.sim.homeZ > 0.05 ? ag.sim.homeZ : 0.91)
    : gz > 0.001 ? gz + keyframeZ + 0.004 : keyframeZ;
  if (ag.sim.model.nq >= 7) {
    d.qpos[0] = pos[0];
    d.qpos[1] = pos[1];
    const half = yaw * 0.5;
    const cw = Math.cos(half), cz = Math.sin(half);
    const w = d.qpos[3], x = d.qpos[4], y = d.qpos[5], z = d.qpos[6];
    // Compose spawn yaw with the creature's home keyframe orientation so low-slung/tilted bases stay balanced
    d.qpos[3] = cw * w - cz * z;
    d.qpos[4] = cw * x - cz * y;
    d.qpos[5] = cw * y + cz * x;
    d.qpos[6] = cw * z + cz * w;
    if (ag.sim.posture === "supine") {
      d.qpos[2] += gz;
    } else {
      d.qpos[2] = baseZ;
    }
    for (let i = 0; i < Math.min(6, ag.sim.model.nv); i++) d.qvel[i] = 0;
  }
  if (isGantry && ag.sim.gantryMocap >= 0 && ag.sim.model.nq >= 7) {
    const m3 = ag.sim.gantryMocap * 3, m4 = ag.sim.gantryMocap * 4;
    d.mocap_pos[m3] = d.qpos[0];
    d.mocap_pos[m3 + 1] = d.qpos[1];
    d.mocap_pos[m3 + 2] = d.qpos[2];
    d.mocap_quat[m4] = d.qpos[3];
    d.mocap_quat[m4 + 1] = d.qpos[4];
    d.mocap_quat[m4 + 2] = d.qpos[5];
    d.mocap_quat[m4 + 3] = d.qpos[6];
    ag.standPose = { x: d.qpos[0], y: d.qpos[1], groundZ: gz, anchorZ: d.qpos[2], yaw };
  } else {
    ag.standPose = null;
  }
  if (ag.sim.posture === "supine" && ag.sim.model.nq >= 7) {
    ag.matPose = { x: d.qpos[0], y: d.qpos[1], groundZ: gz, yaw };
  } else {
    ag.matPose = null;
  }
  parkAllProps(ag);
  restoreSavedProps(ag, savedCrates);
  mujoco.mj_forward(ag.sim.model, ag.sim.data);
}

/** Dynamically expand an agent's MuJoCo model to hold more crates without disturbing the robot or any existing props. */
function expandCrateCapacity(ag, minCrates) {
  const nextCap = Math.max(minCrates, ag.crateCapacity + 8);
  const oldSim = ag.sim;
  const oldData = oldSim.data;
  const firstProp = ag.propInfos[0];
  const robotNq = firstProp ? firstProp.qposAdr : oldSim.model.nq;
  const robotNv = firstProp ? firstProp.qvelAdr : oldSim.model.nv;

  const robotQpos = Float64Array.from(oldData.qpos.subarray(0, robotNq));
  const robotQvel = Float64Array.from(oldData.qvel.subarray(0, robotNv));
  const robotCtrl = Float64Array.from(oldData.ctrl);
  const prevAction = Float32Array.from(oldSim.prevAction);
  const lastAction = Float32Array.from(oldSim.lastAction);
  const command = Float64Array.from(oldSim.command);
  const savedTime = oldData.time;
  const savedSteps = oldSim.steps;
  const savedGaitPhase = oldSim.gaitPhase;
  const savedFellAtStep = oldSim.fellAtStep;
  const savedMocapPos = oldSim.gantryMocap >= 0
    ? Float64Array.from(oldData.mocap_pos.subarray(oldSim.gantryMocap * 3, oldSim.gantryMocap * 3 + 3))
    : null;
  const savedMocapQuat = oldSim.gantryMocap >= 0
    ? Float64Array.from(oldData.mocap_quat.subarray(oldSim.gantryMocap * 4, oldSim.gantryMocap * 4 + 4))
    : null;
  const savedProps = snapshotActiveProps(ag);

  const { model, playgroundGeomIds, propInfos } = loadPlaygroundModel(
    mujoco, ag.creatureId, ag.bundle.files, ag.posture, ag.bundle.rootBody, nextCap,
  );
  const newSim = new UniteSim({
    mujoco, model, contract: ag.bundle.contract, runtime: ag.bundle.runtime, policy: ag.policy,
    posture: ag.posture,
    command,
    termination: ag.termination,
  });

  ag.sim = newSim;
  ag.playgroundGeomIds = playgroundGeomIds;
  ag.propInfos = propInfos;
  ag.crateCapacity = nextCap;

  newSim.data.qpos.set(robotQpos, 0);
  newSim.data.qvel.set(robotQvel, 0);
  newSim.data.ctrl.set(robotCtrl, 0);
  newSim.data.time = savedTime;
  newSim.prevAction.set(prevAction);
  newSim.lastAction.set(lastAction);
  newSim.steps = savedSteps;
  newSim.gaitPhase = savedGaitPhase;
  newSim.fellAtStep = savedFellAtStep;
  if (savedMocapPos && newSim.gantryMocap >= 0) {
    newSim.data.mocap_pos.set(savedMocapPos, newSim.gantryMocap * 3);
    newSim.data.mocap_quat.set(savedMocapQuat, newSim.gantryMocap * 4);
  }

  parkAllProps(ag);
  restoreSavedProps(ag, savedProps);
  applyEnvironment(ag, ag.envState);
  mujoco.mj_forward(newSim.model, newSim.data);
  oldSim.dispose();
}

function applyEnvironment(ag, nextEnv) {
  ag.envState = { ...ag.envState, ...nextEnv };
  if (!ag.sim) return;
  const m = ag.sim.model;

  // Gravity scale
  m.opt.gravity[0] = 0;
  m.opt.gravity[1] = 0;
  m.opt.gravity[2] = -9.81 * Math.max(0.2, Math.min(2.0, ag.envState.gravityScale));

  // Friction across ALL geoms (MuJoCo uses max(geom1.friction, geom2.friction) by default, so changing
  // only the floor while robot feet stay at 1.0 produces zero slipping!).
  const fric = Math.max(0.10, Math.min(2.5, ag.envState.friction));
  const baseFric = ag.sim.base?.friction;
  if (Math.abs(fric - 1.0) < 0.001 && baseFric) {
    m.geom_friction.set(baseFric);
  } else {
    for (let g = 0; g < m.ngeom; g++) {
      m.geom_friction[g * 3] = fric;
    }
  }

  // Trigger wind gust promptly when Wind gusts preset is enabled
  if (ag.envState.windMps > 0.05) {
    ag.nextGustTime = Math.min(ag.nextGustTime, ag.sim.time + 0.35);
  }

  // Motor strength scale + sensor noise via UniteSim conditions (without resetting position!)
  const baseForceRange = ag.sim.base?.forcerange ?? ag.sim.baseForceRange;
  if (baseForceRange) {
    const ms = Math.max(0.4, Math.min(1.2, ag.envState.motorScale));
    for (let i = 0; i < baseForceRange.length; i++) {
      m.actuator_forcerange[i] = baseForceRange[i] * ms;
    }
  }
  if (ag.sim.cond) {
    ag.sim.cond.noise = ag.envState.noiseScale > 0.001;
    ag.sim.cond.motorScale = ag.envState.motorScale;
    ag.sim.cond.friction = fric;
  }
  mujoco.mj_forward(m, ag.sim.data);
}

function dropProp(ag, kind) {
  if (!ag.sim) return;
  let p;
  if (kind === "box") {
    let crates = ag.propInfos.filter((item) => item.kind === "box");
    if (ag.nextCrateIdx >= crates.length) {
      expandCrateCapacity(ag, ag.nextCrateIdx + 1);
      crates = ag.propInfos.filter((item) => item.kind === "box");
    }
    p = crates[ag.nextCrateIdx++];
  } else {
    const pool = ag.propInfos.filter((item) => item.kind === kind);
    if (!pool.length) return;
    p = pool[ag.nextBallIdx++ % pool.length];
  }
  if (!p) return;
  const d = ag.sim.data;
  const rx = d.qpos[0] ?? 0, ry = d.qpos[1] ?? 0, rz = d.qpos[2] ?? 0.5;
  const w = d.qpos[3] ?? 1, x = d.qpos[4] ?? 0, y = d.qpos[5] ?? 0, z = d.qpos[6] ?? 0;
  const yaw = Math.atan2(2 * (w * z + x * y), 1 - 2 * (y * y + z * z));
  const dist = kind === "sphere" ? 1.55 : 0.95;
  const jitterX = kind === "box" ? (Math.random() - 0.5) * 0.14 : 0;
  const jitterY = kind === "box" ? (Math.random() - 0.5) * 0.14 : 0;
  const px = rx + Math.cos(yaw) * dist + jitterX;
  const py = ry + Math.sin(yaw) * dist + jitterY;
  const gz = groundHeightAt(px, py);
  p.active = true;
  d.qpos[p.qposAdr] = px;
  d.qpos[p.qposAdr + 1] = py;
  d.qpos[p.qposAdr + 2] = Math.max(gz, rz) + (kind === "box" ? 0.45 : 0.28);
  d.qpos[p.qposAdr + 3] = 1;
  d.qpos[p.qposAdr + 4] = 0;
  d.qpos[p.qposAdr + 5] = 0;
  d.qpos[p.qposAdr + 6] = 0;
  for (let k = 0; k < 6; k++) d.qvel[p.qvelAdr + k] = 0;
  if (kind === "sphere") {
    d.qvel[p.qvelAdr] = -Math.cos(yaw) * 2.6;
    d.qvel[p.qvelAdr + 1] = -Math.sin(yaw) * 2.6;
  }
  mujoco.mj_forward(ag.sim.model, ag.sim.data);
}

function obstacleRepulsion(ag, rx, ry, yaw) {
  const lookX = rx + Math.cos(yaw) * 1.25;
  const lookY = ry + Math.sin(yaw) * 1.25;
  // 1. Dynamic props (dropped crates & rolling balls): steer plausibly around them
  if (ag.sim && ag.propInfos?.length) {
    const d = ag.sim.data;
    for (const p of ag.propInfos) {
      if (!p.active) continue;
      const px = d.qpos[p.qposAdr], py = d.qpos[p.qposAdr + 1], pz = d.qpos[p.qposAdr + 2];
      if (pz < -1.0) continue;
      const dist = Math.hypot(px - rx, py - ry);
      if (dist > 1.8 || dist < 0.05) continue;
      const toProp = Math.atan2(py - ry, px - rx);
      let rel = toProp - yaw;
      while (rel > Math.PI) rel -= 2 * Math.PI;
      while (rel < -Math.PI) rel += 2 * Math.PI;
      if (Math.abs(rel) < 0.85) {
        return rel >= 0 ? -0.78 : 0.78;
      }
    }
  }
  // 2. Static pillars/hurdles
  for (const b of PLAYGROUND_BOXES) {
    // Avoid tall pillars, hurdles, and steep ramp side walls (not walkable steps/ramps)
    if (b.size[2] < 0.20) continue;
    if (b.name.startsWith("pg_ramp")) continue;
    const pad = 0.55;
    const dx = Math.abs(lookX - b.pos[0]) - (b.size[0] + pad);
    const dy = Math.abs(lookY - b.pos[1]) - (b.size[1] + pad);
    if (dx < 0 && dy < 0) {
      const away = Math.atan2(ry - b.pos[1], rx - b.pos[0]);
      let err = away - yaw;
      while (err > Math.PI) err -= 2 * Math.PI;
      while (err < -Math.PI) err += 2 * Math.PI;
      return err >= 0 ? 0.65 : -0.65;
    }
  }
  return 0;
}

function updateArenaSteering(ag) {
  if (!ag.sim) return;
  if (ag.sim.fellAtStep !== null) {
    ag.sim.setCommand(0, 0, 0);
    return;
  }
  if (ag.manualCommand) {
    // Even under Walk forward / Sprint, gently dodge dropped crates directly ahead
    if (ag.manualCommand[0] > 0.2 && Math.abs(ag.manualCommand[2]) < 0.05) {
      const d = ag.sim.data;
      const rx = d.qpos[0] ?? 0, ry = d.qpos[1] ?? 0;
      const w = d.qpos[3] ?? 1, x = d.qpos[4] ?? 0, y = d.qpos[5] ?? 0, z = d.qpos[6] ?? 0;
      const yaw = Math.atan2(2 * (w * z + x * y), 1 - 2 * (y * y + z * z));
      const avoid = obstacleRepulsion(ag, rx, ry, yaw);
      if (avoid !== 0) {
        ag.sim.setCommand(ag.manualCommand[0] * 0.72, ag.manualCommand[1], avoid);
        return;
      }
    }
    ag.sim.setCommand(ag.manualCommand[0], ag.manualCommand[1], ag.manualCommand[2]);
    return;
  }
  if (!isLocomotionSkill(ag.skill)) return;
  const d = ag.sim.data;
  const rx = d.qpos[0] ?? 0, ry = d.qpos[1] ?? 0;
  const w = d.qpos[3] ?? 1, x = d.qpos[4] ?? 0, y = d.qpos[5] ?? 0, z = d.qpos[6] ?? 0;
  const yaw = Math.atan2(2 * (w * z + x * y), 1 - 2 * (y * y + z * z));
  const distFromCenter = Math.hypot(rx, ry);
  const baseCmd = defaultCommandFor(ag.skill);
  const turnRadius = ag.stayInFlatPlaza ? 3.2 : 13.8;
  if (distFromCenter > turnRadius) {
    const desired = Math.atan2(-ry, -rx);
    let err = desired - yaw;
    while (err > Math.PI) err -= 2 * Math.PI;
    while (err < -Math.PI) err += 2 * Math.PI;
    const wz = Math.max(-0.55, Math.min(0.55, err * 0.9));
    const vx = Math.abs(err) > 1.15 ? baseCmd[0] * 0.6 : baseCmd[0];
    ag.sim.setCommand(vx, 0, wz);
    return;
  }
  const avoidWz = obstacleRepulsion(ag, rx, ry, yaw);
  if (avoidWz !== 0) {
    ag.sim.setCommand(baseCmd[0] * 0.65, 0, avoidWz);
  } else {
    ag.sim.setCommand(baseCmd[0], baseCmd[1], baseCmd[2]);
  }
}

function emitFrame(ag) {
  const xpos = new Float32Array(ag.sim.data.geom_xpos);
  const xmat = new Float32Array(ag.sim.data.geom_xmat);
  const bxpos = new Float32Array(ag.sim.data.xpos);
  const bxmat = new Float32Array(ag.sim.data.xmat);
  const rx = ag.sim.data.qpos[0] ?? 0, ry = ag.sim.data.qpos[1] ?? 0, rz = ag.sim.data.qpos[2] ?? 0;
  const vx = ag.sim.data.qvel[0] ?? 0, vy = ag.sim.data.qvel[1] ?? 0;
  const activeProps = ag.propInfos.filter((p) => p.active).map((p) => ({
    name: p.name,
    kind: p.kind,
    size: p.size,
    rgba: p.rgba,
    pos: [bxpos[p.bodyId * 3], bxpos[p.bodyId * 3 + 1], bxpos[p.bodyId * 3 + 2]],
    mat: Array.from(bxmat.subarray(p.bodyId * 9, p.bodyId * 9 + 9)),
  }));
  post({
    type: "frame",
    agentId: ag.agentId,
    time: ag.sim.time,
    fellAtStep: ag.sim.fellAtStep,
    posture: ag.posture,
    stand: ag.standPose,
    mat: ag.matPose,
    rootPos: [rx, ry, rz],
    speed: Math.hypot(vx, vy),
    zone: zoneAt(rx, ry),
    xpos, xmat, bxpos, bxmat,
    props: activeProps,
  }, [xpos.buffer, xmat.buffer, bxpos.buffer, bxmat.buffer]);
}

function anyAgentPlaying() {
  for (const ag of agents.values()) {
    if (ag.playing && ag.sim) return true;
  }
  return false;
}

function ensureTicking() {
  if (tickActive || !anyAgentPlaying()) return;
  tickActive = true;
  timer = setTimeout(tick, 1000 / 45);
}

function stopTicking() {
  tickActive = false;
  clearTimeout(timer);
  timer = 0;
}

async function tick() {
  if (!tickActive) return;
  const tickStart = performance.now();
  let resolveStep;
  stepInFlight = new Promise((r) => { resolveStep = r; });
  try {
    const list = Array.from(agents.values());
    const maxStepsPerAgent = list.length >= 3 ? 1 : 2;
    const now = performance.now();
    for (const ag of list) {
      if (!tickActive) break;
      if (!ag.playing || !ag.sim) continue;
      try {
        ag.budget = Math.min(ag.budget + ((now - ag.lastWall) / 1000) * ag.timeScale, ag.sim.controlDt * maxStepsPerAgent);
        ag.lastWall = now;
        let stepped = false;
        let nSteps = 0;
        while (tickActive && ag.budget >= ag.sim.controlDt && nSteps < maxStepsPerAgent) {
          if (ag.sim.fellAtStep !== null) {
            ag.sim.setCommand(0, 0, 0);
          } else {
            updateArenaSteering(ag);
            if (ag.posture === "standing" && ag.envState.windMps > 0.05 && ag.sim.time >= ag.nextGustTime) {
              const ang = (ag.sim.time * 1.7) % (Math.PI * 2);
              ag.sim.push(Math.cos(ang) * ag.envState.windMps, Math.sin(ang) * ag.envState.windMps);
              ag.nextGustTime = ag.sim.time + 2.4;
            }
          }
          await ag.sim.step();
          // Give newly spawned standing creatures a brief 15-step settle grace so keyframe drop bounces
          // or intentional low crouch postures never falsely latch "Fell" on frame 1.
          if (ag.sim.steps <= 15 && ag.sim.fellAtStep !== null) {
            ag.sim.fellAtStep = null;
          }
          ag.budget -= ag.sim.controlDt;
          stepped = true;
          nSteps += 1;
        }
        const emitNow = performance.now();
        if (stepped && agents.get(ag.agentId) === ag && (emitNow - (ag.lastEmitMs || 0) >= 32)) {
          ag.lastEmitMs = emitNow;
          emitFrame(ag);
        }
      } catch (err) {
        ag.playing = false;
        post({ type: "error", agentId: ag.agentId, text: String(err?.message ?? err) });
      }
    }
  } finally {
    resolveStep();
  }
  if (tickActive && anyAgentPlaying()) {
    const elapsed = performance.now() - tickStart;
    // Always yield at least 12ms so onmessage (despawn/clear/init) never starves under heavy multi-agent load.
    const delay = Math.max(12, Math.round(28 - elapsed));
    timer = setTimeout(tick, delay);
  } else {
    tickActive = false;
    timer = 0;
  }
}

async function disposeAgent(ag) {
  if (!ag) return;
  ag.playing = false;
  ag.sim?.dispose();
  ag.sim = null;
  if (ag.ortSession) {
    try { await ag.ortSession.release?.(); } catch { /* ignore */ }
    ag.ortSession = null;
  }
}

async function initAgent(msg) {
  const agentId = msg.agentId;
  const creatureId = msg.model.id;
  let skill = msg.brain.skill || "stand";

  // Fetch all network assets while any existing agents keep ticking smoothly.
  const mjPromise = ensureMujoco();
  const bundlePromise = loadCreatureBundle(creatureId, msg.model);
  const brainBase = `${API}/brains/${encodeURIComponent(msg.brain.name)}`;
  const [mj, bundle, sidecar, onnx] = await Promise.all([
    mjPromise,
    bundlePromise,
    fetchOk(`${brainBase}/sidecar`),
    fetchOk(`${brainBase}/onnx`, "bytes"),
  ]);

  let posture = "standing";
  if (sidecar.skill) skill = sidecar.skill;
  if (sidecar.posture) {
    posture = sidecar.posture;
  } else if (POSTURE_COMMANDS[skill]) {
    posture = skill.startsWith("supine_") ? "supine" : "gantry";
  }

  // Pause ticking briefly while constructing ORT session + MuJoCo model so WASM calls never interleave.
  const wasTicking = tickActive;
  stopTicking();
  await stepInFlight;

  try {
    const prev = agents.get(agentId);
    if (prev) {
      agents.delete(agentId);
      await disposeAgent(prev);
    }

    ensureOrtConfigured();
    const session = await ort.InferenceSession.create(onnx, { executionProviders: ["wasm"] });
    const inName = session.inputNames[0], outName = session.outputNames[0];
    let obsBuf = null;
    const policy = async (obs) => {
      if (!obsBuf || obsBuf.length !== obs.length) obsBuf = new Float32Array(obs.length);
      obsBuf.set(obs);
      const inTensor = new ort.Tensor("float32", obsBuf, [1, obsBuf.length]);
      const results = await session.run({ [inName]: inTensor });
      const outTensor = results[outName];
      const outCopy = Float32Array.from(outTensor.data);
      // Explicitly free WASM-backed ORT tensors on every control step to prevent linear memory OOM!
      inTensor.dispose?.();
      outTensor.dispose?.();
      return outCopy;
    };

    const { model, playgroundGeomIds, propInfos } = loadPlaygroundModel(
      mj, creatureId, bundle.files, posture, bundle.rootBody, DEFAULT_CRATE_COUNT,
    );
    const initialCmd = defaultCommandFor(skill);
    const effectiveTerm = isLowPostureSkill(skill)
      ? { ...(msg.model.termination ?? {}), fallHeightFrac: 0.25, fallUprightMin: 0.35 }
      : msg.model.termination;
    const sim = new UniteSim({
      mujoco: mj, model, contract: bundle.contract, runtime: bundle.runtime, policy,
      posture,
      command: initialCmd,
      termination: effectiveTerm,
    });

    const ag = {
      agentId,
      creatureId,
      skill,
      posture,
      bundle,
      policy,
      termination: msg.model.termination,
      sim,
      ortSession: session,
      playgroundGeomIds,
      propInfos,
      crateCapacity: DEFAULT_CRATE_COUNT,
      nextCrateIdx: 0,
      nextBallIdx: 0,
      spawnPos: (msg.spawnPos ?? [0, 0, 0.02]).slice(),
      spawnYaw: msg.spawnYaw ?? 0,
      stayInFlatPlaza: false,
      manualCommand: null,
      standPose: null,
      matPose: null,
      envState: {
        gravityScale: 1.0,
        friction: 1.0,
        windMps: 0.0,
        noiseScale: 0.0,
        motorScale: 1.0,
        ...(msg.env ?? {}),
      },
      nextGustTime: 3.5,
      playing: msg.autoPlay !== false,
      lastWall: performance.now(),
      budget: 0,
      timeScale: 1.0,
    };

    placeAtSpawn(ag, ag.spawnPos, ag.spawnYaw, false);
    applyEnvironment(ag, ag.envState);
    agents.set(agentId, ag);

    post({
      type: "ready",
      agentId,
      creatureId,
      brainName: msg.brain.name,
      skill,
      posture,
      stand: ag.standPose,
      mat: ag.matPose,
      geoms: describeCreatureGeoms(model, playgroundGeomIds),
      bodies: bodyNames(model),
      controlDt: sim.controlDt,
      homeZ: sim.homeZ,
      skinUrl: msg.model.skinFile ? `${bundle.modelBase}/${msg.model.skinFile}` : null,
    });
    emitFrame(ag);
  } finally {
    if (wasTicking || anyAgentPlaying()) ensureTicking();
  }
}

function targetAgents(agentId) {
  if (agentId) {
    const ag = agents.get(agentId);
    return ag ? [ag] : [];
  }
  return Array.from(agents.values());
}

async function handleMessage(msg) {
  switch (msg.type) {
    case "init":
      await initAgent(msg);
      break;
    case "despawn": {
      const ag = agents.get(msg.agentId);
      if (!ag) break;
      const wasTicking = tickActive;
      stopTicking();
      await stepInFlight;
      agents.delete(msg.agentId);
      await disposeAgent(ag);
      if (wasTicking && anyAgentPlaying()) ensureTicking();
      break;
    }
    case "play": {
      const now = performance.now();
      for (const ag of targetAgents(msg.agentId)) {
        if (!ag.sim || ag.playing) continue;
        ag.playing = true;
        ag.lastWall = now;
        ag.budget = 0;
      }
      ensureTicking();
      break;
    }
    case "pause":
      for (const ag of targetAgents(msg.agentId)) ag.playing = false;
      if (!anyAgentPlaying()) stopTicking();
      break;
    case "reset": {
      const list = targetAgents(msg.agentId);
      if (!list.length) break;
      const wasTicking = tickActive;
      stopTicking();
      await stepInFlight;
      for (const ag of list) {
        if (!ag.sim) continue;
        placeAtSpawn(ag, ag.spawnPos, ag.spawnYaw);
        applyEnvironment(ag, ag.envState);
        ag.nextGustTime = 3.5;
        emitFrame(ag);
      }
      if (wasTicking && anyAgentPlaying()) ensureTicking();
      break;
    }
    case "teleport": {
      const ag = agents.get(msg.agentId);
      if (!ag?.sim) break;
      const wasTicking = tickActive;
      stopTicking();
      await stepInFlight;
      placeAtSpawn(ag, msg.pos, msg.yaw ?? 0);
      applyEnvironment(ag, ag.envState);
      emitFrame(ag);
      if (wasTicking && anyAgentPlaying()) ensureTicking();
      break;
    }
    case "push": {
      for (const ag of targetAgents(msg.agentId)) {
        if (!ag?.sim || ag.posture === "gantry" || ag.posture === "supine") continue;
        ag.sim.push(msg.vx ?? 0.8, msg.vy ?? 0);
      }
      break;
    }
    case "command": {
      for (const ag of targetAgents(msg.agentId)) {
        if (!ag?.sim) continue;
        if (msg.clear) {
          ag.manualCommand = null;
        } else {
          ag.manualCommand = [Number(msg.vx) || 0, Number(msg.vy) || 0, Number(msg.wz) || 0];
          ag.sim.setCommand(ag.manualCommand[0], ag.manualCommand[1], ag.manualCommand[2]);
        }
      }
      break;
    }
    case "env":
      for (const ag of targetAgents(msg.agentId)) {
        applyEnvironment(ag, msg.env ?? {});
      }
      break;
    case "dropProp": {
      const ag = agents.get(msg.agentId);
      if (!ag?.sim) break;
      const wasTicking = tickActive;
      stopTicking();
      await stepInFlight;
      dropProp(ag, msg.kind === "sphere" ? "sphere" : "box");
      emitFrame(ag);
      if (wasTicking && anyAgentPlaying()) ensureTicking();
      break;
    }
    case "timeScale": {
      const scale = Math.max(0.25, Math.min(2.0, Number(msg.scale) || 1.0));
      for (const ag of targetAgents(msg.agentId)) ag.timeScale = scale;
      break;
    }
    case "dispose":
      stopTicking();
      await stepInFlight;
      for (const ag of Array.from(agents.values())) {
        await disposeAgent(ag);
      }
      agents.clear();
      self.close();
      break;
  }
}

self.onmessage = (e) => {
  const msg = e.data;
  msgQueue = msgQueue.then(() => handleMessage(msg)).catch((err) => {
    post({ type: "error", agentId: msg?.agentId ?? "", text: String(err?.message ?? err) });
  });
};
