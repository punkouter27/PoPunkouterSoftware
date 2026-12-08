// UNITE live player, page side: draws what unite-worker.js simulates. three.js only; no physics here.
// Integrates arena lighting rigs (MegaLights-style clustered lights + procedural IBL + contact AO),
// Ghost Compare (PRD D5), biomechanical GRF/CoM/ZMP gizmos, interactive drag-push & virtual sling,
// opt-in Web Audio AudioWorklet granular/modal spatial sound, MCAP flight recorder + DVR scrubbing,
// parallel 10-corner browser evaluator, WebM capture, and offline local rollout triage.

import * as THREE from "../../lib/unite/three/three.module.min.js";
import { OrbitControls } from "../../lib/unite/three/OrbitControls.js";
import { GLTFLoader } from "../../lib/unite/three/GLTFLoader.js";
import {
  ARENA_PRESETS, ArenaLightingRig, BiomechanicsOverlay, GhostOverlay,
} from "./unite-render-fx.js";
import {
  createAnalyticalFloorMaterial, FluidFloorSystem, GlassRefractionProps, ParticleAndVolumetricFx,
} from "./unite-shaders.js";

// Heavy Lab-tools / Sim Audio modules are loaded lazily via dynamic import() on first use
// so Step 5's cold load (and dual Compare Two Brains players) never download or allocate them when off.
class SimpleRingRecorder {
  constructor(maxFrames = 1800) {
    this.maxFrames = maxFrames;
    this.frames = [];
  }
  get length() { return this.frames.length; }
  clear() { this.frames.length = 0; }
  at(i) { return this.frames[i]; }
  push(m) {
    if (this.frames.length >= this.maxFrames) this.frames.shift();
    this.frames.push(m);
  }
}

const API = "/api/global/unite";
const players = new Map();
let nextId = 1;

const GEOM = { PLANE: 0, SPHERE: 2, CAPSULE: 3, ELLIPSOID: 4, CYLINDER: 5, BOX: 6, MESH: 7 };

function geometryFor(d) {
  const [a, b, c] = d.size;
  switch (d.type) {
    case GEOM.SPHERE: return new THREE.SphereGeometry(a, 24, 16);
    case GEOM.ELLIPSOID: {
      const s = new THREE.SphereGeometry(1, 24, 16);
      s.scale(a, b, c);
      return s;
    }
    case GEOM.CAPSULE: {
      const s = new THREE.CapsuleGeometry(a, 2 * b, 8, 16);
      s.rotateX(Math.PI / 2);
      return s;
    }
    case GEOM.CYLINDER: {
      const s = new THREE.CylinderGeometry(a, a, 2 * b, 24);
      s.rotateX(Math.PI / 2);
      return s;
    }
    case GEOM.BOX: return new THREE.BoxGeometry(2 * a, 2 * b, 2 * c);
    case GEOM.MESH: {
      if (!d.vertices) return null;
      const s = new THREE.BufferGeometry();
      s.setAttribute("position", new THREE.BufferAttribute(d.vertices, 3));
      s.setIndex(new THREE.BufferAttribute(d.faces, 1));
      s.computeVertexNormals();
      return s;
    }
    default: return null;
  }
}

function applyFloorPreset(p) {
  if (!p.floorMat) return;
  const preset = ARENA_PRESETS[p.arena] ?? ARENA_PRESETS.lab;
  p.floorMat.uniforms.uColorA.value.set(preset.floorA);
  p.floorMat.uniforms.uColorB.value.set(preset.floorB);
  const mode = p.arena === "court" ? 1 : p.arena === "track" ? 2 : p.arena === "soft_mat" ? 3 : 0;
  p.floorMat.uniforms.uArenaMode.value = mode;
  p.floorMat.uniforms.uLineColor.value.setHex(
    mode === 1 ? 0xfff3e0 : mode === 2 ? 0xffffff : mode === 3 ? 0x7dd3fc : 0x8a93a3,
  );
  const wet = p.wetness;
  p.floorMat.uniforms.uWetness.value = wet;
  p.fluid.active = wet > 0.05;
  p.glass.setArena(p.arena, p.follow);
  p.fx.setArena(p.arena, p.follow);
  p.audio?.setWetness(wet);
}

function disposeMaterial(mat) {
  if (!mat) return;
  for (const key of ["map", "normalMap", "roughnessMap", "metalnessMap", "emissiveMap", "aoMap"]) {
    mat[key]?.dispose?.();
  }
  mat.dispose?.();
}

function disposeObjectTree(root, keepMat = null) {
  if (!root) return;
  root.traverse((o) => {
    o.geometry?.dispose?.();
    if (Array.isArray(o.material)) {
      for (const m of o.material) if (m !== keepMat) disposeMaterial(m);
    } else if (o.material && o.material !== keepMat) {
      disposeMaterial(o.material);
    }
  });
}

