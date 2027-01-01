// UNITE live player, page side: draws what unite-worker.js simulates. Three.js only; no physics here.

import * as THREE from "../../lib/unite/three/three.module.min.js";
import { OrbitControls } from "../../lib/unite/three/OrbitControls.js";
import { GLTFLoader } from "../../lib/unite/three/GLTFLoader.js";
import { buildGantryStand, buildSupineMat } from "./unite-gantry-stand.js";
import { applyStudioLighting, setMeshShaderMode } from "./unite-vfx.js";

const API = "/api/global/unite";
const players = new Map();
let nextId = 1;

const GEOM = { PLANE: 0, SPHERE: 2, CAPSULE: 3, ELLIPSOID: 4, CYLINDER: 5, BOX: 6, MESH: 7 };
const PATCH_CELLS = 200;
const LOW = new THREE.Color(0.20, 0.18, 0.16);
const HIGH = new THREE.Color(0.72, 0.68, 0.60);
const tmpC = new THREE.Color();
const tmpM = new THREE.Matrix4();
const tmpV = new THREE.Vector3();
const DOWN = new THREE.Vector3(0, 0, -1);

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
      const idx = d.faces instanceof Uint32Array ? d.faces : new Uint32Array(d.faces);
      s.setIndex(new THREE.BufferAttribute(idx, 1));
      s.computeVertexNormals();
      return s;
    }
    default: return null;
  }
}

function makeFloorMaterial() {
  const c = document.createElement("canvas");
  c.width = c.height = 256;
  const ctx = c.getContext("2d");
  ctx.fillStyle = "#1f2430";
  ctx.fillRect(0, 0, 256, 256);
  ctx.fillStyle = "#262c3a";
  ctx.fillRect(0, 0, 128, 128);
  ctx.fillRect(128, 128, 128, 128);
  ctx.strokeStyle = "rgba(255,255,255,0.06)";
  ctx.lineWidth = 2;
  ctx.strokeRect(1, 1, 254, 254);
  const tex = new THREE.CanvasTexture(c);
  tex.wrapS = tex.wrapT = THREE.RepeatWrapping;
  tex.repeat.set(40, 40);
  tex.anisotropy = 4;
  return new THREE.MeshStandardMaterial({ map: tex, roughness: 0.85, metalness: 0.05 });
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
      p.floorMat ??= makeFloorMaterial();
      obj = new THREE.Mesh(new THREE.PlaneGeometry(80, 80), p.floorMat);
      obj.receiveShadow = true;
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
  p.homeZ = homeZ || 0.8;
  p.follow.set(0, 0, 0);
  p.followInitialized = false;
  if (p.stand) {
    world.remove(p.stand);
    disposeObjectTree(p.stand);
    p.stand = null;
  }
  if (p.mat) {
    world.remove(p.mat);
    disposeObjectTree(p.mat);
    p.mat = null;
  }
  if (posture === "gantry") {
    p.stand = buildGantryStand(THREE, p.homeZ);
    world.add(p.stand);
  } else if (posture === "supine") {
    p.mat = buildSupineMat(THREE);
    world.add(p.mat);
  }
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
  const key = `${c0},${r0},${ox.toFixed(4)},${oy.toFixed(4)},${oz.toFixed(5)}`;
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
    const mat = obj.material;
    if (!mat) continue;
    const overlay = skinOn && p.view.physics;
    if (overlay) {
      if (!obj.userData._origColor && mat.color) obj.userData._origColor = mat.color.clone();
      if (obj.userData._origOpacity === undefined) obj.userData._origOpacity = mat.opacity;
      if (obj.userData._origTransparent === undefined) obj.userData._origTransparent = mat.transparent;
      mat.wireframe = true;
      mat.depthTest = false;
      mat.transparent = true;
      mat.opacity = 0.85;
      if (mat.emissive) {
        mat.emissive.setHex(0x38bdf8);
        mat.emissiveIntensity = 0.9;
      }
      obj.renderOrder = 20;
      obj.castShadow = false;
    } else {
      mat.wireframe = false;
      mat.depthTest = true;
      if (obj.userData._origColor && mat.color) mat.color.copy(obj.userData._origColor);
      if (obj.userData._origOpacity !== undefined) mat.opacity = obj.userData._origOpacity;
      if (obj.userData._origTransparent !== undefined) mat.transparent = obj.userData._origTransparent;
      if (mat.emissive) {
        mat.emissive.setHex(0x000000);
        mat.emissiveIntensity = 0;
      }
      obj.renderOrder = 0;
      obj.castShadow = !skinOn;
    }
    mat.needsUpdate = true;
  }
}

