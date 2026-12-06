// UNITE live player, worker side: MuJoCo WASM + the brain (onnxruntime-web) + unite-sim.js.
//
// Why a worker: the MuJoCo bindings (Embind) build their call thunks with `new Function`, which the site's
// CSP (`script-src 'self' 'wasm-unsafe-eval'`) blocks on every page. SecurityHeaders gives this one
// script a CSP of its own that also allows 'unsafe-eval'; a worker has no DOM, no cookies API and no
// access to the page, so the looser rule is confined to the physics. It also keeps the physics off the
// thread that draws.
//
// Messages in:  {type:"init", creature, gallery: <creature entry from gallery.json>, brain: <brain entry>|null}
//               {type:"play"} {type:"pause"} {type:"reset"} {type:"push", vx, vy} {type:"dispose"}
//               {type:"conditions", conditions}   (unite-sim.js setConditions fields; restarts the episode)
// Messages out: {type:"progress", text}
//               {type:"ready", geoms, bodies: [name per body id], parity, controlDt, homeZ,
//                terrain: {meta, heights: Uint16Array, body} | null}   (the rocky ground; its pose is in bxpos[body])
//               {type:"frame", time, fellAtStep, xpos, xmat, bxpos, bxmat}   (Float32Arrays, transferred: geom and
//               body world transforms; the page drives the skin's bones, one per body, from the body ones, UNITE R47)
//               {type:"error", text}

import loadMujoco from "../../lib/unite/mujoco/mujoco.js";
import * as ort from "../../lib/unite/ort/ort.wasm.min.mjs";
import { loadModel, UniteSim, parity, TERRAIN_NAME, GANTRY_BODY, POSTURE_COMMANDS, conditionsFromCorner } from "./unite-sim.js";
import { computePolicySaliency } from "./unite-saliency.js";

const API = "/api/global/unite";
const TERRAIN = new URL("../../data/unite/", import.meta.url).href;
let terrainLoad = null;

/** The trainer's rocky ground (unite_terrain.py --web), fetched once; null when it cannot be had (rough = old drop). */
function loadTerrain() {
  terrainLoad ??= (async () => {
    try {
      const meta = await fetchOk(`${TERRAIN}terrain.json`);
      const bytes = await fetchOk(`${TERRAIN}${meta.file}`, "bytes");
      const heights = new Uint16Array(bytes.buffer, bytes.byteOffset, bytes.byteLength / 2);
      return heights.length === meta.n * meta.n ? { meta, heights } : null;
    } catch {
      return null;
    }
  })();
  return terrainLoad;
}
let mujoco = null;
let sim = null;
let ortSession = null;
let initCtx = null;
let playing = false;
let timer = 0;
let lastWall = 0;
let budget = 0;
let timeScale = 1.0;
let ortProvider = "wasm";
let stepInFlight = Promise.resolve();
let msgQueue = Promise.resolve();
const ortTimes = [];

function recordOrtMs(ms) {
  ortTimes.push(ms);
  if (ortTimes.length > 60) ortTimes.shift();
}

function getOrtStats() {
  if (ortTimes.length === 0) return { provider: ortProvider, p50Ms: 0, p95Ms: 0, budgetPct: 0 };
  const s = ortTimes.slice().sort((a, b) => a - b);
  const p50Ms = s[Math.floor(s.length * 0.5)];
  const p95Ms = s[Math.min(s.length - 1, Math.floor(s.length * 0.95))];
  const dtMs = (sim?.controlDt ?? 0.02) * 1000;
  return { provider: ortProvider, p50Ms, p95Ms, budgetPct: Math.min(100, (p95Ms / dtMs) * 100) };
}

// The UNITE contract major (RULES.md R46) each MuJoCo pin belongs to. Sidecars written before v2 carry no
// contract_version, so their MuJoCo pin says which major they are; a sidecar with neither is v1.
const MAJOR_BY_MUJOCO = { "4.0.0": 1, "4.1.0": 2 };
const sidecarMajor = (sidecar) =>
  Number.isInteger(sidecar.contract_version) ? sidecar.contract_version : (MAJOR_BY_MUJOCO[sidecar.mujoco] ?? 1);

const post = (msg, transfer) => self.postMessage(msg, transfer ?? []);
const progress = (text) => post({ type: "progress", text });