function buildScene(p, geoms, homeZ, posture = "standing") {
  const { world } = p;
  for (const obj of p.objects.values()) {
    world.remove(obj);
    disposeObjectTree(obj, p.floorMat);
  }
  p.objects.clear();
  for (const d of geoms) {
    let obj;
    if (d.type === GEOM.PLANE) {
      p.floorMat ??= createAnalyticalFloorMaterial();
      p.floorMat.uniforms.uFluidTex.value = p.fluid.texture;
      obj = new THREE.Mesh(new THREE.PlaneGeometry(80, 80), p.floorMat);
      p.floorMesh = obj;
      applyFloorPreset(p);
    } else {
      const geo = geometryFor(d);
      if (!geo) continue;
      const [r, g, b, alpha] = d.rgba;
      obj = new THREE.Mesh(geo, new THREE.MeshStandardMaterial({
        color: new THREE.Color(r, g, b), roughness: 0.52, metalness: 0.14,
        transparent: alpha < 1, opacity: alpha,
      }));
      obj.castShadow = true;
    }
    obj.matrixAutoUpdate = false;
    obj.userData.body = d.body;
    obj.userData.plane = d.type === GEOM.PLANE;
    world.add(obj);
    p.objects.set(d.id, obj);
  }
  p.ghost.buildFromObjects(p.objects);
  p.homeZ = homeZ || 0.8;
  if (posture === "supine") {
    p.camera.position.set(1.25, -1.65, 1.15);
    p.controls.target.set(0, 0, 0.16);
  } else if (posture === "gantry") {
    p.camera.position.set(2.15, -0.75, 1.15);
    p.controls.target.set(0, 0, 0.85);
  } else {
    p.camera.position.set(2.2 * p.homeZ + 1, -2.6 * p.homeZ - 1, 1.2 * p.homeZ + 0.3);
    p.controls.target.set(0, 0, 0.7 * p.homeZ);
  }
  p.controls.update();
  applyView(p);
}

const PATCH_CELLS = 200;

function makeTerrain(p, info) {
  const k = PATCH_CELLS + 1;
  const geo = new THREE.PlaneGeometry(1, 1, PATCH_CELLS, PATCH_CELLS);
  geo.setAttribute("color", new THREE.BufferAttribute(new Float32Array(k * k * 3), 3));
  const mesh = new THREE.Mesh(geo, new THREE.MeshStandardMaterial({
    vertexColors: true, roughness: 0.95, metalness: 0, flatShading: true, polygonOffset: true, polygonOffsetFactor: -1,
  }));
  mesh.castShadow = mesh.receiveShadow = true;
  mesh.visible = false;
  mesh.frustumCulled = false;
  p.world.add(mesh);
  p.terrain = { ...info, mesh, key: "" };
}

const LOW = new THREE.Color(0.20, 0.18, 0.16), HIGH = new THREE.Color(0.72, 0.68, 0.60), tmpC = new THREE.Color();

function updateTerrain(p, bxpos) {
  const t = p.terrain;
  if (!t || !bxpos) return;
  const b3 = t.body * 3, ox = bxpos[b3], oy = bxpos[b3 + 1], oz = bxpos[b3 + 2];
  const raised = oz > -0.5;
  t.mesh.visible = raised;
  if (!raised) return;
  const { n, half_size_m: half, cell_m: cell, top_m: top } = t.meta;
  const rx = bxpos[3] - ox, ry = bxpos[4] - oy;
  const c0 = Math.max(0, Math.min(n - 1 - PATCH_CELLS, Math.round((Math.round(rx) + half) / cell) - PATCH_CELLS / 2));
  const r0 = Math.max(0, Math.min(n - 1 - PATCH_CELLS, Math.round((Math.round(ry) + half) / cell) - PATCH_CELLS / 2));
  const key = `${c0},${r0},${ox.toFixed(4)},${oy.toFixed(4)},${oz.toFixed(5)},${t.rev ?? 0}`;
  if (key === t.key) return;
  t.key = key;
  const pos = t.mesh.geometry.attributes.position, col = t.mesh.geometry.attributes.color, k = PATCH_CELLS + 1;
  for (let j = 0; j < k; j++) {
    for (let i = 0; i < k; i++) {
      const v = j * k + i, h = t.heights[(r0 + j) * n + (c0 + i)] / 65535;
      pos.setXYZ(v, ox - half + (c0 + i) * cell, oy - half + (r0 + j) * cell, oz + h * top);
      tmpC.copy(LOW).lerp(HIGH, h);
      col.setXYZ(v, tmpC.r, tmpC.g, tmpC.b);
    }
  }
  pos.needsUpdate = col.needsUpdate = true;
  t.mesh.geometry.computeVertexNormals();
}

const tmpM = new THREE.Matrix4();
const tmpV = new THREE.Vector3();
const camDir = new THREE.Vector3();
const DOWN = new THREE.Vector3(0, 0, -1);

function tiltWorld(p, slopeDeg, headingDeg) {
  const r = (slopeDeg || 0) * Math.PI / 180, h = (headingDeg || 0) * Math.PI / 180;
  const g = new THREE.Vector3(Math.sin(r) * Math.cos(h), Math.sin(r) * Math.sin(h), -Math.cos(r));
  p.world.quaternion.setFromUnitVectors(g, DOWN);
  p.world.updateMatrixWorld(true);
}

function worldMatrix(out, xpos, xmat, i) {
  const i3 = i * 3, i9 = i * 9;
  return out.set(
    xmat[i9], xmat[i9 + 1], xmat[i9 + 2], xpos[i3],
    xmat[i9 + 3], xmat[i9 + 4], xmat[i9 + 5], xpos[i3 + 1],
    xmat[i9 + 6], xmat[i9 + 7], xmat[i9 + 8], xpos[i3 + 2],
    0, 0, 0, 1,
  );
}

function applySkin(p, bxpos, bxmat) {
  if (!p.skin || !bxpos) return;
  for (const [b, bone] of p.skin.bones) {
    bone.matrixWorld.multiplyMatrices(p.world.matrixWorld, worldMatrix(tmpM, bxpos, bxmat, b));
  }
}

function attachSkin(p, gltf, bodies) {
  const root = gltf.scene;
  root.rotation.x = Math.PI / 2;
  const byName = new Map();
  bodies.forEach((name, b) => { if (b > 0 && name) byName.set(THREE.PropertyBinding.sanitizeNodeName(name), b); });
  const named = bodies.filter((name, b) => b > 0 && name).length;
  const bones = [];
  let skinned = 0;
  root.traverse((o) => {
    if (o.isBone && byName.has(o.name)) {
      o.matrixAutoUpdate = false;
      o.matrixWorldAutoUpdate = false;
      bones.push([byName.get(o.name), o]);
    }
    if (o.isMesh) {
      o.castShadow = true;
      o.frustumCulled = false;
      if (o.isSkinnedMesh) skinned += 1;
    }
  });
  if (!skinned || !bones.length) return null;
  p.world.add(root);
  return { root, bones, matched: bones.length, total: named };
}