function applyFrameData(p, f) {
  for (const [id, obj] of p.objects) {
    obj.matrix.copy(worldMatrix(tmpM, f.xpos, f.xmat, id));
    obj.matrixWorldNeedsUpdate = true;
  }
  if (f.bxpos && f.bxpos.length >= 6) {
    tmpV.set(f.bxpos[3], f.bxpos[4], f.bxpos[5]).applyQuaternion(p.world.quaternion);
    // Keep camera locked directly to the creature's world-space pelvis while preserving the user's OrbitControls
    // viewing angle and zoom distance — completely immune to slope Z-drift and reset/in-flight frame races.
    const ox = p.camera.position.x - p.controls.target.x;
    const oy = p.camera.position.y - p.controls.target.y;
    const oz = p.camera.position.z - p.controls.target.z;
    p.follow.copy(tmpV);
    p.controls.target.copy(tmpV);
    p.camera.position.set(tmpV.x + ox, tmpV.y + oy, tmpV.z + oz);
    p.sun.position.set(tmpV.x + 3.5, tmpV.y - 4.0, tmpV.z + 6.0);
    p.sun.target.position.set(tmpV.x, tmpV.y, tmpV.z);
  }
  applySkin(p, f.bxpos, f.bxmat);
  updateTerrain(p, f.bxpos);
}

function scheduleRender(p) {
  if (!p || p.disposed || p.contextLost || p.raf || !p.loop) return;
  p.raf = requestAnimationFrame(p.loop);
}

