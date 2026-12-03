// UNITE live player, page side: draws what unite-worker.js simulates. three.js only; no physics here.
// GlobalUniteLive.razor imports this module and calls start / play / pause / reset / push / dispose.
// Coordinates stay MuJoCo's (Z up): the camera's up vector is +Z. Everything MuJoCo draws sits in one `world` group.
// Rough ground is the trainer's rocky heightfield (unite-sim.js): the worker sends its heights once, its pose comes
// with every frame, and the page draws the 8 x 8 m of it around the creature while it is raised through the floor.
// A slope condition is gravity tilted under a flat floor (as unite_eval.py models it); the page shows the same physics
// the natural way round by turning that group until gravity points straight down, so the floor looks sloped.
// The model is drawn as its rigged skinned mesh, creatures/<id>/skin.glb (UNITE R47: one bone per MuJoCo body, named
// after it), each bone set to its body's world transform every frame; the physics geoms are the fallback and a toggle.

import * as THREE from "../../lib/unite/three/three.module.min.js";
import { OrbitControls } from "../../lib/unite/three/OrbitControls.js";
import { GLTFLoader } from "../../lib/unite/three/GLTFLoader.js";

const API = "/api/global/unite";
const players = new Map();
let nextId = 1;

const GEOM = { PLANE: 0, SPHERE: 2, CAPSULE: 3, ELLIPSOID: 4, CYLINDER: 5, BOX: 6, MESH: 7 };

function checkerTexture() {
  const c = document.createElement("canvas");
  c.width = c.height = 128;
  const g = c.getContext("2d");
  for (let y = 0; y < 2; y++) for (let x = 0; x < 2; x++) {
    g.fillStyle = (x + y) % 2 ? "#2a2e35" : "#3a3f48";
    g.fillRect(x * 64, y * 64, 64, 64);
  }
  const t = new THREE.CanvasTexture(c);
  t.wrapS = t.wrapT = THREE.RepeatWrapping;
  t.repeat.set(40, 40);
  t.colorSpace = THREE.SRGBColorSpace;
  return t;
}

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
      s.rotateX(Math.PI / 2); // three's capsule runs along Y, MuJoCo's along Z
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