function applyView(p) {
  const skinOn = !!p.skin && p.view.skin;
  const geomsOn = !skinOn || p.view.physics;
  if (p.skin) p.skin.root.visible = skinOn;
  for (const obj of p.objects.values()) {
    if (obj.userData.plane) continue;
    obj.visible = geomsOn;
    obj.material.wireframe = skinOn;
    obj.castShadow = !skinOn;
  }
}

function applyFrameData(p, f) {
  let rootSet = false;
  for (const [id, obj] of p.objects) {
    const i3 = id * 3;
    obj.matrix.copy(worldMatrix(tmpM, f.xpos, f.xmat, id));
    obj.matrixWorldNeedsUpdate = true;
    if (!rootSet && obj.userData.body === 1) {
      p.rootPos.set(f.xpos[i3], f.xpos[i3 + 1], f.xpos[i3 + 2]);
      tmpV.copy(p.rootPos).applyQuaternion(p.world.quaternion);
      const dx = tmpV.x - p.follow.x, dy = tmpV.y - p.follow.y;
      p.follow.set(tmpV.x, tmpV.y, 0);
      p.camera.position.x += dx; p.camera.position.y += dy;
      p.controls.target.x += dx; p.controls.target.y += dy;
      rootSet = true;
    }
  }
  applySkin(p, f.bxpos, f.bxmat);
  updateTerrain(p, f.bxpos);
  p.rig.updateFollow(p.follow);
  p.glass.updateFollow(p.follow);
  p.bio.update(f.telemetry, p.skin, p.rootPos);
  if (p.strain) {
    const frameDt = Math.max(0.01, Math.min(0.1, (f.time - p.lastStrainTime) || p.controlDt));
    p.lastStrainTime = f.time;
    p.strain.update(frameDt, f.telemetry, f.bxpos, p.skin, p.scrubbing);
  }
  p.ghost.applyStep(p.scrubbing ? p.scrubIndex : Math.max(0, p.recorder.length - 1));
  if (p.floorMat) {
    if (f.telemetry?.com) {
      tmpV.set(f.telemetry.com[0], f.telemetry.com[1], 0).applyQuaternion(p.world.quaternion);
      p.floorMat.uniforms.uComPos.value.set(tmpV.x, tmpV.y);
    }
    tmpV.copy(p.rootPos).applyQuaternion(p.world.quaternion);
    p.floorMat.uniforms.uPelvisPos.value.set(tmpV.x, tmpV.y, Math.max(0.1, p.rootPos.z));
    const marginNorm = Math.max(0, Math.min(1, ((f.telemetry?.marginM ?? 0.06) + 0.02) / 0.12));
    p.floorMat.uniforms.uMarginNorm.value = marginNorm;
    p.floorMat.uniforms.uBioOn.value = p.bio.enabled ? 1.0 : 0.0;
    p.floorMat.uniforms.uFluidCenter.value.set(p.follow.x, p.follow.y);
  }
  p.fx.updateFollow(p.follow);
  if (!p.scrubbing) {
    p.fx.emitFromTelemetry(f.telemetry, p.rootPos, p.wetness, p.strain?.peakThermalC ?? 25);
    if (p.bio.slingEnabled && p.rootPos.z < 0.87 * p.homeZ && performance.now() - p.lastSlingAudio > 650) {
      p.lastSlingAudio = performance.now();
      p.audio?.triggerSlingCatch();
    }
  }
  // Tick bounded autonomy supervisor only when mission/autonomy is loaded
  if (!p.scrubbing && f.telemetry && p.supervisor) {
    const dt = Math.max(0.01, Math.min(0.1, (f.time - p.lastSupTime) || p.controlDt));
    p.lastSupTime = f.time;
    const prevMissionLabel = p.missionLabel;
    const sup = p.supervisor.tick({
      time: f.time,
      dt,
      rootPos: p.rootPos,
      rootYaw: f.telemetry.rootYaw ?? 0,
      com: f.telemetry.com,
      marginM: f.telemetry.marginM ?? 0,
      fallRisk: f.telemetry.fallRisk ?? 0,
      peakTorqueRatio: f.telemetry.peakTorqueRatio ?? 0,
      staleSteps: f.telemetry.asyncStats?.staleSteps ?? 0,
      safeStop: !!f.telemetry.safeStop,
    });
    p.fsmState = sup.fsmState;
    p.missionLabel = sup.missionLabel;
    if (p.supervisor.missionActive || p.supervisor.waypoint) {
      p.worker.postMessage({ type: "command", vx: sup.command[0], vy: sup.command[1], wz: sup.command[2] });
      if (sup.triggerPushMps > 0) push(p.id, sup.triggerPushMps);
    } else if (sup.stopCommand) {
      p.worker.postMessage({ type: "command", vx: 0, vy: 0, wz: 0 });
    }
    if (sup.missionLabel !== prevMissionLabel && sup.missionLabel === "Mission complete") {
      p.lastReport = 0; // force immediate telemetry push so Blazor never drops Mission complete
    }
  }
  if (!p.scrubbing && p.audio?.enabled) {
    p.camera.getWorldDirection(camDir);
    p.audio.update(f.telemetry, p.camera.position, camDir, p.rootPos, f.fellAtStep != null && f.fellAtStep >= 0, p.strain?.peakThermalC ?? 25);
  }
}