export function start(canvas, opts, dotnet) {
  const renderer = new THREE.WebGLRenderer({ canvas, antialias: true });
  renderer.setPixelRatio(Math.min(window.devicePixelRatio, 2));
  renderer.shadowMap.enabled = true;
  renderer.shadowMap.type = THREE.PCFSoftShadowMap;
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  renderer.toneMappingExposure = 1.05;

  const scene = new THREE.Scene();
  scene.background = new THREE.Color(0x141821);
  applyStudioLighting(renderer, scene, { outdoor: false });
  const camera = new THREE.PerspectiveCamera(45, 1, 0.05, 200);
  camera.up.set(0, 0, 1);

  scene.add(new THREE.HemisphereLight(0xdfe8ff, 0x3a3020, 1.05));
  const sun = new THREE.DirectionalLight(0xffffff, 1.65);
  sun.position.set(3.5, -4.0, 6.5);
  sun.castShadow = true;
  sun.shadow.mapSize.set(1024, 1024);
  Object.assign(sun.shadow.camera, { left: -4, right: 4, top: 4, bottom: -4, near: 0.5, far: 22 });
  // No self-shadow specks (shadow acne) on curved meshes such as the R1: ~0.8 cm a texel here.
  sun.shadow.bias = -0.0005;
  sun.shadow.normalBias = 0.01;
  scene.add(sun, sun.target);

  const world = new THREE.Group();
  scene.add(world);
  const controls = new OrbitControls(camera, canvas);
  controls.enableDamping = true;

  const worker = new Worker(new URL("./unite-worker.js", import.meta.url), { type: "module" });
  const id = nextId++;
  const p = {
    id, canvas, renderer, scene, world, camera, controls, sun, worker,
    floorMat: null, terrain: null, stand: null, mat: null, objects: new Map(), follow: new THREE.Vector3(), followInitialized: false,
    raf: 0, loop: null, last: null, latest: null, dotnet, lastReport: 0, homeZ: 0.8, disposed: false,
    playing: false, interacting: false, dampingFrames: 0, contextLost: false, wasPlayingBeforeLoss: false,
    skin: null, view: { skin: opts.view?.skin ?? true, physics: opts.view?.physics ?? false },
    cleanupEvents: null,
  };
  const safeInvoke = (method, ...args) => {
    if (p.disposed) return;
    try { p.dotnet?.invokeMethodAsync?.(method, ...args)?.catch?.(() => {}); } catch { /* ignore */ }
  };
  players.set(id, p);

  const resize = () => {
    if (p.disposed) return;
    const w = canvas.clientWidth || 640, h = canvas.clientHeight || 400;
    renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
    renderer.setSize(w, h, false);
    camera.aspect = w / h;
    camera.updateProjectionMatrix();
    scheduleRender(p);
  };
  p.resizeObserver = new ResizeObserver(resize);
  p.resizeObserver.observe(canvas);

  const onControlStart = () => { p.interacting = true; scheduleRender(p); };
  const onControlChange = () => { p.dampingFrames = 12; scheduleRender(p); };
  const onControlEnd = () => { p.interacting = false; p.dampingFrames = 12; scheduleRender(p); };
  controls.addEventListener("start", onControlStart);
  controls.addEventListener("change", onControlChange);
  controls.addEventListener("end", onControlEnd);

  const onContextLost = (e) => {
    e.preventDefault();
    p.contextLost = true;
    p.wasPlayingBeforeLoss = p.playing;
    if (p.raf) {
      cancelAnimationFrame(p.raf);
      p.raf = 0;
    }
    try { worker.postMessage({ type: "pause" }); } catch { /* ignore */ }
    safeInvoke("OnError", "3D WebGL context was lost. Waiting for the browser to restore it…");
  };
  const onContextRestored = () => {
    if (p.disposed) return;
    p.contextLost = false;
    safeInvoke("OnError", null);
    resize();
    if (p.wasPlayingBeforeLoss && p.playing) {
      try { worker.postMessage({ type: "play" }); } catch { /* ignore */ }
    }
    scheduleRender(p);
  };
  canvas.addEventListener("webglcontextlost", onContextLost);
  canvas.addEventListener("webglcontextrestored", onContextRestored);
  p.cleanupEvents = () => {
    controls.removeEventListener("start", onControlStart);
    controls.removeEventListener("change", onControlChange);
    controls.removeEventListener("end", onControlEnd);
    canvas.removeEventListener("webglcontextlost", onContextLost);
    canvas.removeEventListener("webglcontextrestored", onContextRestored);
  };

  const skinFile = opts.gallery?.skin;
  const skinLoad = skinFile
    ? new GLTFLoader().loadAsync(`${API}/creatures/${encodeURIComponent(opts.creature)}/${skinFile}`)
    : Promise.reject(new Error("no skin"));
  skinLoad.catch(() => {});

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
      scheduleRender(p);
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
    else if (m.type === "terrainReady") {
      if (p.terrain) {
        p.world.remove(p.terrain.mesh);
        disposeObjectTree(p.terrain.mesh);
        p.terrain = null;
      }
      if (m.terrain) makeTerrain(p, m.terrain);
      scheduleRender(p);
    } else if (m.type === "ready") {
      buildScene(p, m.geoms, m.homeZ, m.posture ?? "standing");
      if (p.terrain) {
        p.world.remove(p.terrain.mesh);
        disposeObjectTree(p.terrain.mesh);
        p.terrain = null;
      }
      if (m.terrain) makeTerrain(p, m.terrain);
      bindSkin(m.bodies ?? []);
      scheduleRender(p);
      safeInvoke("OnReady", JSON.stringify({
        controlDt: Number(m.controlDt) || 0.02,
        posture: m.posture ?? "standing",
        presets: m.presets ?? [],
      }));
    } else if (m.type === "frame") {
      p.last = p.latest = m;
      scheduleRender(p);
      const now = performance.now();
      if (m.time === 0 || now - p.lastReport > 200) {
        p.lastReport = now;
        safeInvoke("OnFrame", m.time, m.fellAtStep ?? -1);
      }
    }
  };
  worker.onerror = (e) => safeInvoke("OnError", e.message || "The physics worker failed to start.");

  const loop = () => {
    p.raf = 0;
    if (p.disposed || p.contextLost) return;
    if (p.last) {
      applyFrameData(p, p.last);
      p.last = null;
    }
    const moved = controls.update();
    renderer.render(scene, camera);
    if (p.dampingFrames > 0) p.dampingFrames -= 1;
    if (p.playing || p.interacting || moved || p.dampingFrames > 0 || p.last !== null) {
      p.raf = requestAnimationFrame(loop);
    }
  };
  p.loop = loop;
  resize();

  worker.postMessage({
    type: "init",
    creature: opts.creature,
    gallery: opts.gallery,
    brain: opts.brain,
    noiseStd: opts.noiseStd,
  });
  return id;
}