async function fetchOk(url, as = "json") {
  const r = await fetch(url, { credentials: "same-origin" });
  if (!r.ok) throw new Error(`${url}: HTTP ${r.status}`);
  return as === "json" ? r.json() : as === "text" ? r.text() : new Uint8Array(await r.arrayBuffer());
}

/** Static description of every visible geom, for the page to build meshes once. */
function describeGeoms(model) {
  const geoms = [];
  const type = model.geom_type, size = model.geom_size, rgba = model.geom_rgba, group = model.geom_group;
  const matid = model.geom_matid, matRgba = model.mat_rgba, dataid = model.geom_dataid, body = model.geom_bodyid;
  const vert = model.mesh_vert, face = model.mesh_face;
  const vadr = model.mesh_vertadr, vnum = model.mesh_vertnum, fadr = model.mesh_faceadr, fnum = model.mesh_facenum;
  // MuJoCo shows groups 0-2 by default; 3+ are collision-only. A body with nothing visible (G1's limbs are
  // group-3 capsules only) shows its collision shapes instead, as docs/unite/tools/render_brain.py does.
  const visibleBodies = new Set();
  for (let g = 0; g < model.ngeom; g++) if (group[g] <= 2 && rgba[g * 4 + 3] > 0) visibleBodies.add(body[g]);
  for (let g = 0; g < model.ngeom; g++) {
    const bare = group[g] === 3 && body[g] > 0 && !visibleBodies.has(body[g]);
    if (group[g] > 2 && !bare) continue;
    const m = matid[g];
    const color = bare ? [0.62, 0.66, 0.72, 1]
      : m >= 0 ? Array.from(matRgba.slice(m * 4, m * 4 + 4)) : Array.from(rgba.slice(g * 4, g * 4 + 4));
    if (color[3] === 0) continue;
    const d = { id: g, type: type[g], size: Array.from(size.slice(g * 3, g * 3 + 3)), rgba: color, body: body[g] };
    if (type[g] === 7 && dataid[g] >= 0) { // mjGEOM_MESH
      const k = dataid[g];
      d.vertices = Float32Array.from(vert.subarray(vadr[k] * 3, (vadr[k] + vnum[k]) * 3));
      d.faces = Uint32Array.from(face.subarray(fadr[k] * 3, (fadr[k] + fnum[k]) * 3));
    }
    geoms.push(d);
  }
  return geoms;
}

/** Body names by body id (0 is the world), to match the skin's bones, which are named after the bodies. */
function bodyNames(model) {
  const body = mujoco.mjtObj.mjOBJ_BODY.value;
  // host bodies (terrain, gantry anchor) are not part of the creature: blank, so the skin does not look for bones
  return Array.from({ length: model.nbody }, (_, b) => {
    const name = mujoco.mj_id2name(model, body, b) ?? "";
    return name === TERRAIN_NAME || name === GANTRY_BODY ? "" : name;
  });
}

function frame() {
  const d = sim.data;
  const xpos = Float32Array.from(d.geom_xpos);
  const xmat = Float32Array.from(d.geom_xmat);
  const bxpos = Float32Array.from(d.xpos);
  const bxmat = Float32Array.from(d.xmat);
  const qpos = Float32Array.from(d.qpos);
  const telemetry = sim.readTelemetry();
  post({
    type: "frame", time: sim.time, step: sim.steps, fellAtStep: sim.fellAtStep,
    xpos, xmat, bxpos, bxmat, qpos, telemetry, ortStats: getOrtStats(),
  }, [xpos.buffer, xmat.buffer, bxpos.buffer, bxmat.buffer, qpos.buffer]);
}

/** Real-time loop: run however many control steps the wall clock owes, then post one frame. */
async function tick() {
  if (!playing || !sim) return;
  let resolveStep;
  const currentStep = new Promise((r) => { resolveStep = r; });
  stepInFlight = currentStep;
  try {
    const now = performance.now();
    budget += Math.min(0.25, (now - lastWall) / 1000) * timeScale;
    lastWall = now;
    let n = 0;
    while (playing && sim && budget >= sim.controlDt && n < 25) {
      await sim.step();
      if (!playing || !sim) break;
      budget -= sim.controlDt;
      n += 1;
    }
    if (playing && sim) {
      frame();
      timer = setTimeout(tick, 1000 / 60);
    }
  } catch (err) {
    playing = false;
    clearTimeout(timer);
    post({ type: "error", text: String(err?.message ?? err) });
  } finally {
    resolveStep();
  }
}