/** Interactive click-and-drag 3D perturbation pointer handlers (when Drag-Push mode is enabled). */
function attachDragPush(p, canvas) {
  const ray = new THREE.Raycaster();
  const plane = new THREE.Plane(new THREE.Vector3(0, 0, 1), 0);
  const hit = new THREE.Vector3();
  const startPt = new THREE.Vector3();
  const dir = new THREE.Vector3();
  const normDir = new THREE.Vector3();
  const ndc = new THREE.Vector2();
  const invWorldQ = new THREE.Quaternion();
  let dragging = false;
  let activePointerId = null;

  const toWorldPoint = (ev, out) => {
    const rect = canvas.getBoundingClientRect();
    if (rect.width <= 0 || rect.height <= 0) return null;
    ndc.set(
      ((ev.clientX - rect.left) / rect.width) * 2 - 1,
      -((ev.clientY - rect.top) / rect.height) * 2 + 1,
    );
    plane.constant = -(p.rootPos.z || p.homeZ);
    ray.setFromCamera(ndc, p.camera);
    return ray.ray.intersectPlane(plane, out);
  };

  const cancelDrag = (pointerId = activePointerId) => {
    if (!dragging) return;
    dragging = false;
    activePointerId = null;
    p.controls.enabled = true;
    p.bio.setDragVector(null, null, 0);
    p.audio?.setDragTension(0);
    if (pointerId != null) {
      try { canvas.releasePointerCapture?.(pointerId); } catch { /* ignore */ }
    }
  };
  p.abortDrag = () => cancelDrag();

  const onDown = (ev) => {
    if (!p.dragPushMode || ev.button !== 0) return;
    if (toWorldPoint(ev, startPt)) {
      dragging = true;
      activePointerId = ev.pointerId;
      p.controls.enabled = false;
      try { canvas.setPointerCapture?.(ev.pointerId); } catch { /* ignore */ }
    }
  };
  const onMove = (ev) => {
    if (!dragging) return;
    if (toWorldPoint(ev, hit)) {
      dir.subVectors(hit, startPt);
      const len = dir.length();
      if (len > 0.05) {
        normDir.copy(dir).divideScalar(len);
        p.bio.setDragVector(p.rootPos, normDir, len);
        p.audio?.setDragTension(Math.min(1, len / 1.8));
      }
    }
  };
  const onUp = (ev) => {
    if (!dragging) return;
    cancelDrag(ev.pointerId);
    if (toWorldPoint(ev, hit)) {
      dir.subVectors(hit, startPt);
      const mag = Math.min(2.2, dir.length() * 1.15);
      if (mag > 0.08) {
        dir.normalize().multiplyScalar(mag);
        // Transform push vector from tilted scene space back into MuJoCo local space on slopes
        invWorldQ.copy(p.world.quaternion).invert();
        dir.applyQuaternion(invWorldQ);
        p.worker.postMessage({ type: "push", vx: dir.x, vy: dir.y, vz: 0 });
        p.audio?.triggerVocal(Math.min(1, mag / 1.5));
        if (p.floorMat) {
          tmpV.copy(p.rootPos).applyQuaternion(p.world.quaternion);
          p.floorMat.uniforms.uPulseCenter.value.set(tmpV.x, tmpV.y);
          p.floorMat.uniforms.uPulseAge.value = 0;
        }
      }
    }
  };
  const onCancel = (ev) => cancelDrag(ev.pointerId);
  canvas.addEventListener("pointerdown", onDown);
  canvas.addEventListener("pointermove", onMove);
  canvas.addEventListener("pointerup", onUp);
  canvas.addEventListener("pointercancel", onCancel);
  return () => {
    cancelDrag();
    canvas.removeEventListener("pointerdown", onDown);
    canvas.removeEventListener("pointermove", onMove);
    canvas.removeEventListener("pointerup", onUp);
    canvas.removeEventListener("pointercancel", onCancel);
  };
}

