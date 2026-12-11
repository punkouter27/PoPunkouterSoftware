// THE PLAYGROUND per-agent physics worker: runs one finished creature + ONNX brain inside the
// shared multi-zone Playground MuJoCo world (flat plaza, bumpy heightfield, 8-12 deg ramps,
// stairs/curbs, obstacle yard, and pooled dynamic props).
// Served with its own worker-only CSP ('unsafe-eval' for MuJoCo Embind) in SecurityHeaders.cs.

import loadMujoco from "../../lib/unite/mujoco/mujoco.js";
import * as ort from "../../lib/unite/ort/ort.wasm.min.mjs";
import { UniteSim, POSTURE_COMMANDS, stripMissingVisualMeshes } from "./unite-sim.js";
import {
  BUMPY_HFIELD, PLAYGROUND_BOXES, PLAYGROUND_PROPS,
  buildBumpyHeights, groundHeightAt, injectPlaygroundIntoSceneXml, zoneAt,
} from "./unite-playground-terrain.js";

const API = "/api/global/playground";

let mujoco = null;
let sim = null;
let ortSession = null;
let agentId = "";
let creatureId = "";
let skill = "stand";
let posture = "standing";
let playing = false;
let timer = 0;
let lastWall = 0;
let budget = 0;
let timeScale = 1.0;
let stepInFlight = Promise.resolve();
let msgQueue = Promise.resolve();

// Spawn & live environment state
let spawnPos = [0, 0, 0.02];
let spawnYaw = 0;
let envState = {
  gravityScale: 1.0,
  friction: 1.0,
  windMps: 0.0,
  noiseScale: 0.0,
  motorScale: 1.0,
};
let nextGustTime = 3.5;

// Pooled dynamic prop body/qpos/qvel indices
let propInfos = []; // [{ name, kind, size, rgba, bodyId, qposAdr, qvelAdr, active }]
let nextCrateIdx = 0;
let nextBallIdx = 0;
let playgroundGeomIds = new Set();

const post = (msg, transfer) => self.postMessage(msg, transfer ?? []);

async function fetchOk(url, as = "json") {
  const r = await fetch(url, { credentials: "same-origin" });
  if (!r.ok) throw new Error(`${url}: HTTP ${r.status}`);
  return as === "json" ? r.json() : as === "text" ? r.text() : new Uint8Array(await r.arrayBuffer());
}

function isLocomotionSkill(s) {
  return s === "walk" || s === "crawl" || s === "run" || s === "trot" || s === "sprint" || s === "move_forward";
}

function defaultCommandFor(s) {
  if (POSTURE_COMMANDS[s]?.default) return POSTURE_COMMANDS[s].default.slice();
  if (s === "crawl" || s === "move_forward") return [0.35, 0, 0];
  if (s === "walk" || s === "trot") return [0.55, 0, 0];
  if (s === "run" || s === "sprint") return [0.9, 0, 0];
  return [0, 0, 0];
}

function describeCreatureGeoms(model) {
  const geoms = [];
  const type = model.geom_type, size = model.geom_size, rgba = model.geom_rgba, group = model.geom_group;
  const matid = model.geom_matid, matRgba = model.mat_rgba, dataid = model.geom_dataid, body = model.geom_bodyid;
  const vert = model.mesh_vert, face = model.mesh_face;
  const vadr = model.mesh_vertadr, vnum = model.mesh_vertnum, fadr = model.mesh_faceadr, fnum = model.mesh_facenum;

  const visibleBodies = new Set();
  for (let g = 0; g < model.ngeom; g++) {
    if (group[g] <= 2 && rgba[g * 4 + 3] > 0) visibleBodies.add(body[g]);
  }
  for (let g = 0; g < model.ngeom; g++) {
    // Skip worldbody static ground/playground geoms and prop geoms — drawn once by main scene
    if (body[g] === 0 || playgroundGeomIds.has(g)) continue;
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
    out[b] = dec.decode(raw.subarray(start, end));
  }
  return out;
}