async function init({ creature, gallery, brain, noiseStd, skipParity = false, eagerTerrain = false }) {
  progress("Loading MuJoCo 4.1.0 (WASM)…");
  // Lazy terrain loading: skip fetching 1.22 MB terrain-v1.bin on nominal flat loads unless requested.
  const terrainP = eagerTerrain ? loadTerrain() : Promise.resolve(null);
  mujoco ??= await loadMujoco();

  progress(`Loading ${creature}: contract, scene and runtime…`);
  const base = `${API}/creatures/${encodeURIComponent(creature)}`;
  const contract = await fetchOk(`${base}/contract.json`);
  const files = {};
  for (const rel of gallery.files) {
    if (rel === "contract.json") continue;
    files[rel] = await fetchOk(`${base}/${rel}`, "bytes");
  }
  const runtime = await import(`${API}/gallery/${gallery.runtime}`);

  let policy = null;
  let ref = null;
  let posture = "standing";
  let skill = brain?.skill ?? "stand";
  if (brain) {
    // A behaviour's candidate carries its own URLs (served from its run); a store brain is fetched by hash.
    progress(`Loading brain ${brain.name}${brain.onnxUrl ? "" : " from the brain store"}…`);
    const sidecar = await fetchOk(brain.sidecarUrl ?? `${API}/brains/${brain.policySha256}/sidecar`);
    if (sidecar.posture) posture = sidecar.posture;
    if (sidecar.skill) skill = sidecar.skill;
    // R46: a brain loads only under the contract major it was built for. Say so before the hash check, which would
    // refuse it anyway (every major changes physics_sha256) but cannot say why.
    const want = Number.isInteger(contract.contract_version) ? contract.contract_version : 1;
    const got = sidecarMajor(sidecar);
    if (got !== want) {
      throw new Error(
        `Built for UNITE v${got} (MuJoCo ${sidecar.mujoco ?? "unknown"}); this viewer runs UNITE v${want} ` +
          `(MuJoCo ${contract.physics?.mujoco ?? "unknown"}). Retrain it under v${want} to play it (R46).`,
      );
    }
    if (!runtime.verifySidecarHashes(sidecar)) {
      throw new Error("The brain's sidecar hashes do not match this creature's contract (R14): refusing to load it.");
    }
    const onnx = await fetchOk(brain.onnxUrl ?? `${API}/brains/${brain.policySha256}/onnx`, "bytes");
    ort.env.wasm.numThreads = 1;
    ort.env.logLevel = "error"; // its "Unknown CPU vendor" notice is noise in a browser
    ort.env.wasm.wasmPaths = new URL("../../lib/unite/ort/", import.meta.url).href;
    // Vendored bundle (ort.wasm.min.mjs) registers WASM/CPU only; report actual provider truthfully.
    if (ortSession) {
      try { await ortSession.release?.(); } catch { /* ignore */ }
      ortSession = null;
    }
    ortProvider = "wasm";
    const session = await ort.InferenceSession.create(onnx, { executionProviders: ["wasm"] });
    ortSession = session;
    const inName = session.inputNames[0], outName = session.outputNames[0];
    ortTimes.length = 0;
    policy = async (obs) => {
      const t0 = performance.now();
      const out = (await session.run({ [inName]: new ort.Tensor("float32", obs, [1, obs.length]) }))[outName].data;
      recordOrtMs(performance.now() - t0);
      return out;
    };
    if (brain.ref && !skipParity) ref = await fetchOk(`${API}/gallery/${brain.ref}`);
    if (ref?.posture && posture === "standing") posture = ref.posture;
  }

  sim?.dispose();
  const terrain = await terrainP;
  const presetInfo = POSTURE_COMMANDS[skill] ?? null;
  const initialCommand = ref?.command ?? presetInfo?.default ?? (skill === "walk" ? [0.5, 0, 0] : [0, 0, 0]);
  initCtx = { creature, files, contract, runtime, policy, posture, command: initialCommand, termination: gallery.termination, noiseStd };
  const model = loadModel(mujoco, creature, files, terrain, posture);
  sim = new UniteSim({
    mujoco, model, contract, runtime, policy,
    posture,
    command: initCtx.command,
    termination: initCtx.termination,
    ...(noiseStd ? { noiseStd } : {}),
  });

  let par = null;
  if (ref && !skipParity) {
    progress("Checking the browser physics against the trainer's trajectory…");
    par = await parity(sim, ref, ref.steps);
  }
  const terrainInfo = terrain && sim.terrain
    ? { meta: terrain.meta, heights: Uint16Array.from(terrain.heights), body: sim.terrain.body }
    : null;
  post({
    type: "ready", geoms: describeGeoms(model), bodies: bodyNames(model), parity: par, controlDt: sim.controlDt,
    homeZ: sim.homeZ, terrain: terrainInfo, ortProvider, posture, skill, command: Array.from(sim.command),
    presets: presetInfo?.presets ?? [],
  }, terrainInfo ? [terrainInfo.heights.buffer] : []);
  frame();
}