export function start(canvas, opts, dotnet) {
  const renderer = new THREE.WebGLRenderer({ canvas, antialias: true, preserveDrawingBuffer: true });
  renderer.setPixelRatio(Math.min(window.devicePixelRatio, 2));
  renderer.shadowMap.enabled = true;
  renderer.shadowMap.type = THREE.PCFSoftShadowMap;
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  renderer.toneMappingExposure = 1.05;

  const scene = new THREE.Scene();
  const camera = new THREE.PerspectiveCamera(45, 1, 0.05, 200);
  camera.up.set(0, 0, 1);

  const hemi = new THREE.HemisphereLight(0xdfe8ff, 0x3a3020, 1.0);
  scene.add(hemi);
  const sun = new THREE.DirectionalLight(0xffffff, 1.6);
  sun.castShadow = true;
  sun.shadow.mapSize.set(1024, 1024);
  Object.assign(sun.shadow.camera, { left: -4, right: 4, top: 4, bottom: -4, near: 0.5, far: 22 });
  scene.add(sun, sun.target);

  const world = new THREE.Group();
  scene.add(world);
  const controls = new OrbitControls(camera, canvas);
  controls.enableDamping = true;

  const rig = new ArenaLightingRig(scene, renderer, hemi, sun);
  const bio = new BiomechanicsOverlay(world);
  const ghost = new GhostOverlay(world);
  const fluid = new FluidFloorSystem(renderer);
  const glass = new GlassRefractionProps(world);
  const fx = new ParticleAndVolumetricFx(world);
  const recorder = new SimpleRingRecorder(1800);

  const worker = new Worker(new URL("./unite-worker.js", import.meta.url), { type: "module" });
  const id = nextId++;
  const p = {
    id, canvas, renderer, scene, world, camera, controls, worker, rig, bio, ghost, fluid, glass, fx, recorder,
    strain: null, director: null, audio: null, capture: null, supervisor: null,
    opts, floorMesh: null, floorMat: null, arena: "lab", wetness: 0, condWetness: 0,
    lastSlopeDeg: 0, lastSlopeHeadingDeg: 0,
    dragPushMode: false, scrubbing: false, scrubIndex: 0, viewW: 640, viewH: 360, lastLoopMs: performance.now(),
    lastSlingAudio: 0, lastSupTime: 0, lastStrainTime: 0, controlDt: 0.02, fsmState: "IdleStand", missionLabel: "",
    evalAbort: null, pushAbort: null, saliencyResolvers: [],
    objects: new Map(), follow: new THREE.Vector3(), rootPos: new THREE.Vector3(0, 0, 0.8),
    raf: 0, last: null, latest: null, dotnet, lastReport: 0, homeZ: 0.8, disposed: false,
    skin: null, view: { skin: opts.view?.skin ?? true, physics: opts.view?.physics ?? false },
  };
  const safeInvoke = (method, ...args) => {
    if (p.disposed) return;
    try { p.dotnet?.invokeMethodAsync?.(method, ...args)?.catch?.(() => { }); } catch { /* ignore */ }
  };
  p.detachDrag = attachDragPush(p, canvas);
  players.set(id, p);

  const resize = () => {
    const w = canvas.clientWidth || 640, h = canvas.clientHeight || 400;
    p.viewW = w;
    p.viewH = h;
    renderer.setSize(w, h, false);
    camera.aspect = w / h;
    camera.updateProjectionMatrix();
  };
  p.resizeObserver = new ResizeObserver(resize);
  p.resizeObserver.observe(canvas);
  resize();

  const skinFile = opts.gallery?.skin;
  const skinLoad = skinFile
    ? new GLTFLoader().loadAsync(`${API}/creatures/${encodeURIComponent(opts.creature)}/${skinFile}`)
    : Promise.reject(new Error("no skin"));
  skinLoad.catch(() => { });
  const bindSkin = async (bodies) => {
    let note = "";
    try {
      const gltf = await skinLoad;
      if (p.disposed) {
        disposeObjectTree(gltf?.scene);
        return;
      }
      if (p.skin) {
        p.world.remove(p.skin.root);
        disposeObjectTree(p.skin.root);
        p.skin = null;
      }
      p.skin = attachSkin(p, gltf, bodies);
      if (!p.skin) {
        disposeObjectTree(gltf?.scene);
        note = "its skin.glb has no bone named after a body of this model";
      } else if (p.skin.matched < p.skin.total) {
        note = `${p.skin.total - p.skin.matched} of its bodies have no bone in skin.glb`;
      }
      applyView(p);
      applySkin(p, p.latest?.bxpos, p.latest?.bxmat);
    } catch (err) {
      if (p.disposed) return;
      note = skinFile ? `its skin.glb could not be loaded (${err?.message ?? err})` : "it has no skin.glb";
    }
    safeInvoke("OnSkin", !!p.skin, note);
  };

  worker.onmessage = (e) => {
    if (p.disposed) return;
    const m = e.data;
    if (m.type === "progress") safeInvoke("OnProgress", m.text);
    else if (m.type === "error") safeInvoke("OnError", m.text);
    else if (m.type === "saliencyResult") {
      const resolve = p.saliencyResolvers.shift();
      resolve?.(m.report);
    } else if (m.type === "terrainReady") {
      if (p.terrain) {
        p.world.remove(p.terrain.mesh);
        disposeObjectTree(p.terrain.mesh);
        p.terrain = null;
      }
      if (m.terrain) makeTerrain(p, m.terrain);
    } else if (m.type === "terrainHeights") {
      if (p.terrain) {
        p.terrain.heights = m.heights;
        p.terrain.rev = (p.terrain.rev ?? 0) + 1;
        p.terrain.key = "";
      }
    } else if (m.type === "ready") {
      p.controlDt = Number(m.controlDt) || 0.02;
      buildScene(p, m.geoms, m.homeZ, m.posture ?? "standing");
      if (p.terrain) {
        p.world.remove(p.terrain.mesh);
        disposeObjectTree(p.terrain.mesh);
        p.terrain = null;
      }
      if (m.terrain) makeTerrain(p, m.terrain);
      bindSkin(m.bodies ?? []);
      safeInvoke("OnReady", JSON.stringify({
        parity: m.parity, controlDt: p.controlDt, ortProvider: m.ortProvider ?? "wasm",
        webGpuSupported: rig.webGpuSupported, posture: m.posture ?? "standing",
        skill: m.skill ?? "stand", command: m.command ?? [0, 0, 0], presets: m.presets ?? [],
      }));
    } else if (m.type === "frame") {
      p.last = p.latest = m;
      if (!p.scrubbing) p.recorder.push(m);
      const now = performance.now();
      if (now - p.lastReport > 200) {
        p.lastReport = now;
        safeInvoke("OnFrame", m.time, m.fellAtStep ?? -1);
        let fallFrameIndex = -1;
        if (m.fellAtStep != null && m.fellAtStep >= 0 && p.recorder.length > 0) {
          const fallT = m.fellAtStep * p.controlDt;
          for (let i = 0; i < p.recorder.frames.length; i++) {
            if (p.recorder.frames[i].time >= fallT) { fallFrameIndex = i; break; }
          }
          if (fallFrameIndex < 0) fallFrameIndex = p.recorder.length - 1;
        }
        safeInvoke("OnTelemetry", JSON.stringify({
          frames: p.recorder.length,
          fallFrameIndex,
          peakTorqueRatio: m.telemetry?.peakTorqueRatio ?? 0,
          jitter: m.telemetry?.jitter ?? 0,
          contacts: m.telemetry?.contacts?.length ?? 0,
          marginMm: Math.round((m.telemetry?.marginM ?? 0) * 1000),
          fallRisk: m.telemetry?.fallRisk ?? 0,
          fsmState: p.fsmState,
          missionLabel: p.missionLabel,
          deadlineMissPct: m.telemetry?.asyncStats?.deadlineMissPct ?? 0,
          cot: m.telemetry?.cot ?? null,
          gaitSymmetryPct: m.telemetry?.gaitSymmetryPct ?? null,
          peakThermalC: Math.round((p.strain?.peakThermalC ?? 25) * 10) / 10,
          ort: m.ortStats ?? null,
        }));
      }
    }
  };
  worker.onerror = (e) => safeInvoke("OnError", e.message || "The physics worker failed to start.");

  const loop = () => {
    if (p.disposed) return;
    p.raf = requestAnimationFrame(loop);
    const now = performance.now();
    const dt = Math.min(0.05, Math.max(0.001, (now - p.lastLoopMs) / 1000));
    p.lastLoopMs = now;
    if (p.last && !p.scrubbing) {
      applyFrameData(p, p.last);
      p.last = null;
    }
    if (p.floorMat) {
      p.floorMat.uniforms.uTime.value += dt;
      if (p.floorMat.uniforms.uPulseAge.value < 1.5) p.floorMat.uniforms.uPulseAge.value += dt;
    }
    p.fluid.step(renderer, p.follow, p.latest?.telemetry?.contacts);
    if (p.floorMat) p.floorMat.uniforms.uFluidTex.value = p.fluid.texture;
    p.fx.step(dt);
    controls.update();
    p.glass.captureAndPrepare(renderer, scene, camera, p.viewW, p.viewH);
    if (p.director) {
      p.director.update(dt, p.rootPos, p.world.quaternion, p.homeZ, p.latest?.telemetry?.fallRisk ?? 0, p.scrubbing);
      p.director.render(renderer, scene, p.viewW, p.viewH);
    } else {
      renderer.render(scene, camera);
    }
  };
  loop();

  worker.postMessage({
    type: "init", creature: opts.creature, gallery: opts.gallery, brain: opts.brain ?? null, noiseStd: opts.noiseStd ?? null,
  });
  return id;
}