export function play(id) {
  const p = players.get(id);
  if (!p) return;
  p.playing = true;
  if (!p.contextLost) p.worker.postMessage({ type: "play" });
  scheduleRender(p);
}

export function pause(id) {
  const p = players.get(id);
  if (!p) return;
  p.playing = false;
  p.worker.postMessage({ type: "pause" });
}

export function reset(id) {
  const p = players.get(id);
  if (!p) return;
  p.worker.postMessage({ type: "reset" });
  scheduleRender(p);
}

export function push(id, speed) {
  const p = players.get(id);
  if (!p) return;
  const a = Math.random() * Math.PI * 2;
  p.worker.postMessage({ type: "push", vx: Math.cos(a) * speed, vy: Math.sin(a) * speed, vz: 0 });
}

export function setCommand(id, command) {
  players.get(id)?.worker.postMessage({ type: "command", command });
}

export function setConditions(id, conditions) {
  const p = players.get(id);
  if (!p) return;
  tiltWorld(p, conditions?.slopeDeg ?? 0, conditions?.slopeHeadingDeg ?? 0);
  p.worker.postMessage({ type: "conditions", conditions });
  scheduleRender(p);
}

export function setView(id, view) {
  const p = players.get(id);
  if (!p) return;
  p.view = { skin: !!view?.skin, physics: !!view?.physics };
  applyView(p);
  scheduleRender(p);
}

/** Item 2: Toggle PBR / Glass / X-Ray shader mode on live viewer meshes. */
export function setShaderMode(id, mode = "pbr") {
  const p = players.get(id);
  if (!p) return;
  for (const obj of p.objects.values()) {
    if (!obj.userData.plane) setMeshShaderMode(obj, mode);
  }
  if (p.skin?.root) setMeshShaderMode(p.skin.root, mode);
  scheduleRender(p);
}

/** Renders the current 3D frame and returns a compact JPEG data URL for AI reward tuning. */
export function captureKeyframe(id) {
  const p = players.get(id);
  if (!p || p.disposed || p.contextLost) return null;
  try {
    p.renderer.render(p.scene, p.camera);
    const src = p.canvas;
    const maxW = 512;
    const scale = src.width > maxW ? maxW / src.width : 1;
    const out = document.createElement("canvas");
    out.width = Math.max(1, Math.round(src.width * scale));
    out.height = Math.max(1, Math.round(src.height * scale));
    const ctx = out.getContext("2d");
    ctx.drawImage(src, 0, 0, out.width, out.height);
    return out.toDataURL("image/jpeg", 0.72);
  } catch {
    return null;
  }
}

export function dispose(id) {
  const p = players.get(id);
  if (!p) return;
  p.disposed = true;
  players.delete(id);
  if (p.raf) cancelAnimationFrame(p.raf);
  p.cleanupEvents?.();
  p.resizeObserver?.disconnect();
  p.worker.postMessage({ type: "dispose" });
  p.worker.terminate();
  for (const obj of p.objects.values()) disposeObjectTree(obj, p.floorMat);
  p.objects.clear();
  if (p.terrain) disposeObjectTree(p.terrain.mesh);
  if (p.stand) disposeObjectTree(p.stand);
  if (p.mat) disposeObjectTree(p.mat);
  if (p.skin) disposeObjectTree(p.skin.root);
  if (p.floorMat) disposeMaterial(p.floorMat);
  p.controls.dispose();
  p.renderer.dispose();
}