async function ensureTerrain() {
  if (!sim || sim.terrain || !initCtx) return;
  const terrain = await loadTerrain();
  if (!terrain || !sim) return;
  const prevPlaying = playing;
  playing = false;
  clearTimeout(timer);
  await stepInFlight;
  if (!sim) return;
  const prevCond = sim.conditions;
  const prevGuard = sim.autonomyGuard;
  const prevHw = sim.hardwareFidelity;
  const prevSling = sim.safetySling;
  const prevArena = sim.arenaPreset;
  const prevCmd = sim.command ? sim.command.slice() : initCtx.command;
  sim.dispose();
  const model = loadModel(mujoco, initCtx.creature, initCtx.files, terrain, initCtx.posture ?? "standing");
  sim = new UniteSim({
    mujoco, model, contract: initCtx.contract, runtime: initCtx.runtime, policy: initCtx.policy,
    posture: initCtx.posture ?? "standing",
    command: prevCmd, termination: initCtx.termination,
    ...(initCtx.noiseStd ? { noiseStd: initCtx.noiseStd } : {}),
  });
  sim.setAutonomyGuard(prevGuard);
  sim.setHardwareFidelity(prevHw);
  sim.setSafetySling(prevSling);
  sim.setConditions(prevCond);
  if (prevArena && prevArena !== "lab") sim.setArena(prevArena);
  if (sim.terrain) {
    const tInfo = { meta: terrain.meta, heights: Uint16Array.from(terrain.heights), body: sim.terrain.body };
    post({ type: "terrainReady", terrain: tInfo }, [tInfo.heights.buffer]);
  }
  if (prevPlaying) {
    playing = true;
    lastWall = performance.now();
    budget = 0;
    timer = setTimeout(tick, 1000 / 60);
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
      tick();
      break;
    case "pause":
      playing = false;
      clearTimeout(timer);
      await stepInFlight;
      break;
    case "reset":
      await stepInFlight;
      sim?.reset();
      if (sim) frame();
      break;
    case "push":
      sim?.push(Number(msg.vx) || 0, Number(msg.vy) || 0, Number(msg.vz) || 0);
      break;
    case "arena": {
      if (!sim) break;
      const wasPlaying = playing;
      playing = false;
      clearTimeout(timer);
      await stepInFlight;
      if (!sim) break;
      if (msg.preset === "stairs") await ensureTerrain();
      const heights = sim.setArena(msg.preset);
      sim.reset();
      if (heights) post({ type: "terrainHeights", heights }, [heights.buffer]);
      frame();
      if (wasPlaying) {
        playing = true;
        lastWall = performance.now();
        budget = 0;
        timer = setTimeout(tick, 1000 / 60);
      }
      break;
    }
    case "sling":
      sim?.setSafetySling(!!msg.enabled);
      break;
    case "hardwareFidelity":
      sim?.setHardwareFidelity(!!msg.enabled);
      break;
    case "autonomyGuard":
      sim?.setAutonomyGuard(!!msg.enabled);
      break;
    case "command":
      if (Array.isArray(msg.command)) sim?.setCommand(msg.command);
      else sim?.setCommand(msg.vx, msg.vy, msg.wz);
      break;
    case "timeScale":
      timeScale = Math.max(0.1, Math.min(2.0, Number(msg.scale) || 1.0));
      break;
    case "evalCorner": {
      if (!sim) break;
      playing = false;
      clearTimeout(timer);
      await stepInFlight;
      if (!sim) break;
      const cond = conditionsFromCorner(msg.spec);
      sim.setConditions(cond);
      sim.reset();
      const totalSteps = Math.max(1, Math.round((Number(msg.seconds) || 6.0) / sim.controlDt));
      let peakTorqueRatio = 0;
      for (let s = 0; s < totalSteps; s++) {
        await sim.step();
        const t = sim.readTelemetry();
        if (t.peakTorqueRatio > peakTorqueRatio) peakTorqueRatio = t.peakTorqueRatio;
        if (sim.fellAtStep !== null) break;
      }
      post({
        type: "cornerResult",
        cornerName: msg.cornerName,
        held: sim.fellAtStep === null && peakTorqueRatio <= 0.9,
        fellAtSec: sim.fellAtStep !== null ? sim.fellAtStep * sim.controlDt : null,
        peakTorqueRatio,
      });
      break;
    }
    case "sweepPushAngle": {
      if (!sim) break;
      playing = false;
      clearTimeout(timer);
      await stepInFlight;
      if (!sim) break;
      const angleDeg = Number(msg.angleDeg) || 0;
      const rad = (angleDeg * Math.PI) / 180;
      const cx = Math.cos(rad), cy = Math.sin(rad);
      const maxMps = Math.max(0.5, Number(msg.maxPushMps) || 2.0);
      const iters = Math.max(3, Math.min(8, Math.round(Number(msg.iterations) || 6)));
      const settleSteps = Math.max(10, Math.round(0.6 / sim.controlDt));
      const holdSteps = Math.max(25, Math.round(2.4 / sim.controlDt));
      const probe = async (speed) => {
        sim.setConditions({});
        sim.reset();
        for (let s = 0; s < settleSteps; s++) {
          await sim.step();
          if (sim.fellAtStep !== null) return false;
        }
        if (speed > 0) sim.push(speed * cx, speed * cy, 0);
        for (let s = 0; s < holdSteps; s++) {
          await sim.step();
          if (sim.fellAtStep !== null) return false;
        }
        return true;
      };
      let lo = 0, hi = maxMps;
      if (!(await probe(0))) {
        hi = 0;
      } else if (await probe(maxMps)) {
        lo = maxMps;
      } else {
        for (let k = 0; k < iters; k++) {
          const mid = 0.5 * (lo + hi);
          if (await probe(mid)) lo = mid;
          else hi = mid;
        }
      }
      const mps = Math.round(lo * 1000) / 1000;
      post({
        type: "pushRayResult",
        angleDeg,
        maxSurvivableMps: mps,
        passesR37: mps >= 0.8,
      });
      break;
    }
    case "computeSaliency": {
      if (!sim) break;
      await stepInFlight;
      if (!sim) break;
      const obsSnap = Float32Array.from(sim.observe());
      const report = await computePolicySaliency(sim.policy, obsSnap, Number(msg.epsilon) || 0.02);
      post({ type: "saliencyResult", report });
      break;
    }
    case "conditions": { // an envelope condition from the page's sliders; restarts the episode
      if (!sim) break;
      const wasPlaying = playing;
      playing = false;
      clearTimeout(timer);
      await stepInFlight;
      if (!sim) break;
      if ((msg.conditions?.roughM ?? 0) > 0) await ensureTerrain();
      sim.setConditions(msg.conditions ?? {});
      sim.reset();
      frame();
      if (wasPlaying) {
        playing = true;
        lastWall = performance.now();
        budget = 0;
        timer = setTimeout(tick, 1000 / 60);
      }
      break;
    }
    case "dispose":
      playing = false;
      clearTimeout(timer);
      await stepInFlight;
      sim?.dispose();
      sim = null;
      if (ortSession) {
        try { await ortSession.release?.(); } catch { /* ignore */ }
        ortSession = null;
      }
      self.close();
      break;
  }
}

self.onmessage = (e) => {
  const msg = e.data;
  msgQueue = msgQueue
    .then(() => handleMessage(msg))
    .catch((err) => { post({ type: "error", text: String(err?.message ?? err) }); });
};