export function setView(id, view) {
  const p = players.get(id);
  if (!p) return;
  p.view = { skin: !!view?.skin, physics: !!view?.physics };
  applyView(p);
}

export function play(id) {
  const p = players.get(id);
  if (!p) return;
  p.scrubbing = false;
  p.worker.postMessage({ type: "play" });
}

export function pause(id) { players.get(id)?.worker.postMessage({ type: "pause" }); }

export function reset(id) {
  const p = players.get(id);
  if (!p) return;
  p.scrubbing = false;
  p.recorder.clear();
  p.strain?.reset();
  p.lastStrainTime = 0;
  p.supervisor?.reset();
  p.lastSupTime = 0;
  p.fsmState = "IdleStand";
  p.missionLabel = "";
  p.worker.postMessage({ type: "command", vx: 0, vy: 0, wz: 0 });
  p.worker.postMessage({ type: "reset" });
}

export function setConditions(id, conditions) {
  const p = players.get(id);
  if (!p) return;
  p.scrubbing = false;
  p.recorder.clear();
  p.strain?.reset();
  p.lastStrainTime = 0;
  p.supervisor?.reset();
  p.lastSupTime = 0;
  p.fsmState = "IdleStand";
  p.missionLabel = "";
  p.lastSlopeDeg = conditions?.slopeDeg ?? 0;
  p.lastSlopeHeadingDeg = conditions?.slopeHeadingDeg ?? 0;
  // Wet-floor advection & splash audio engage automatically on low-friction / slippery conditions
  const fric = conditions?.friction;
  p.condWetness = (fric != null && fric < 0.5) ? Math.min(1, (0.55 - fric) / 0.35) : 0;
  p.wetness = Math.max(p.condWetness, p.arena === "night_glare" ? 0.65 : 0);
  p.fluid.setSlope(p.lastSlopeDeg, p.lastSlopeHeadingDeg);
  applyFloorPreset(p);
  tiltWorld(p, conditions?.slopeDeg, conditions?.slopeHeadingDeg);
  p.worker.postMessage({ type: "conditions", conditions });
}

export function push(id, speed) {
  const p = players.get(id);
  if (!p) return;
  const a = Math.random() * 2 * Math.PI;
  const cx = Math.cos(a), cy = Math.sin(a);
  p.worker.postMessage({ type: "push", vx: speed * cx, vy: speed * cy });
  p.audio?.triggerVocal(Math.min(1, speed / 1.5));
  if (p.floorMat) {
    tmpV.copy(p.rootPos).applyQuaternion(p.world.quaternion);
    p.floorMat.uniforms.uPulseCenter.value.set(tmpV.x, tmpV.y);
    p.floorMat.uniforms.uPulseDir.value.set(cx, cy);
    p.floorMat.uniforms.uPulseAge.value = 0;
  }
}

export function setArena(id, preset) {
  const p = players.get(id);
  if (!p) return;
  p.arena = preset in ARENA_PRESETS ? preset : "lab";
  p.rig.applyPreset(p.arena, p.follow);
  p.wetness = Math.max(p.condWetness, p.arena === "night_glare" ? 0.65 : 0);
  p.fluid.setSlope(p.lastSlopeDeg, p.lastSlopeHeadingDeg);
  applyFloorPreset(p);
  p.audio?.setArena(p.arena);
  p.recorder.clear();
  p.strain?.reset();
  p.lastStrainTime = 0;
  p.supervisor?.reset();
  p.lastSupTime = 0;
  p.fsmState = "IdleStand";
  p.missionLabel = "";
  p.worker.postMessage({ type: "arena", preset: p.arena });
}

export function setBiomechanics(id, enabled) { players.get(id)?.bio.setVisible(!!enabled); }