function loadPlaygroundModel(mj, cid, files) {
  const root = `/pg/${cid}`;
  const fs = mj.FS;
  const mkdirs = (dir) => {
    let cur = "";
    for (const part of dir.split("/").filter(Boolean)) {
      cur += `/${part}`;
      try { fs.mkdir(cur); } catch { /* exists */ }
    }
  };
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
  const sceneRaw = typeof files["scene.xml"] === "string"
    ? files["scene.xml"]
    : new TextDecoder().decode(files["scene.xml"]);
  const patched = injectPlaygroundIntoSceneXml(sceneRaw);
  const patchedPath = `${root}/__pg_scene.xml`;
  fs.writeFile(patchedPath, patched);
  const model = mj.MjModel.from_xml_path(patchedPath);

  // Fill the bumpy rough-terrain heightfield data
  const hid = mj.mj_name2id(model, mj.mjtObj.mjOBJ_HFIELD.value, BUMPY_HFIELD.name);
  if (hid >= 0) {
    const adr = model.hfield_adr[hid];
    const heights = buildBumpyHeights();
    for (let i = 0; i < heights.length; i++) {
      model.hfield_data[adr + i] = heights[i];
    }
  }

  // Record playground static + prop geom IDs so we don't duplicate them as creature meshes
  playgroundGeomIds = new Set();
  const skipNames = [
    "floor",
    BUMPY_HFIELD.name,
    ...PLAYGROUND_BOXES.map((b) => b.name),
    ...PLAYGROUND_PROPS.map((p) => `${p.name}_g`),
  ];
  for (const n of skipNames) {
    const gid = mj.mj_name2id(model, mj.mjtObj.mjOBJ_GEOM.value, n);
    if (gid >= 0) playgroundGeomIds.add(gid);
  }

  // Locate pooled dynamic prop bodies
  propInfos = [];
  for (const p of PLAYGROUND_PROPS) {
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
  return model;
}

function parkAllProps() {
  if (!sim) return;
  const d = sim.data;
  for (let i = 0; i < propInfos.length; i++) {
    const p = propInfos[i];
    p.active = false;
    d.qpos[p.qposAdr] = 18 + i;
    d.qpos[p.qposAdr + 1] = 18;
    d.qpos[p.qposAdr + 2] = -12;
    d.qpos[p.qposAdr + 3] = 1;
    d.qpos[p.qposAdr + 4] = 0;
    d.qpos[p.qposAdr + 5] = 0;
    d.qpos[p.qposAdr + 6] = 0;
    for (let k = 0; k < 6; k++) d.qvel[p.qvelAdr + k] = 0;
  }
}

function placeAtSpawn(pos, yaw) {
  if (!sim) return;
  spawnPos = pos.slice();
  spawnYaw = yaw;
  sim.reset();
  const d = sim.data;
  const gz = groundHeightAt(pos[0], pos[1]);
  const baseZ = Math.max(pos[2], gz) + (sim.homeZ > 0.05 ? sim.homeZ : 0.08);
  if (sim.model.nq >= 7) {
    d.qpos[0] = pos[0];
    d.qpos[1] = pos[1];
    d.qpos[2] = baseZ;
    const half = yaw * 0.5;
    d.qpos[3] = Math.cos(half);
    d.qpos[4] = 0;
    d.qpos[5] = 0;
    d.qpos[6] = Math.sin(half);
    for (let i = 0; i < Math.min(6, sim.model.nv); i++) d.qvel[i] = 0;
  }
  parkAllProps();
  mujoco.mj_forward(sim.model, sim.data);
}

function applyEnvironment(nextEnv) {
  envState = { ...envState, ...nextEnv };
  if (!sim) return;
  const m = sim.model;

  // Gravity scale
  m.opt.gravity[0] = 0;
  m.opt.gravity[1] = 0;
  m.opt.gravity[2] = -9.81 * Math.max(0.2, Math.min(2.0, envState.gravityScale));

  // Friction on floor + bumpy hfield + ramps/stairs/obstacles
  const fric = Math.max(0.15, Math.min(2.5, envState.friction));
  for (const gid of playgroundGeomIds) {
    m.geom_friction[gid * 3] = fric;
  }

  // Motor strength scale + sensor noise via UniteSim conditions (without resetting position!)
  if (sim.baseForceRange) {
    const ms = Math.max(0.4, Math.min(1.2, envState.motorScale));
    for (let i = 0; i < sim.baseForceRange.length; i++) {
      m.actuator_forcerange[i] = sim.baseForceRange[i] * ms;
    }
  }
  if (sim.conditions) {
    sim.conditions.noise = envState.noiseScale > 0.001;
    sim.conditions.motorScale = envState.motorScale;
    sim.conditions.friction = fric;
  }
}

function dropProp(kind) {
  if (!sim) return;
  const pool = propInfos.filter((p) => p.kind === kind);
  if (!pool.length) return;
  const idx = kind === "box" ? (nextCrateIdx++ % pool.length) : (nextBallIdx++ % pool.length);
  const p = pool[idx];
  const d = sim.data;
  // Place ~1.2m in front of the creature based on current yaw
  const rx = d.qpos[0] ?? 0, ry = d.qpos[1] ?? 0, rz = d.qpos[2] ?? 0.5;
  const w = d.qpos[3] ?? 1, x = d.qpos[4] ?? 0, y = d.qpos[5] ?? 0, z = d.qpos[6] ?? 0;
  const yaw = Math.atan2(2 * (w * z + x * y), 1 - 2 * (y * y + z * z));
  const dist = kind === "sphere" ? 1.8 : 1.15;
  const px = rx + Math.cos(yaw) * dist;
  const py = ry + Math.sin(yaw) * dist;
  const gz = groundHeightAt(px, py);
  p.active = true;
  d.qpos[p.qposAdr] = px;
  d.qpos[p.qposAdr + 1] = py;
  d.qpos[p.qposAdr + 2] = Math.max(gz, rz) + (kind === "box" ? 0.9 : 0.35);
  d.qpos[p.qposAdr + 3] = 1;
  d.qpos[p.qposAdr + 4] = 0;
  d.qpos[p.qposAdr + 5] = 0;
  d.qpos[p.qposAdr + 6] = 0;
  for (let k = 0; k < 6; k++) d.qvel[p.qvelAdr + k] = 0;
  if (kind === "sphere") {
    // Roll ball gently toward the agent
    d.qvel[p.qvelAdr] = -Math.cos(yaw) * 2.2;
    d.qvel[p.qvelAdr + 1] = -Math.sin(yaw) * 2.2;
  }
  mujoco.mj_forward(sim.model, sim.data);
}

function updateArenaSteering() {
  if (!sim || !isLocomotionSkill(skill)) return;
  const d = sim.data;
  const rx = d.qpos[0] ?? 0, ry = d.qpos[1] ?? 0;
  const distFromCenter = Math.hypot(rx, ry);
  const baseCmd = defaultCommandFor(skill);
  if (distFromCenter > 15.5) {
    // Gently steer back toward the center of the playground so agents never wander off the map
    const w = d.qpos[3] ?? 1, x = d.qpos[4] ?? 0, y = d.qpos[5] ?? 0, z = d.qpos[6] ?? 0;
    const yaw = Math.atan2(2 * (w * z + x * y), 1 - 2 * (y * y + z * z));
    const desired = Math.atan2(-ry, -rx);
    let err = desired - yaw;
    while (err > Math.PI) err -= 2 * Math.PI;
    while (err < -Math.PI) err += 2 * Math.PI;
    sim.setCommand(baseCmd[0], 0, Math.max(-0.7, Math.min(0.7, err * 0.9)));
  } else {
    sim.setCommand(baseCmd[0], baseCmd[1], baseCmd[2]);
  }
}

function emitFrame() {
  const xpos = new Float32Array(sim.data.geom_xpos);
  const xmat = new Float32Array(sim.data.geom_xmat);
  const bxpos = new Float32Array(sim.data.xpos);
  const bxmat = new Float32Array(sim.data.xmat);
  const rx = sim.data.qpos[0] ?? 0, ry = sim.data.qpos[1] ?? 0, rz = sim.data.qpos[2] ?? 0;
  const vx = sim.data.qvel[0] ?? 0, vy = sim.data.qvel[1] ?? 0;
  const activeProps = propInfos.filter((p) => p.active).map((p) => ({
    name: p.name,
    kind: p.kind,
    size: p.size,
    rgba: p.rgba,
    pos: [bxpos[p.bodyId * 3], bxpos[p.bodyId * 3 + 1], bxpos[p.bodyId * 3 + 2]],
    mat: Array.from(bxmat.subarray(p.bodyId * 9, p.bodyId * 9 + 9)),
  }));
  post({
    type: "frame",
    agentId,
    time: sim.time,
    fellAtStep: sim.fellAtStep,
    rootPos: [rx, ry, rz],
    speed: Math.hypot(vx, vy),
    zone: zoneAt(rx, ry),
    xpos, xmat, bxpos, bxmat,
    props: activeProps,
  }, [xpos.buffer, xmat.buffer, bxpos.buffer, bxmat.buffer]);
}

async function tick() {
  if (!playing || !sim) return;
  let resolveStep;
  stepInFlight = new Promise((r) => { resolveStep = r; });
  try {
    const now = performance.now();
    budget = Math.min(budget + ((now - lastWall) / 1000) * timeScale, sim.controlDt * 2);
    lastWall = now;
    let stepped = false;
    while (budget >= sim.controlDt) {
      updateArenaSteering();
      if (envState.windMps > 0.05 && sim.time >= nextGustTime) {
        const ang = (sim.time * 1.7) % (Math.PI * 2);
        sim.push(Math.cos(ang) * envState.windMps, Math.sin(ang) * envState.windMps);
        nextGustTime = sim.time + 4.2;
      }
      await sim.step();
      budget -= sim.controlDt;
      stepped = true;
    }
    if (stepped) emitFrame();
    if (playing) timer = setTimeout(tick, 1000 / 45);
  } catch (err) {
    playing = false;
    clearTimeout(timer);
    post({ type: "error", agentId, text: String(err?.message ?? err) });
  } finally {
    resolveStep();
  }
}

async function init(msg) {
  agentId = msg.agentId;
  creatureId = msg.model.id;
  skill = msg.brain.skill || "stand";
  spawnPos = msg.spawnPos ?? [0, 0, 0.02];
  spawnYaw = msg.spawnYaw ?? 0;
  envState = { ...envState, ...(msg.env ?? {}) };

  mujoco ??= await loadMujoco();

  const modelBase = `${API}/models/${encodeURIComponent(creatureId)}`;
  const contract = await fetchOk(`${modelBase}/contract.json`);
  const files = {};
  const hasSkin = Boolean(msg.model.skinFile);
  const toFetch = msg.model.files.filter((rel) => {
    if (rel === "contract.json") return false;
    if (hasSkin && /^meshes\/.*\.(?:stl|obj)$/i.test(rel)) return false;
    return true;
  });
  const loaded = await Promise.all(toFetch.map(async (rel) => [rel, await fetchOk(`${modelBase}/${rel}`, "bytes")]));
  for (const [rel, bytes] of loaded) files[rel] = bytes;
  const runtime = await import(`${modelBase}/${msg.model.runtimeFile}`);
  const brainBase = `${API}/brains/${encodeURIComponent(msg.brain.name)}`;
  const sidecar = await fetchOk(`${brainBase}/sidecar`);
  if (sidecar.posture) posture = sidecar.posture;
  if (sidecar.skill) skill = sidecar.skill;

  const onnx = await fetchOk(`${brainBase}/onnx`, "bytes");
  ort.env.wasm.numThreads = 1;
  ort.env.logLevel = "error";
  ort.env.wasm.wasmPaths = new URL("../../lib/unite/ort/", import.meta.url).href;
  if (ortSession) {
    try { await ortSession.release?.(); } catch { /* ignore */ }
    ortSession = null;
  }
  const session = await ort.InferenceSession.create(onnx, { executionProviders: ["wasm"] });
  ortSession = session;
  const inName = session.inputNames[0], outName = session.outputNames[0];
  const policy = async (obs) =>
    (await session.run({ [inName]: new ort.Tensor("float32", obs, [1, obs.length]) }))[outName].data;

  sim?.dispose();
  const model = loadPlaygroundModel(mujoco, creatureId, files);
  const initialCmd = defaultCommandFor(skill);
  sim = new UniteSim({
    mujoco, model, contract, runtime, policy,
    posture: posture === "gantry" ? "standing" : posture, // Free-roam in playground
    command: initialCmd,
    termination: msg.model.termination,
  });

  placeAtSpawn(spawnPos, spawnYaw);
  applyEnvironment(envState);

  post({
    type: "ready",
    agentId,
    creatureId,
    brainName: msg.brain.name,
    skill,
    geoms: describeCreatureGeoms(model),
    bodies: bodyNames(model),
    controlDt: sim.controlDt,
    homeZ: sim.homeZ,
    skinUrl: msg.model.skinFile ? `${modelBase}/${msg.model.skinFile}` : null,
  });
  emitFrame();

  if (msg.autoPlay !== false) {
    playing = true;
    lastWall = performance.now();
    budget = 0;
    timer = setTimeout(tick, 1000 / 45);
  }
}

async function handleMessage(msg) {
  switch (msg.type) {
    case "init":
      playing = false;
      clearTimeout(timer);
      await stepInFlight;
      await init(msg);
      break;
    case "play":
      if (!sim || playing) break;
      playing = true;
      lastWall = performance.now();
      budget = 0;
      timer = setTimeout(tick, 1000 / 45);
      break;
    case "pause":
      playing = false;
      clearTimeout(timer);
      break;
    case "reset":
      if (!sim) break;
      await stepInFlight;
      placeAtSpawn(spawnPos, spawnYaw);
      applyEnvironment(envState);
      nextGustTime = 3.5;
      emitFrame();
      break;
    case "teleport":
      if (!sim) break;
      await stepInFlight;
      placeAtSpawn(msg.pos, msg.yaw ?? 0);
      applyEnvironment(envState);
      emitFrame();
      break;
    case "push":
      if (!sim) break;
      sim.push(msg.vx ?? 0.8, msg.vy ?? 0);
      break;
    case "env":
      applyEnvironment(msg.env ?? {});
      break;
    case "dropProp":
      if (!sim) break;
      await stepInFlight;
      dropProp(msg.kind === "sphere" ? "sphere" : "box");
      emitFrame();
      break;
    case "timeScale":
      timeScale = Math.max(0.25, Math.min(2.0, Number(msg.scale) || 1.0));
      break;
    case "dispose":
      playing = false;
      clearTimeout(timer);
      await stepInFlight;
      sim?.dispose();
      sim = null;
      if (ortSession) { try { await ortSession.release?.(); } catch { /* ignore */ } ortSession = null; }
      self.close();
      break;
  }
}

self.onmessage = (e) => {
  msgQueue = msgQueue.then(() => handleMessage(e.data)).catch((err) => {
    post({ type: "error", agentId, text: String(err?.message ?? err) });
  });
};