function buildScene(p, geoms, homeZ) {
  const { world } = p;
  for (const obj of p.objects.values()) world.remove(obj);
  p.objects.clear();
  for (const d of geoms) {
    let obj;
    if (d.type === GEOM.PLANE) {
      obj = new THREE.Mesh(new THREE.PlaneGeometry(80, 80),
        new THREE.MeshStandardMaterial({ map: checkerTexture(), roughness: 0.95 }));
      obj.receiveShadow = true;
    } else {
      const geo = geometryFor(d);
      if (!geo) continue;
      const [r, g, b, alpha] = d.rgba;
      obj = new THREE.Mesh(geo, new THREE.MeshStandardMaterial({
        color: new THREE.Color(r, g, b), roughness: 0.55, metalness: 0.1,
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
  p.camera.position.set(2.2 * p.homeZ + 1, -2.6 * p.homeZ - 1, 1.2 * p.homeZ + 0.3);
  p.controls.target.set(0, 0, 0.7 * p.homeZ);
  p.controls.update();
  applyView(p);
}

const PATCH_CELLS = 200; // 8 m at the field's 4 cm cells

/** The mesh the rocky ground is drawn with: one fixed-size grid, refilled from the field when it has to move. */
function makeTerrain(p, info) {
  const k = PATCH_CELLS + 1;
  const geo = new THREE.PlaneGeometry(1, 1, PATCH_CELLS, PATCH_CELLS);
  geo.setAttribute("color", new THREE.BufferAttribute(new Float32Array(k * k * 3), 3));
  const mesh = new THREE.Mesh(geo, new THREE.MeshStandardMaterial({
    vertexColors: true, roughness: 1, metalness: 0, flatShading: true, polygonOffset: true, polygonOffsetFactor: -1,
  }));
  mesh.castShadow = mesh.receiveShadow = true;
  mesh.visible = false;
  mesh.frustumCulled = false;
  p.world.add(mesh);
  p.terrain = { ...info, mesh, key: "" };
}

const LOW = new THREE.Color(0.20, 0.18, 0.16), HIGH = new THREE.Color(0.72, 0.68, 0.60), tmpC = new THREE.Color();

/** Show the rocky ground under the creature when it is raised (parked = hidden), refilling the patch as needed. */
function updateTerrain(p, bxpos) {
  const t = p.terrain;
  if (!t || !bxpos) return;
  const b3 = t.body * 3, ox = bxpos[b3], oy = bxpos[b3 + 1], oz = bxpos[b3 + 2];
  const raised = oz > -0.5;
  t.mesh.visible = raised;
  if (!raised) return;
  const { n, half_size_m: half, cell_m: cell, top_m: top } = t.meta;
  // the patch's corner cell: the creature's root in field coordinates, snapped to 1 m so it is refilled rarely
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

const tmpM = new THREE.Matrix4();
const tmpV = new THREE.Vector3();
const DOWN = new THREE.Vector3(0, 0, -1);

/** Turn the drawn world so the condition's gravity points straight down (a flat world when there is no slope). */
function tiltWorld(p, slopeDeg, headingDeg) {
  const r = (slopeDeg || 0) * Math.PI / 180, h = (headingDeg || 0) * Math.PI / 180;
  const g = new THREE.Vector3(Math.sin(r) * Math.cos(h), Math.sin(r) * Math.sin(h), -Math.cos(r));
  p.world.quaternion.setFromUnitVectors(g, DOWN);
  p.world.updateMatrixWorld(true);
}

/** Object i's world transform (row-major 3x3 xmat + xpos, MuJoCo Z-up) into `out`. */
function worldMatrix(out, xpos, xmat, i) {
  const i3 = i * 3, i9 = i * 9;
  return out.set(
    xmat[i9], xmat[i9 + 1], xmat[i9 + 2], xpos[i3],
    xmat[i9 + 3], xmat[i9 + 4], xmat[i9 + 5], xpos[i3 + 1],
    xmat[i9 + 6], xmat[i9 + 7], xmat[i9 + 8], xpos[i3 + 2],
    0, 0, 0, 1);
}

/**
 * Pose the skin: every matched bone's world matrix is its body's MuJoCo world transform inside the tilted `world`
 * group. three skins with boneWorld x boneInverse, and the GLB's inverse bind matrices are inv(Y-up x home body
 * transform), so a vertex lands at body transform x (its offset from the body at home): where the geom it was made
 * from is. The GLB's own Y-up root rotation drops out.
 */
function applySkin(p, bxpos, bxmat) {
  if (!p.skin || !bxpos) return;
  for (const [b, bone] of p.skin.bones) {
    bone.matrixWorld.multiplyMatrices(p.world.matrixWorld, worldMatrix(tmpM, bxpos, bxmat, b));
  }
}

/**
 * Bind a loaded skin.glb to the bodies of the running model; null when it has no skinned mesh or none of its bones
 * is a body. Bones driven from the physics stop deriving their world matrix from the hierarchy.
 */
function attachSkin(p, gltf, bodies) {
  const root = gltf.scene;
  root.rotation.x = Math.PI / 2; // glTF is Y-up (unite_root turns MuJoCo -90 deg about X); undo it for anything undriven
  const byName = new Map();
  // GLTFLoader names nodes through sanitizeNodeName (no spaces, dots, colons...): match the bodies the same way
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
      o.frustumCulled = false; // its bind-pose bounds do not follow the bones
      if (o.isSkinnedMesh) skinned += 1;
    }
  });
  if (!skinned || !bones.length) return null;
  p.world.add(root);
  return { root, bones, matched: bones.length, total: named };
}

/** Skin and/or physics geoms; with both, the geoms are wireframes over the skin. The floor always shows. */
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

function applyFrame(p, xpos, xmat) {
  let rootSet = false;
  for (const [id, obj] of p.objects) {
    const i3 = id * 3;
    // geom_xmat is row-major 3x3; Matrix4.set takes row-major arguments too.
    obj.matrix.copy(worldMatrix(tmpM, xpos, xmat, id));
    obj.matrixWorldNeedsUpdate = true;
    if (!rootSet && obj.userData.body === 1) {
      // follow the root body sideways so a walking brain stays in view; keep the user's orbit
      tmpV.set(xpos[i3], xpos[i3 + 1], xpos[i3 + 2]).applyQuaternion(p.world.quaternion);
      const dx = tmpV.x - p.follow.x, dy = tmpV.y - p.follow.y;
      p.follow.set(tmpV.x, tmpV.y, 0);
      p.camera.position.x += dx; p.camera.position.y += dy;
      p.controls.target.x += dx; p.controls.target.y += dy;
      rootSet = true;
    }
  }
}

/**
 * Start a player on `canvas`.
 * opts: { creature, gallery (creature entry), brain (entry or null), view: {skin, physics} }
 * dotnet: DotNetObjectReference with [JSInvokable] OnProgress(string), OnReady(json), OnFrame(time, fellAtStep),
 *         OnError(string), OnSkin(loaded, note)
 */
export function start(canvas, opts, dotnet) {
  const renderer = new THREE.WebGLRenderer({ canvas, antialias: true });
  renderer.setPixelRatio(Math.min(window.devicePixelRatio, 2));
  renderer.shadowMap.enabled = true;
  const scene = new THREE.Scene();
  scene.background = new THREE.Color(0x1b1e24);
  scene.fog = new THREE.Fog(0x1b1e24, 12, 40);
  const camera = new THREE.PerspectiveCamera(45, 1, 0.05, 200);
  camera.up.set(0, 0, 1);
  scene.add(new THREE.HemisphereLight(0xdfe8ff, 0x3a3020, 1.0));
  const sun = new THREE.DirectionalLight(0xffffff, 1.6);
  sun.position.set(3, -2, 6);
  sun.castShadow = true;
  sun.shadow.mapSize.set(1024, 1024);
  Object.assign(sun.shadow.camera, { left: -4, right: 4, top: 4, bottom: -4, near: 0.5, far: 20 });
  scene.add(sun, sun.target);
  const world = new THREE.Group();
  scene.add(world);
  const controls = new OrbitControls(camera, canvas);
  controls.enableDamping = true;

  const worker = new Worker(new URL("./unite-worker.js", import.meta.url), { type: "module" });
  const id = nextId++;
  const p = {
    renderer, scene, world, camera, controls, worker, sun, objects: new Map(), follow: new THREE.Vector3(),
    raf: 0, last: null, latest: null, dotnet, lastReport: 0, homeZ: 0.8, disposed: false,
    skin: null, view: { skin: opts.view?.skin ?? true, physics: opts.view?.physics ?? false },
  };
  players.set(id, p);

  const resize = () => {
    const w = canvas.clientWidth || 640, h = canvas.clientHeight || 400;
    renderer.setSize(w, h, false);
    camera.aspect = w / h;
    camera.updateProjectionMatrix();
  };
  p.resizeObserver = new ResizeObserver(resize);
  p.resizeObserver.observe(canvas);
  resize();

  // The skin downloads while the worker loads MuJoCo, and is bound to the bodies once the model is ready. Any
  // failure leaves the physics geoms on screen and tells the page why.
  const skinFile = opts.gallery?.skin;
  const skinLoad = skinFile
    ? new GLTFLoader().loadAsync(`${API}/creatures/${encodeURIComponent(opts.creature)}/${skinFile}`)
    : Promise.reject(new Error("no skin"));
  skinLoad.catch(() => { }); // reported by bindSkin
  const bindSkin = async (bodies) => {
    let note = "";
    try {
      const gltf = await skinLoad;
      if (p.disposed) return;
      p.skin = attachSkin(p, gltf, bodies);
      if (!p.skin) note = "its skin.glb has no bone named after a body of this model";
      else if (p.skin.matched < p.skin.total) note = `${p.skin.total - p.skin.matched} of its bodies have no bone in skin.glb`;
      applyView(p);
      applySkin(p, p.latest?.bxpos, p.latest?.bxmat);
    } catch (err) {
      if (p.disposed) return;
      note = skinFile ? `its skin.glb could not be loaded (${err?.message ?? err})` : "it has no skin.glb";
    }
    dotnet.invokeMethodAsync("OnSkin", !!p.skin, note);
  };

  worker.onmessage = (e) => {
    const m = e.data;
    if (m.type === "progress") dotnet.invokeMethodAsync("OnProgress", m.text);
    else if (m.type === "error") dotnet.invokeMethodAsync("OnError", m.text);
    else if (m.type === "ready") {
      buildScene(p, m.geoms, m.homeZ);
      if (p.terrain) { p.world.remove(p.terrain.mesh); p.terrain.mesh.geometry.dispose(); p.terrain = null; }
      if (m.terrain) makeTerrain(p, m.terrain);
      bindSkin(m.bodies ?? []);
      dotnet.invokeMethodAsync("OnReady", JSON.stringify({ parity: m.parity, controlDt: m.controlDt }));
    } else if (m.type === "frame") {
      p.last = p.latest = m;
      const now = performance.now();
      if (now - p.lastReport > 200) { // the status line does not need 60 Hz
        p.lastReport = now;
        dotnet.invokeMethodAsync("OnFrame", m.time, m.fellAtStep ?? -1);
      }
    }
  };
  worker.onerror = (e) => dotnet.invokeMethodAsync("OnError", e.message || "The physics worker failed to start.");

  const loop = () => {
    p.raf = requestAnimationFrame(loop);
    if (p.last) {
      applyFrame(p, p.last.xpos, p.last.xmat);
      applySkin(p, p.last.bxpos, p.last.bxmat);
      updateTerrain(p, p.last.bxpos);
      sun.position.set(p.follow.x + 3, p.follow.y - 2, 6);
      sun.target.position.set(p.follow.x, p.follow.y, 0);
      p.last = null;
    }
    controls.update();
    renderer.render(scene, camera);
  };
  loop();

  worker.postMessage({
    type: "init", creature: opts.creature, gallery: opts.gallery, brain: opts.brain ?? null, noiseStd: opts.noiseStd ?? null,
  });
  return id;
}

/** Show the skin, the physics geoms, or both. Without a skin (or with neither asked for) the geoms show. */
export function setView(id, view) {
  const p = players.get(id);
  if (!p) return;
  p.view = { skin: !!view?.skin, physics: !!view?.physics };
  applyView(p);
}

export function play(id) { players.get(id)?.worker.postMessage({ type: "play" }); }
export function pause(id) { players.get(id)?.worker.postMessage({ type: "pause" }); }
export function reset(id) { players.get(id)?.worker.postMessage({ type: "reset" }); }

/** Envelope conditions (unite-sim.js setConditions fields) from the page's sliders; the episode restarts. */
export function setConditions(id, conditions) {
  const p = players.get(id);
  if (!p) return;
  tiltWorld(p, conditions?.slopeDeg, conditions?.slopeHeadingDeg);
  p.worker.postMessage({ type: "conditions", conditions });
}

/** Shove the creature sideways at `speed` m/s in a random direction, like the trainer's push. */
export function push(id, speed) {
  const a = Math.random() * 2 * Math.PI;
  players.get(id)?.worker.postMessage({ type: "push", vx: speed * Math.cos(a), vy: speed * Math.sin(a) });
}

export function dispose(id) {
  const p = players.get(id);
  if (!p) return;
  p.disposed = true;
  cancelAnimationFrame(p.raf);
  p.resizeObserver.disconnect();
  p.worker.postMessage({ type: "dispose" });
  p.controls.dispose();
  p.renderer.dispose();
  players.delete(id);
}