export async function setCameraMode(id, mode) {
  const p = players.get(id);
  if (!p) return "orbit";
  if (mode === "orbit" && !p.director) return "orbit";
  if (!p.director) {
    const { CameraDirector } = await import("./unite-camera-director.js");
    if (p.disposed) return "orbit";
    p.director = new CameraDirector(p.camera);
  }
  return p.director.setMode(mode);
}

export async function setStrainOverlay(id, enabled) {
  const p = players.get(id);
  if (!p) return;
  if (enabled && !p.strain) {
    const { StrainAndScuffOverlay } = await import("./unite-strain-overlay.js");
    if (p.disposed) return;
    p.strain = new StrainAndScuffOverlay(p.world);
  }
  p.strain?.setEnabled(!!enabled, p.skin);
}

export function pushDirection(id, angleDeg, speed) {
  const p = players.get(id);
  if (!p) return;
  const rad = ((Number(angleDeg) || 0) * Math.PI) / 180;
  const mag = Math.max(0.1, Math.min(2.5, Number(speed) || 0.8));
  const cx = Math.cos(rad), cy = Math.sin(rad);
  p.worker.postMessage({ type: "push", vx: mag * cx, vy: mag * cy });
  p.audio?.triggerVocal(Math.min(1, mag / 1.5));
  if (p.floorMat) {
    tmpV.copy(p.rootPos).applyQuaternion(p.world.quaternion);
    p.floorMat.uniforms.uPulseCenter.value.set(tmpV.x, tmpV.y);
    p.floorMat.uniforms.uPulseDir.value.set(cx, cy);
    p.floorMat.uniforms.uPulseAge.value = 0;
  }
}

export async function runPolarPushEnvelope(id, numAngles = 8) {
  const p = players.get(id);
  if (!p || p.disposed) return JSON.stringify({ rays: [], cancelled: true });
  p.pushAbort?.abort();
  const ac = new AbortController();
  p.pushAbort = ac;
  try {
    const { runPolarPushSweep } = await import("./unite-eval-pool.js");
    const out = await runPolarPushSweep(p.opts, numAngles, (ray, done, total) => {
      if (!p.disposed) {
        p.dotnet.invokeMethodAsync("OnPushSweepProgress", JSON.stringify({ ...ray, done, total })).catch(() => { });
      }
    }, ac.signal);
    return JSON.stringify(out);
  } finally {
    if (p.pushAbort === ac) p.pushAbort = null;
  }
}

export async function runSaliencyProbe(id) {
  const p = players.get(id);
  if (!p || p.disposed) return JSON.stringify({ ok: false, error: "Player not ready.", slots: [], warnings: [] });
  const report = await new Promise((resolve) => {
    const timerId = setTimeout(() => {
      const idx = p.saliencyResolvers.indexOf(onResult);
      if (idx >= 0) p.saliencyResolvers.splice(idx, 1);
      resolve({ ok: false, error: "Saliency probe timed out.", slots: [], warnings: [] });
    }, 15000);
    const onResult = (rep) => {
      clearTimeout(timerId);
      resolve(rep);
    };
    p.saliencyResolvers.push(onResult);
    p.worker.postMessage({ type: "computeSaliency", epsilon: 0.02 });
  });
  return JSON.stringify(report);
}

export function setSling(id, enabled) {
  const p = players.get(id);
  if (!p) return;
  p.bio.setSlingVisible(!!enabled);
  p.worker.postMessage({ type: "sling", enabled: !!enabled });
}

export function setHardwareFidelity(id, enabled) {
  players.get(id)?.worker.postMessage({ type: "hardwareFidelity", enabled: !!enabled });
}

export function setAutonomyGuard(id, enabled) {
  players.get(id)?.worker.postMessage({ type: "autonomyGuard", enabled: !!enabled });
}

export async function setMission(id, enabled) {
  const p = players.get(id);
  if (!p) return;
  if (enabled) {
    if (!p.supervisor) {
      const { AutonomySupervisor } = await import("./unite-autonomy.js");
      if (p.disposed) return;
      p.supervisor = new AutonomySupervisor();
    }
    p.supervisor.startMission(p.rootPos.x, p.rootPos.y);
  } else {
    p.supervisor?.stopMission();
    p.worker.postMessage({ type: "command", vx: 0, vy: 0, wz: 0 });
  }
}

export function setDragPush(id, enabled) {
  const p = players.get(id);
  if (!p) return;
  p.dragPushMode = !!enabled;
  if (!p.dragPushMode) p.abortDrag?.();
}

export async function setSimAudio(id, enabled) {
  const p = players.get(id);
  if (!p) return false;
  if (enabled) {
    if (!p.audio) {
      const { UniteSpatialAudio } = await import("./unite-audio.js");
      if (p.disposed) return false;
      p.audio = new UniteSpatialAudio();
      p.audio.setCreature(p.opts.creature);
    }
    await p.audio.enable(p.arena, p.opts.creature);
    p.audio.setWetness(p.wetness);
    return true;
  }
  p.audio?.disable();
  return false;
}

export function setTimeScale(id, scale) {
  const p = players.get(id);
  if (!p) return;
  const s = Number(scale) || 1.0;
  p.audio?.setTimeScale(s);
  p.worker.postMessage({ type: "timeScale", scale: s });
}

export function snapshotGhost(id) {
  const p = players.get(id);
  if (!p || p.recorder.length === 0) return 0;
  p.ghost.recordBaseline(p.recorder.frames.slice());
  p.ghost.setEnabled(true);
  return p.recorder.length;
}

export function setGhost(id, enabled) { players.get(id)?.ghost.setEnabled(!!enabled); }

export function scrubFrame(id, index) {
  const p = players.get(id);
  if (!p || p.recorder.length === 0) return -1;
  p.worker.postMessage({ type: "pause" });
  p.scrubbing = true;
  p.scrubIndex = Math.max(0, Math.min(p.recorder.length - 1, Math.floor(index)));
  p.audio?.triggerScrubTick();
  const f = p.recorder.at(p.scrubIndex);
  if (f) applyFrameData(p, f);
  return f?.time ?? 0;
}

export async function downloadMcap(id, filename) {
  const p = players.get(id);
  if (!p || p.recorder.length === 0) return false;
  const [{ encodeMcap }, { triggerBlobDownload }] = await Promise.all([
    import("./unite-mcap.js"),
    import("./unite-capture.js"),
  ]);
  const bytes = encodeMcap(p.opts.creature, p.opts.brain?.name ?? "policy", p.recorder.frames);
  triggerBlobDownload(new Blob([bytes], { type: "application/octet-stream" }), filename || `${p.opts.creature}.mcap`);
  return true;
}

export async function compareRealMcap(id, inputBytesOrBase64) {
  const p = players.get(id);
  if (!p) return JSON.stringify({ error: "Player not ready." });
  const { decodeMcap, computeSimRealDiffDeg } = await import("./unite-mcap.js");
  let bytes;
  if (inputBytesOrBase64 instanceof Uint8Array) {
    bytes = inputBytesOrBase64;
  } else {
    const raw = atob(String(inputBytesOrBase64 || ""));
    bytes = new Uint8Array(raw.length);
    for (let i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
  }
  const realFrames = decodeMcap(bytes);
  // Recorded sim buffer is downsampled to 20 Hz; allow matching R43 ticks cleanly
  const diff = computeSimRealDiffDeg(p.recorder.frames, realFrames, 200);
  return JSON.stringify({ realFrameCount: realFrames.length, ...diff });
}

export async function startRecording(id) {
  const p = players.get(id);
  if (!p) return false;
  if (!p.capture) {
    const { CanvasRecorder } = await import("./unite-capture.js");
    if (p.disposed) return false;
    p.capture = new CanvasRecorder(p.canvas);
  }
  return !!p.capture.start(60);
}

export async function stopRecording(id, filename) {
  const p = players.get(id);
  if (!p || !p.capture) return false;
  return await p.capture.stopAndDownload(filename || `${p.opts.creature}-rollout.webm`);
}

export async function captureKeyframe(id) {
  const p = players.get(id);
  if (!p) return "";
  if (!p.capture) {
    const { CanvasRecorder } = await import("./unite-capture.js");
    if (p.disposed) return "";
    p.capture = new CanvasRecorder(p.canvas);
  }
  return p.capture.captureKeyframeDataUrl(640) ?? "";
}

export async function runAllCorners(id, cornersJson) {
  const p = players.get(id);
  if (!p || p.disposed) return JSON.stringify({ results: [], worstCorner: null, cancelled: true });
  p.evalAbort?.abort();
  const ac = new AbortController();
  p.evalAbort = ac;
  const corners = JSON.parse(cornersJson || "{}");
  try {
    const { runParallelCornerEval } = await import("./unite-eval-pool.js");
    const out = await runParallelCornerEval(p.opts, corners, (res, done, total) => {
      if (!p.disposed) {
        p.dotnet.invokeMethodAsync("OnCornerProgress", JSON.stringify({ ...res, done, total })).catch(() => { });
      }
    }, ac.signal);
    return JSON.stringify(out);
  } finally {
    if (p.evalAbort === ac) p.evalAbort = null;
  }
}

export async function triageLocally(id, cornersJson, logText = "") {
  const p = players.get(id);
  const { triageRolloutLocally } = await import("./unite-local-triage.js");
  const corners = JSON.parse(cornersJson || "{}");
  const last = p?.latest;
  const dt = p?.controlDt || 0.02;
  const report = triageRolloutLocally({
    corners,
    peakTorqueRatio: last?.telemetry?.peakTorqueRatio ?? 0,
    jitter: last?.telemetry?.jitter ?? 0,
    fellAtSec: last?.fellAtStep != null && last.fellAtStep >= 0 ? last.fellAtStep * dt : null,
    logText,
  });
  return JSON.stringify(report);
}

/** Update the posture/skill command live in the browser worker without resetting. */
export function setCommand(id, command) {
  players.get(id)?.worker.postMessage({ type: "command", command });
}

export function dispose(id) {
  const p = players.get(id);
  if (!p) return;
  p.disposed = true;
  cancelAnimationFrame(p.raf);
  p.evalAbort?.abort();
  p.evalAbort = null;
  p.pushAbort?.abort();
  p.pushAbort = null;
  while (p.saliencyResolvers.length > 0) {
    p.saliencyResolvers.shift()?.({ ok: false, error: "Player disposed.", slots: [], warnings: [] });
  }
  p.detachDrag?.();
  p.resizeObserver.disconnect();
  p.capture?.dispose();
  p.audio?.dispose();
  p.rig.dispose();
  p.bio.dispose();
  p.strain?.dispose(p.skin);
  p.director?.dispose();
  p.ghost.dispose();
  p.fluid.dispose();
  p.glass.dispose();
  p.fx.dispose();
  for (const obj of p.objects.values()) {
    p.world.remove(obj);
    disposeObjectTree(obj, p.floorMat);
  }
  p.objects.clear();
  if (p.terrain) {
    p.world.remove(p.terrain.mesh);
    disposeObjectTree(p.terrain.mesh);
    p.terrain = null;
  }
  if (p.skin) {
    p.world.remove(p.skin.root);
    disposeObjectTree(p.skin.root);
    p.skin = null;
  }
  p.floorMat?.dispose();
  p.worker.postMessage({ type: "dispose" });
  p.controls.dispose();
  p.renderer.dispose();
  players.delete(id);
}
