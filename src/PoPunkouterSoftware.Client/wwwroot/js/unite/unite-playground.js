// THE PLAYGROUND multi-agent 3D renderer (Three.js): draws one shared 40x40m outdoor testing park
// (flat plaza, bumpy heightfield hills, 8-12 deg ramps, stairs/curbs, obstacle & prop yard) and
// hosts multiple live MuJoCo+ONNX creatures simultaneously via parallel Web Workers.

import * as THREE from "../../lib/unite/three/three.module.min.js";
import { OrbitControls } from "../../lib/unite/three/OrbitControls.js";
import { GLTFLoader } from "../../lib/unite/three/GLTFLoader.js";
import {
  BUMPY_HFIELD, GANTRY_STAND_ROW, PLAYGROUND_BOXES, PLAYGROUND_ZONES, sampleBumpyNorm,
} from "./unite-playground-terrain.js";
import { buildGantryStand, buildSupineMat } from "./unite-gantry-stand.js";
import {
  applyStudioLighting, createContactHeatmap, createForceVisualizer, createInstancedPerimeter,
  createParticleSystem, createSoftMat, createWaterPuddle, hasWebGpuSupport, setMeshShaderMode,
} from "./unite-vfx.js";
import { UniteAudioEngine } from "./unite-audio.js";

const WORKER_URL = new URL("./unite-playground-worker.js", import.meta.url);
const MAX_WORKERS = 2;
const GEOM = { PLANE: 0, SPHERE: 2, CAPSULE: 3, ELLIPSOID: 4, CYLINDER: 5, BOX: 6, MESH: 7 };
const instances = new Map();
let nextInstanceId = 1;

const tmpM = new THREE.Matrix4();
const tmpV = new THREE.Vector3();
const tmpPos = new THREE.Vector3();

function worldMatrix(out, pos, mat, idx) {
  const p = idx * 3, m = idx * 9;
  return out.set(
    mat[m], mat[m + 1], mat[m + 2], pos[p],
    mat[m + 3], mat[m + 4], mat[m + 5], pos[p + 1],
    mat[m + 6], mat[m + 7], mat[m + 8], pos[p + 2],
    0, 0, 0, 1,
  );
}

function geometryFor(d) {
  const [a, b, c] = d.size;
  switch (d.type) {
    case GEOM.SPHERE: return new THREE.SphereGeometry(a, 20, 14);
    case GEOM.ELLIPSOID: {
      const s = new THREE.SphereGeometry(1, 20, 14);
      s.scale(a, b, c);
      return s;
    }
    case GEOM.CAPSULE: {
      const s = new THREE.CapsuleGeometry(a, 2 * b, 8, 14);
      s.rotateX(Math.PI / 2);
      return s;
    }
    case GEOM.CYLINDER: {
      const s = new THREE.CylinderGeometry(a, a, 2 * b, 20);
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

function makeFloorTexture() {
  const size = 512;
  const c = document.createElement("canvas");
  c.width = size; c.height = size;
  const ctx = c.getContext("2d");
  ctx.fillStyle = "#dce3ec";
  ctx.fillRect(0, 0, size, size);
  ctx.fillStyle = "#cdd6e2";
  const step = size / 4;
  for (let y = 0; y < 4; y++) {
    for (let x = 0; x < 4; x++) {
      if ((x + y) % 2 === 0) ctx.fillRect(x * step, y * step, step, step);
    }
  }
  ctx.strokeStyle = "#b8c3d2";
  ctx.lineWidth = 2;
  ctx.strokeRect(1, 1, size - 2, size - 2);
  const tex = new THREE.CanvasTexture(c);
  tex.wrapS = THREE.RepeatWrapping;
  tex.wrapT = THREE.RepeatWrapping;
  tex.repeat.set(22, 22);
  tex.colorSpace = THREE.SRGBColorSpace;
  return tex;
}

function makeZoneSign(text, hexColor) {
  const c = document.createElement("canvas");
  c.width = 512; c.height = 96;
  const ctx = c.getContext("2d");
  ctx.fillStyle = "rgba(15, 23, 42, 0.82)";
  ctx.beginPath();
  ctx.roundRect(6, 6, 500, 84, 18);
  ctx.fill();
  ctx.strokeStyle = `#${hexColor.toString(16).padStart(6, "0")}`;
  ctx.lineWidth = 5;
  ctx.stroke();
  ctx.fillStyle = "#f8fafc";
  ctx.font = "700 34px Inter, system-ui, sans-serif";
  ctx.textAlign = "center";
  ctx.textBaseline = "middle";
  ctx.fillText(text, 256, 49);
  const tex = new THREE.CanvasTexture(c);
  tex.colorSpace = THREE.SRGBColorSpace;
  const mat = new THREE.SpriteMaterial({ map: tex, depthTest: false, transparent: true });
  const sp = new THREE.Sprite(mat);
  sp.scale.set(3.4, 0.64, 1);
  return sp;
}

function buildPlaygroundLandscape(world) {
  // Base 44x44m ground plane (MuJoCo Z=0)
  const floorGeo = new THREE.PlaneGeometry(46, 46);
  const floorMat = new THREE.MeshStandardMaterial({
    map: makeFloorTexture(),
    roughness: 0.88,
    metalness: 0.04,
  });
  const floor = new THREE.Mesh(floorGeo, floorMat);
  floor.receiveShadow = true;
  world.add(floor);

  // Subtle perimeter curb border
  const borderMat = new THREE.MeshStandardMaterial({ color: 0x475569, roughness: 0.7 });
  for (const [x, y, sx, sy] of [[0, 20, 40.6, 0.3], [0, -20, 40.6, 0.3], [20, 0, 0.3, 40.6], [-20, 0, 0.3, 40.6]]) {
    const m = new THREE.Mesh(new THREE.BoxGeometry(sx, sy, 0.25), borderMat);
    m.position.set(x, y, 0.125);
    m.receiveShadow = true;
    m.castShadow = true;
    world.add(m);
  }

  // Painted flat plaza accent ring (center)
  const plazaRing = new THREE.Mesh(
    new THREE.RingGeometry(5.1, 5.28, 64),
    new THREE.MeshBasicMaterial({ color: 0x3b82f6, side: THREE.DoubleSide }),
  );
  plazaRing.position.set(0, 0, 0.008);
  world.add(plazaRing);

  // Painted Gantry Stands bay strip (south of Flat Plaza, where stand-only behaviors line up)
  const bayW = GANTRY_STAND_ROW.padWidth;
  const bayD = GANTRY_STAND_ROW.padDepth;
  const bayBorder = new THREE.Mesh(
    new THREE.PlaneGeometry(bayW + 0.16, bayD + 0.16),
    new THREE.MeshBasicMaterial({ color: 0xf59e0b, side: THREE.DoubleSide }),
  );
  bayBorder.position.set(0, GANTRY_STAND_ROW.y, 0.004);
  world.add(bayBorder);
  const bayDeck = new THREE.Mesh(
    new THREE.PlaneGeometry(bayW, bayD),
    new THREE.MeshStandardMaterial({ color: 0x64748b, roughness: 0.9, metalness: 0.05 }),
  );
  bayDeck.position.set(0, GANTRY_STAND_ROW.y, 0.006);
  bayDeck.receiveShadow = true;
  world.add(bayDeck);

  // East Zone: Bumpy rough-terrain heightfield mesh (exact 1:1 match with MuJoCo hfield)
  const hf = BUMPY_HFIELD;
  const segs = hf.n - 1;
  const hfGeo = new THREE.PlaneGeometry(hf.halfX * 2, hf.halfY * 2, segs, segs);
  const posAttr = hfGeo.attributes.position;
  const colors = new Float32Array(posAttr.count * 3);
  const colLow = new THREE.Color(0xc8ad88);
  const colHigh = new THREE.Color(0x9a6b3e);
  const tmpC = new THREE.Color();
  for (let row = 0; row < hf.n; row++) {
    // Three PlaneGeometry rows go top (+Y) to bottom (-Y); MuJoCo iy goes -Y to +Y
    const iy = (hf.n - 1) - row;
    for (let ix = 0; ix < hf.n; ix++) {
      const idx = row * hf.n + ix;
      const norm = sampleBumpyNorm(ix, iy);
      posAttr.setZ(idx, norm * hf.maxZ);
      tmpC.copy(colLow).lerp(colHigh, norm);
      colors[idx * 3] = tmpC.r;
      colors[idx * 3 + 1] = tmpC.g;
      colors[idx * 3 + 2] = tmpC.b;
    }
  }
  hfGeo.setAttribute("color", new THREE.BufferAttribute(colors, 3));
  hfGeo.computeVertexNormals();
  const hfMesh = new THREE.Mesh(
    hfGeo,
    new THREE.MeshStandardMaterial({ vertexColors: true, roughness: 0.94, metalness: 0.02 }),
  );
  hfMesh.position.set(hf.centerX, hf.centerY, 0.003);
  hfMesh.receiveShadow = true;
  hfMesh.castShadow = true;
  hfMesh.userData.isPcgHeightfield = true;
  world.userData.hfMesh = hfMesh;
  world.add(hfMesh);

  // Static boxes: Ramps, Plateau, Stairs, Curbs, Hurdles, Pillars
  for (const b of PLAYGROUND_BOXES) {
    const geo = new THREE.BoxGeometry(b.size[0] * 2, b.size[1] * 2, b.size[2] * 2);
    const mat = new THREE.MeshStandardMaterial({
      color: new THREE.Color(b.rgba[0], b.rgba[1], b.rgba[2]),
      roughness: 0.72,
      metalness: 0.08,
    });
    const mesh = new THREE.Mesh(geo, mat);
    mesh.position.set(b.pos[0], b.pos[1], b.pos[2]);
    if (b.eulerDeg.some((v) => v !== 0)) {
      mesh.rotation.set(
        THREE.MathUtils.degToRad(b.eulerDeg[0]),
        THREE.MathUtils.degToRad(b.eulerDeg[1]),
        THREE.MathUtils.degToRad(b.eulerDeg[2]),
      );
    }
    mesh.castShadow = true;
    mesh.receiveShadow = true;
    world.add(mesh);
  }

  // Floating zone signs above each testing area
  const signPositions = {
    flat: [0, 4.8, 1.8],
    stands: [-10.0, GANTRY_STAND_ROW.y, 1.8],
    bumpy: [12.0, 4.8, 1.9],
    ramps: [-12.0, 4.2, 2.3],
    stairs: [0, 14.5, 2.0],
    obstacles: [0, -15.5, 2.1],
  };
  for (const z of PLAYGROUND_ZONES) {
    const sp = makeZoneSign(z.label, z.color);
    const p = signPositions[z.id] ?? [z.spawn[0], z.spawn[1], 2.0];
    sp.position.set(p[0], p[1], p[2]);
    world.add(sp);
  }
}

function attachAgentSkin(world, gltf, bodies) {
  const root = gltf.scene;
  root.rotation.x = Math.PI / 2;
  const byName = new Map();
  bodies.forEach((name, b) => { if (b > 0 && name) byName.set(THREE.PropertyBinding.sanitizeNodeName(name), b); });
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
  world.add(root);
  return { root, bones };
}

function disposeObjectTree(root) {
  if (!root) return;
  root.traverse((o) => {
    o.geometry?.dispose?.();
    if (Array.isArray(o.material)) o.material.forEach((m) => m?.dispose?.());
    else o.material?.dispose?.();
  });
}

function updateAgentStand(pg, agent, stand) {
  if (!stand) {
    if (agent.stand) {
      pg.world.remove(agent.stand);
      disposeObjectTree(agent.stand);
      agent.stand = null;
    }
    return;
  }
  const anchorRelZ = Math.max(0.45, stand.anchorZ - stand.groundZ);
  if (!agent.stand || Math.abs((agent.stand.userData.anchorRelZ ?? 0) - anchorRelZ) > 0.01) {
    if (agent.stand) {
      pg.world.remove(agent.stand);
      disposeObjectTree(agent.stand);
    }
    agent.stand = buildGantryStand(THREE, anchorRelZ);
    pg.world.add(agent.stand);
  }
  agent.stand.position.set(stand.x, stand.y, stand.groundZ);
  agent.stand.rotation.set(0, 0, stand.yaw || 0);
}

function updateAgentMat(pg, agent, mat) {
  if (!mat) {
    if (agent.mat) {
      pg.world.remove(agent.mat);
      disposeObjectTree(agent.mat);
      agent.mat = null;
    }
    return;
  }
  if (!agent.mat) {
    agent.mat = buildSupineMat(THREE);
    pg.world.add(agent.mat);
  }
  agent.mat.position.set(mat.x, mat.y, mat.groundZ);
  agent.mat.rotation.set(0, 0, mat.yaw || 0);
}

function removeAgentVisuals(pg, agent) {
  for (const obj of agent.objects.values()) {
    pg.world.remove(obj);
    disposeObjectTree(obj);
  }
  agent.objects.clear();
  if (agent.skin) {
    pg.world.remove(agent.skin.root);
    disposeObjectTree(agent.skin.root);
    agent.skin = null;
  }
  if (agent.stand) {
    pg.world.remove(agent.stand);
    disposeObjectTree(agent.stand);
    agent.stand = null;
  }
  if (agent.mat) {
    pg.world.remove(agent.mat);
    disposeObjectTree(agent.mat);
    agent.mat = null;
  }
  for (const obj of agent.propMeshes.values()) {
    pg.world.remove(obj);
    disposeObjectTree(obj);
  }
  agent.propMeshes.clear();
  if (agent.badge) {
    pg.world.remove(agent.badge);
    disposeObjectTree(agent.badge);
    agent.badge = null;
  }
}

function makeAgentLabel(text) {
  const c = document.createElement("canvas");
  c.width = 384; c.height = 64;
  const ctx = c.getContext("2d");
  ctx.fillStyle = "rgba(15, 23, 42, 0.78)";
  ctx.beginPath();
  ctx.roundRect(4, 4, 376, 56, 14);
  ctx.fill();
  ctx.fillStyle = "#f8fafc";
  ctx.font = "600 24px Inter, system-ui, sans-serif";
  ctx.textAlign = "center";
  ctx.textBaseline = "middle";
  ctx.fillText(text, 192, 33);
  const tex = new THREE.CanvasTexture(c);
  tex.colorSpace = THREE.SRGBColorSpace;
  const sp = new THREE.Sprite(new THREE.SpriteMaterial({ map: tex, transparent: true, depthTest: false }));
  sp.scale.set(1.7, 0.28, 1);
  return sp;
}

function applyAgentFrame(pg, agent, msg) {
  agent.rootPos.set(msg.rootPos[0], msg.rootPos[1], msg.rootPos[2]);
  agent.speed = msg.speed;
  agent.zone = msg.zone;
  agent.fell = msg.fellAtStep !== null;
  agent.time = msg.time;
  if (msg.posture) agent.posture = msg.posture;
  if (msg.stand !== undefined) updateAgentStand(pg, agent, msg.stand);
  if (msg.mat !== undefined) updateAgentMat(pg, agent, msg.mat);

  for (const [gid, obj] of agent.objects) {
    obj.matrix.copy(worldMatrix(tmpM, msg.xpos, msg.xmat, gid));
    obj.matrixWorldNeedsUpdate = true;
  }
  if (agent.skin && msg.bxpos) {
    for (const [b, bone] of agent.skin.bones) {
      bone.matrixWorld.multiplyMatrices(pg.world.matrixWorld, worldMatrix(tmpM, msg.bxpos, msg.bxmat, b));
    }
  }
  if (agent.badge) {
    agent.badge.position.set(agent.rootPos.x, agent.rootPos.y, Math.max(0.55, agent.rootPos.z + 0.95));
  }

  // Update dynamic physics props owned by this agent
  const seenProps = new Set();
  for (const pr of msg.props ?? []) {
    seenProps.add(pr.name);
    let mesh = agent.propMeshes.get(pr.name);
    if (!mesh) {
      const geo = pr.kind === "sphere"
        ? new THREE.SphereGeometry(pr.size[0], 20, 14)
        : new THREE.BoxGeometry(pr.size[0] * 2, pr.size[1] * 2, pr.size[2] * 2);
      const mat = new THREE.MeshStandardMaterial({
        color: new THREE.Color(pr.rgba[0], pr.rgba[1], pr.rgba[2]),
        roughness: 0.45,
        metalness: 0.12,
      });
      mesh = new THREE.Mesh(geo, mat);
      mesh.castShadow = true;
      mesh.receiveShadow = true;
      mesh.matrixAutoUpdate = false;
      pg.world.add(mesh);
      agent.propMeshes.set(pr.name, mesh);
    }
    const m = pr.mat;
    mesh.matrix.set(
      m[0], m[1], m[2], pr.pos[0],
      m[3], m[4], m[5], pr.pos[1],
      m[6], m[7], m[8], pr.pos[2],
      0, 0, 0, 1,
    );
    mesh.matrixWorldNeedsUpdate = true;
  }
  for (const [name, mesh] of agent.propMeshes) {
    if (!seenProps.has(name)) {
      pg.world.remove(mesh);
      disposeObjectTree(mesh);
      agent.propMeshes.delete(name);
    }
  }
}

export function createPlayground(canvas, dotNetRef) {
  const id = nextInstanceId++;
  const renderer = new THREE.WebGLRenderer({ canvas, antialias: true, powerPreference: "high-performance" });
  renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
  renderer.shadowMap.enabled = true;
  renderer.shadowMap.type = THREE.PCFSoftShadowMap;
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  renderer.toneMappingExposure = 1.08;

  const scene = new THREE.Scene();
  scene.background = new THREE.Color(0xc8dcf0);
  scene.fog = new THREE.Fog(0xc8dcf0, 38, 85);

  // Outdoor daylight lighting
  const hemi = new THREE.HemisphereLight(0xf0f7ff, 0x6b7280, 0.95);
  scene.add(hemi);
  const sun = new THREE.DirectionalLight(0xfffbeb, 1.55);
  sun.position.set(18, 28, 16);
  sun.castShadow = true;
  sun.shadow.mapSize.set(2048, 2048);
  sun.shadow.camera.near = 2;
  sun.shadow.camera.far = 75;
  sun.shadow.camera.left = -24;
  sun.shadow.camera.right = 24;
  sun.shadow.camera.top = 24;
  sun.shadow.camera.bottom = -24;
  sun.shadow.bias = -0.0005;
  // Shadow acne (owner, 2026-12-11: "lots of small holes" on the R1): a 48 m frustum on 2048 px is ~2.3 cm a texel, so
  // curved meshes shadow themselves in specks. Offsetting along the normal by about one texel clears it.
  sun.shadow.normalBias = 0.03;
  scene.add(sun);

  // World group rotated -90° on X so MuJoCo Z-up maps directly to Three Y-up
  const world = new THREE.Group();
  world.rotation.x = -Math.PI / 2;
  world.updateMatrixWorld(true);
  scene.add(world);
  buildPlaygroundLandscape(world);

  // Studio PBR + procedural HDR IBL reflections (Item 1)
  applyStudioLighting(renderer, scene, { outdoor: true });

  // Water puddle/ripple shader zone (Item 3), GPU particles (Item 4), contact heatmap (Item 8),
  // deformable soft-mat <flexcomp> (Item 9), instanced perimeter bollards (Item 7), force vectors (Item 10)
  const waterPuddle = createWaterPuddle({ x: 5.2, y: -3.8, radius: 2.6 });
  world.add(waterPuddle.mesh);
  const particles = createParticleSystem(260);
  world.add(particles.points);
  const heatmap = createContactHeatmap({ halfExtent: 16.0, size: 128 });
  world.add(heatmap.mesh);
  const softMat = createSoftMat({ x: -5.5, y: -3.8, width: 4.2, depth: 3.2, segs: 22 });
  world.add(softMat.mesh);
  const perimeter = createInstancedPerimeter({ radius: 17.5, count: 24 });
  world.add(perimeter.mesh);
  const forces = createForceVisualizer(16);
  world.add(forces.group);
  const audio = new UniteAudioEngine();

  // Selection ring under the currently selected agent
  const selectRing = new THREE.Mesh(
    new THREE.RingGeometry(0.48, 0.62, 36),
    new THREE.MeshBasicMaterial({ color: 0x2563eb, side: THREE.DoubleSide }),
  );
  selectRing.visible = false;
  world.add(selectRing);

  // Shove arrow indicator (briefly flashes on click-to-shove)
  const shoveArrow = new THREE.ArrowHelper(new THREE.Vector3(1, 0, 0), new THREE.Vector3(), 1.2, 0xef4444, 0.3, 0.22);
  shoveArrow.visible = false;
  scene.add(shoveArrow);

  const camera = new THREE.PerspectiveCamera(48, 16 / 10, 0.1, 140);
  camera.position.set(18.5, 16.5, 22.5);

  const controls = new OrbitControls(camera, canvas);
  controls.enableDamping = true;
  controls.dampingFactor = 0.08;
  controls.maxPolarAngle = Math.PI * 0.485;
  controls.minDistance = 0.25; // close enough for Zoom in to fill the view with a small creature
  controls.maxDistance = 56;
  controls.target.set(0, 0.4, 0);
  controls.update();

  const pg = {
    id, canvas, dotNetRef, renderer, scene, world, camera, controls,
    selectRing, shoveArrow, shoveHideAt: 0,
    agents: new Map(), // agentId -> { workerEntry, objects, skin, propMeshes, badge, rootPos, ... }
    workerPool: [], // [{ worker, agentIds: Set }]
    skinBufferCache: new Map(), // skinUrl -> Promise<ArrayBuffer>
    followOffset: new THREE.Vector3(), // Follow aims at rootPos + this (scene space); Zoom in sets it to the body's centre
    selectedAgentId: null,
    pendingZoomAgentId: null,
    cameraMode: "overview", // "overview" | "follow" | "free"
    clickMode: "select", // "select" | "shove"
    playing: true,
    contextLost: false,
    wasPlayingBeforeLoss: false,
    env: { gravityScale: 1.0, friction: 1.0, windMps: 0.0, noiseScale: 0.0, motorScale: 1.0 },
    waterPuddle, particles, heatmap, softMat, perimeter, forces, audio,
    shaderMode: "pbr",
    lastFrameMs: performance.now(),
    prevAgentPos: new Map(),
    sparklineSamples: [],
    loader: new GLTFLoader(),
    raycaster: new THREE.Raycaster(),
    pointer: new THREE.Vector2(),
    lastTelemetryPush: 0,
    rafId: 0,
    disposed: false,
  };

  const resize = () => {
    if (pg.disposed) return;
    const w = Math.max(1, Math.round(canvas.clientWidth || canvas.parentElement?.clientWidth || 800));
    const h = Math.max(1, Math.round(canvas.clientHeight || canvas.parentElement?.clientHeight || 560));
    renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
    renderer.setSize(w, h, false);
    camera.aspect = w / h;
    camera.updateProjectionMatrix();
  };
  const ro = new ResizeObserver(resize);
  ro.observe(canvas.parentElement ?? canvas);
  pg.ro = ro;
  resize();

  // Click-to-select / click-to-shove raycasting
  let downX = 0, downY = 0;
  const onPointerDown = (e) => { downX = e.clientX; downY = e.clientY; };
  const onPointerUp = (e) => {
    if (Math.hypot(e.clientX - downX, e.clientY - downY) > 6) return;
    const rect = canvas.getBoundingClientRect();
    pg.pointer.x = ((e.clientX - rect.left) / rect.width) * 2 - 1;
    pg.pointer.y = -((e.clientY - rect.top) / rect.height) * 2 + 1;
    pg.raycaster.setFromCamera(pg.pointer, camera);

    // Find closest agent hit (check clickable meshes OR distance to agent root ray)
    let hitAgentId = null;
    let bestDist = 1.35;
    for (const [aid, ag] of pg.agents) {
      tmpPos.copy(ag.rootPos).applyQuaternion(world.quaternion);
      const d = pg.raycaster.ray.distanceToPoint(tmpPos);
      if (d < bestDist) {
        bestDist = d;
        hitAgentId = aid;
      }
    }
    if (!hitAgentId) return;
    if (pg.selectedAgentId !== hitAgentId) pg.followOffset.set(0, 0, 0);
    pg.selectedAgentId = hitAgentId;
    if (pg.clickMode === "shove") {
      const ag = pg.agents.get(hitAgentId);
      if (ag && ag.posture !== "gantry" && ag.posture !== "supine") {
        // Push away from camera horizontally in MuJoCo XY plane
        camera.getWorldDirection(tmpV);
        const vx = tmpV.x, vy = -tmpV.z;
        const len = Math.hypot(vx, vy) || 1;
        ag.workerEntry.worker.postMessage({ type: "push", agentId: hitAgentId, vx: (vx / len) * 1.15, vy: (vy / len) * 1.15 });
        tmpPos.copy(ag.rootPos).applyQuaternion(world.quaternion);
        shoveArrow.position.copy(tmpPos).add(new THREE.Vector3(0, 0.35, 0));
        shoveArrow.setDirection(new THREE.Vector3(vx / len, 0, -vy / len).normalize());
        shoveArrow.visible = true;
        pg.shoveHideAt = performance.now() + 700;
      }
    } else {
      pg.cameraMode = "follow";
    }
    pushTelemetry(pg, true);
  };
  const onContextLost = (e) => {
    e.preventDefault();
    pg.contextLost = true;
    pg.wasPlayingBeforeLoss = pg.playing;
    if (pg.rafId) {
      cancelAnimationFrame(pg.rafId);
      pg.rafId = 0;
    }
    for (const entry of pg.workerPool) {
      try { entry.worker.postMessage({ type: "pause" }); } catch { /* ignore */ }
    }
    pg.dotNetRef?.invokeMethodAsync("OnWebGlContextLost", "3D WebGL context was lost. Waiting for the browser to restore it…").catch(() => {});
  };
  const onContextRestored = () => {
    if (pg.disposed) return;
    pg.contextLost = false;
    resize();
    if (pg.wasPlayingBeforeLoss && pg.playing) {
      for (const entry of pg.workerPool) {
        try { entry.worker.postMessage({ type: "play" }); } catch { /* ignore */ }
      }
    }
    pg.dotNetRef?.invokeMethodAsync("OnWebGlContextRestored").catch(() => {});
    if (!pg.rafId) pg.rafId = requestAnimationFrame(animate);
  };
  canvas.addEventListener("pointerdown", onPointerDown);
  canvas.addEventListener("pointerup", onPointerUp);
  canvas.addEventListener("webglcontextlost", onContextLost);
  canvas.addEventListener("webglcontextrestored", onContextRestored);
  pg.cleanupEvents = () => {
    canvas.removeEventListener("pointerdown", onPointerDown);
    canvas.removeEventListener("pointerup", onPointerUp);
    canvas.removeEventListener("webglcontextlost", onContextLost);
    canvas.removeEventListener("webglcontextrestored", onContextRestored);
  };

  const animate = (now) => {
    if (pg.disposed || pg.contextLost) {
      pg.rafId = 0;
      return;
    }
    pg.rafId = requestAnimationFrame(animate);

    if (shoveArrow.visible && now > pg.shoveHideAt) {
      shoveArrow.visible = false;
    }

    const sel = pg.selectedAgentId ? pg.agents.get(pg.selectedAgentId) : null;
    if (sel) {
      selectRing.visible = true;
      selectRing.position.set(sel.rootPos.x, sel.rootPos.y, Math.max(0.02, sel.rootPos.z - sel.homeZ + 0.02));
      if (pg.cameraMode === "follow") {
        // Follow carries the camera along with the creature, so the view keeps its distance (and a zoomed-in
        // creature keeps filling the screen) instead of only turning to watch it walk away.
        tmpPos.copy(sel.rootPos).applyQuaternion(world.quaternion).add(pg.followOffset);
        tmpV.copy(controls.target);
        controls.target.lerp(tmpPos, 0.12);
        camera.position.add(tmpV.subVectors(controls.target, tmpV));
      }
    } else {
      selectRing.visible = false;
    }

    const dt = Math.min(0.05, Math.max(0.001, (now - (pg.lastFrameMs || now)) * 0.001));
    pg.lastFrameMs = now;
    const tSec = now * 0.001;
    const agentSnapshots = [];
    for (const [aid, ag] of pg.agents) {
      if (!ag.ready) continue;
      const prev = pg.prevAgentPos.get(aid);
      const vx = prev ? (ag.rootPos.x - prev.x) / dt : 0;
      const vy = prev ? (ag.rootPos.y - prev.y) / dt : 0;
      pg.prevAgentPos.set(aid, { x: ag.rootPos.x, y: ag.rootPos.y });
      agentSnapshots.push({
        agentId: aid, x: ag.rootPos.x, y: ag.rootPos.y, z: ag.rootPos.z,
        vx, vy, speed: ag.speed || 0, fell: !!ag.fell,
      });
      if (ag.speed > 0.25 && Math.random() < Math.min(0.28, ag.speed * 0.14)) {
        const hitWater = pg.waterPuddle.inject(ag.rootPos.x, ag.rootPos.y, 0.35 + ag.speed * 0.45, tSec);
        if (hitWater) {
          pg.particles.emit(ag.rootPos.x, ag.rootPos.y, 0.06, 3, { color: [0.76, 0.92, 1.0], speed: 0.9, lift: 1.1, pSize: 0.22 });
          pg.audio.playFootstep(aid, { surface: "water", speed: ag.speed, x: ag.rootPos.x, y: ag.rootPos.y, z: 0.05 });
        } else {
          pg.particles.emit(ag.rootPos.x, ag.rootPos.y, 0.04, 1, { color: [0.80, 0.76, 0.70], speed: 0.45, lift: 0.45, pSize: 0.26 });
          const surf = ag.zone?.toLowerCase().includes("bumpy") ? "rocky"
            : ag.zone?.toLowerCase().includes("stair") ? "stairs" : "concrete";
          pg.audio.playFootstep(aid, { surface: surf, speed: ag.speed, x: ag.rootPos.x, y: ag.rootPos.y, z: 0.05 });
        }
        pg.heatmap.stamp(ag.rootPos.x, ag.rootPos.y, Math.min(1.0, ag.speed * 0.65));
      }
      if (ag.fell && !ag._vocalFell) {
        ag._vocalFell = true;
        pg.particles.emit(ag.rootPos.x, ag.rootPos.y, 0.12, 8, { color: [0.92, 0.65, 0.42], speed: 1.2, lift: 0.9, pSize: 0.38 });
        pg.audio.playVocal(aid, { kind: ag.creatureId, fell: true, speed: ag.speed, x: ag.rootPos.x, y: ag.rootPos.y });
      } else if (!ag.fell) {
        ag._vocalFell = false;
        if (Math.random() < 0.0025) {
          pg.audio.playVocal(aid, { kind: ag.creatureId, fell: false, speed: ag.speed, x: ag.rootPos.x, y: ag.rootPos.y });
        }
        if (ag.speed > 1.1 && Math.random() < 0.05) {
          pg.audio.playServoBlip(ag.speed, { x: ag.rootPos.x, y: ag.rootPos.y });
        }
      }
    }
    pg.waterPuddle.update(tSec);
    pg.particles.update(dt);
    pg.heatmap.update();
    pg.softMat.update(dt, agentSnapshots);
    pg.forces.update(agentSnapshots);
    pg.audio.setListener(camera.position.x, -camera.position.z, camera.position.y);

    controls.update();
    renderer.render(scene, camera);

    if (pg.playing && now - pg.lastTelemetryPush > 350) {
      pushTelemetry(pg, false);
    }
  };
  pg.rafId = requestAnimationFrame(animate);

  instances.set(id, pg);
  return id;
}

function pushTelemetry(pg, force) {
  const now = performance.now();
  if (!force && now - pg.lastTelemetryPush < 300) return;
  pg.lastTelemetryPush = now;
  if (!pg.dotNetRef || pg.disposed) return;
  const rows = [];
  for (const [aid, ag] of pg.agents) {
    rows.push({
      agentId: aid,
      brainName: ag.brainName,
      creatureId: ag.creatureId,
      skill: ag.skill,
      posture: ag.posture ?? "standing",
      zone: ag.zone ?? "Flat Plaza",
      speed: Math.round((ag.speed ?? 0) * 100) / 100,
      fell: !!ag.fell,
      ready: !!ag.ready,
      error: ag.error ?? null,
    });
  }
  pg.dotNetRef.invokeMethodAsync("OnPlaygroundTelemetry", pg.selectedAgentId, pg.cameraMode, rows).catch(() => {});
}

function fetchSkinBuffer(pg, skinUrl) {
  let pending = pg.skinBufferCache.get(skinUrl);
  if (!pending) {
    pending = fetch(skinUrl, { credentials: "same-origin" })
      .then((r) => {
        if (!r.ok) throw new Error(`${skinUrl}: HTTP ${r.status}`);
        return r.arrayBuffer();
      })
      .catch((err) => {
        pg.skinBufferCache.delete(skinUrl);
        throw err;
      });
    pg.skinBufferCache.set(skinUrl, pending);
  }
  return pending;
}

function handleWorkerMessage(pg, entry, msg) {
  if (pg.disposed) return;
  const ag = pg.agents.get(msg.agentId);
  if (!ag || ag.workerEntry !== entry) return;
  if (msg.type === "ready") {
    ag.ready = true;
    ag.homeZ = msg.homeZ || 0.5;
    ag.posture = msg.posture ?? "standing";
    updateAgentStand(pg, ag, msg.stand ?? null);
    updateAgentMat(pg, ag, msg.mat ?? null);
    for (const d of msg.geoms) {
      const geo = geometryFor(d);
      if (!geo) continue;
      const mat = new THREE.MeshStandardMaterial({
        color: new THREE.Color(d.color[0], d.color[1], d.color[2]),
        roughness: 0.52,
        metalness: 0.14,
        transparent: d.color[3] < 0.99,
        opacity: d.color[3],
      });
      const mesh = new THREE.Mesh(geo, mat);
      mesh.castShadow = true;
      mesh.receiveShadow = true;
      mesh.matrixAutoUpdate = false;
      pg.world.add(mesh);
      ag.objects.set(d.id, mesh);
    }
    ag.badge = makeAgentLabel(`${msg.brainName}`);
    pg.world.add(ag.badge);
    if (pg.shaderMode !== "pbr") {
      for (const obj of ag.objects.values()) setMeshShaderMode(obj, pg.shaderMode);
    }
    if (msg.skinUrl) {
      fetchSkinBuffer(pg, msg.skinUrl)
        .then((buf) => {
          if (pg.disposed || pg.agents.get(msg.agentId) !== ag) return;
          pg.loader.parse(buf, "", (gltf) => {
            if (pg.disposed || pg.agents.get(msg.agentId) !== ag) return;
            const sk = attachAgentSkin(pg.world, gltf, msg.bodies);
            if (sk) {
              ag.skin = sk;
              if (pg.shaderMode !== "pbr") setMeshShaderMode(sk.root, pg.shaderMode);
              for (const obj of ag.objects.values()) obj.visible = false;
            }
          }, () => { /* keep physics geoms if skin fails */ });
        })
        .catch(() => { /* keep physics geoms if skin fails */ });
    }
    if (pg.selectedAgentId === msg.agentId && pg.cameraMode === "follow") {
      pg.pendingZoomAgentId = msg.agentId;
    }
    pushTelemetry(pg, true);
  } else if (msg.type === "frame") {
    applyAgentFrame(pg, ag, msg);
    if (pg.pendingZoomAgentId === msg.agentId && ag.ready) {
      pg.pendingZoomAgentId = null;
      zoomToSelected(pg.id);
    }
  } else if (msg.type === "error") {
    ag.error = msg.text;
    pushTelemetry(pg, true);
  }
}

function acquireWorkerEntry(pg) {
  if (pg.workerPool.length < MAX_WORKERS) {
    const worker = new Worker(WORKER_URL, { type: "module" });
    const entry = { worker, agentIds: new Set() };
    worker.onmessage = (e) => handleWorkerMessage(pg, entry, e.data);
    worker.onerror = (err) => {
      if (pg.disposed) return;
      const text = String(err?.message ?? "Worker failed");
      for (const aid of entry.agentIds) {
        const ag = pg.agents.get(aid);
        if (ag && ag.workerEntry === entry) ag.error = text;
      }
      pushTelemetry(pg, true);
    };
    pg.workerPool.push(entry);
    return entry;
  }
  let best = pg.workerPool[0];
  for (const entry of pg.workerPool) {
    if (entry.agentIds.size < best.agentIds.size) best = entry;
  }
  return best;
}

export function spawnAgent(instanceId, agentId, model, brain, spawnPos, spawnYaw) {
  const pg = instances.get(instanceId);
  if (!pg || pg.disposed) return;
  despawnAgent(instanceId, agentId);

  const workerEntry = acquireWorkerEntry(pg);
  workerEntry.agentIds.add(agentId);
  const ag = {
    agentId,
    creatureId: model.id,
    brainName: brain.name,
    skill: brain.skill,
    workerEntry,
    objects: new Map(),
    propMeshes: new Map(),
    skin: null,
    stand: null,
    mat: null,
    badge: null,
    posture: "standing",
    rootPos: new THREE.Vector3(...(spawnPos ?? [0, 0, 0.5])),
    homeZ: 0.5,
    zone: "Flat Plaza",
    speed: 0,
    fell: false,
    ready: false,
    error: null,
  };
  pg.agents.set(agentId, ag);
  if (!pg.selectedAgentId) pg.selectedAgentId = agentId;

  workerEntry.worker.postMessage({
    type: "init",
    agentId,
    model,
    brain,
    spawnPos: spawnPos ?? [0, 0, 0.02],
    spawnYaw: spawnYaw ?? 0,
    env: pg.env,
    autoPlay: pg.playing,
  });
  pushTelemetry(pg, true);
}

export function despawnAgent(instanceId, agentId) {
  const pg = instances.get(instanceId);
  if (!pg) return;
  const ag = pg.agents.get(agentId);
  if (!ag) return;
  ag.workerEntry.agentIds.delete(agentId);
  try { ag.workerEntry.worker.postMessage({ type: "despawn", agentId }); } catch { /* ignore */ }
  removeAgentVisuals(pg, ag);
  pg.agents.delete(agentId);
  if (pg.selectedAgentId === agentId) {
    pg.selectedAgentId = pg.agents.keys().next().value ?? null;
  }
  // If all agents are gone, terminate workers immediately to return 100% of WASM linear memory to the browser!
  if (pg.agents.size === 0) {
    terminateAllWorkers(pg);
  }
  pushTelemetry(pg, true);
}

function terminateAllWorkers(pg) {
  for (const entry of pg.workerPool) {
    try { entry.worker.postMessage({ type: "dispose" }); } catch { /* ignore */ }
    try { entry.worker.terminate(); } catch { /* ignore */ }
  }
  pg.workerPool.length = 0;
}

/** Clear every creature and recycle all worker WASM heaps cleanly (used by Clear park & Compare 2 brains). */
export function clearPark(instanceId) {
  const pg = instances.get(instanceId);
  if (!pg) return;
  for (const ag of pg.agents.values()) {
    removeAgentVisuals(pg, ag);
  }
  pg.agents.clear();
  pg.prevAgentPos.clear();
  pg.selectedAgentId = null;
  pg.pendingZoomAgentId = null;
  terminateAllWorkers(pg);
  pushTelemetry(pg, true);
}

export function selectAgent(instanceId, agentId, follow = true) {
  const pg = instances.get(instanceId);
  if (!pg || !pg.agents.has(agentId)) return;
  pg.selectedAgentId = agentId;
  pg.followOffset.set(0, 0, 0);
  if (follow) {
    pg.cameraMode = "follow";
    const ag = pg.agents.get(agentId);
    if (ag?.ready) {
      pg.pendingZoomAgentId = null;
      zoomToSelected(instanceId);
      return;
    }
    pg.pendingZoomAgentId = agentId;
  } else {
    pg.pendingZoomAgentId = null;
  }
  pushTelemetry(pg, true);
}

/** The selected creature's bounding box in scene space, from its physics geoms (posed every frame, even under a skin). */
function selectedBox(pg, ag) {
  const box = new THREE.Box3();
  pg.world.updateMatrixWorld(true);
  for (const obj of ag.objects.values()) box.expandByObject(obj);
  if (ag.stand) box.expandByObject(ag.stand);
  if (ag.mat) box.expandByObject(ag.mat);
  if (box.isEmpty()) {
    const c = ag.rootPos.clone().applyQuaternion(pg.world.quaternion);
    box.setFromCenterAndSize(c, new THREE.Vector3(0.6, 0.6, 0.6));
  }
  return box;
}

/**
 * Zoom in: moves the camera, along its current viewing direction, to the distance at which the selected creature's
 * bounding box just fills the viewport (the tighter of width and height, with a small margin), then follows it.
 */
export function zoomToSelected(instanceId) {
  const pg = instances.get(instanceId);
  if (!pg || !pg.selectedAgentId) return false;
  const ag = pg.agents.get(pg.selectedAgentId);
  if (!ag) return false;
  const { camera, controls } = pg;

  const box = selectedBox(pg, ag);
  const center = box.getCenter(new THREE.Vector3());

  // Keep the angle the owner is looking from; fall back to a raised three-quarter view when it is degenerate.
  const back = new THREE.Vector3().subVectors(camera.position, controls.target);
  if (back.lengthSq() < 1e-6) back.set(1, 0.8, 1);
  back.normalize();
  const forward = back.clone().negate();
  const right = new THREE.Vector3().crossVectors(forward, camera.up);
  if (right.lengthSq() < 1e-6) right.set(1, 0, 0);
  right.normalize();
  const up = new THREE.Vector3().crossVectors(right, forward).normalize();

  // Every corner must lie inside the frustum: dist >= depth + |x| / tan(halfFovX) and dist >= depth + |y| / tan(halfFovY).
  const tanY = Math.tan(THREE.MathUtils.degToRad(camera.fov) / 2);
  const tanX = tanY * camera.aspect;
  const margin = 1.08;
  const corner = new THREE.Vector3();
  let dist = 0;
  for (let i = 0; i < 8; i++) {
    corner.set(i & 1 ? box.max.x : box.min.x, i & 2 ? box.max.y : box.min.y, i & 4 ? box.max.z : box.min.z).sub(center);
    const x = Math.abs(corner.dot(right)) * margin;
    const y = Math.abs(corner.dot(up)) * margin;
    const depth = corner.dot(back);
    dist = Math.max(dist, depth + x / tanX, depth + y / tanY);
  }
  dist = Math.max(dist, controls.minDistance, camera.near * 4);

  const root = ag.rootPos.clone().applyQuaternion(pg.world.quaternion);
  pg.followOffset.subVectors(center, root);
  controls.target.copy(center);
  camera.position.copy(center).addScaledVector(back, dist);
  controls.update();
  pg.cameraMode = "follow";
  pushTelemetry(pg, true);
  return true;
}

export function setCameraMode(instanceId, mode) {
  const pg = instances.get(instanceId);
  if (!pg) return;
  pg.cameraMode = mode;
  pg.followOffset.set(0, 0, 0);
  if (mode === "overview") {
    pg.camera.position.set(18.5, 16.5, 22.5);
    pg.controls.target.set(0, 0.4, 0);
    pg.controls.update();
  }
  pushTelemetry(pg, true);
}

export function setPlaying(instanceId, play) {
  const pg = instances.get(instanceId);
  if (!pg) return;
  pg.playing = !!play;
  for (const entry of pg.workerPool) {
    entry.worker.postMessage({ type: pg.playing ? "play" : "pause" });
  }
}

export function resetAll(instanceId) {
  const pg = instances.get(instanceId);
  if (!pg) return;
  for (const entry of pg.workerPool) {
    entry.worker.postMessage({ type: "reset" });
  }
  pushTelemetry(pg, true);
}

export function resetAgent(instanceId, agentId) {
  const pg = instances.get(instanceId);
  if (!pg || !agentId) return;
  const ag = pg.agents.get(agentId);
  if (!ag) return;
  ag.workerEntry.worker.postMessage({ type: "reset", agentId });
  pushTelemetry(pg, true);
}

const SLOPED_ZONES = new Set(["bumpy", "ramps", "stairs"]);

export function teleportSelected(instanceId, zoneId) {
  const pg = instances.get(instanceId);
  if (!pg || !pg.selectedAgentId) return;
  const ag = pg.agents.get(pg.selectedAgentId);
  const z = PLAYGROUND_ZONES.find((item) => item.id === zoneId);
  if (!ag || !z) return;
  if ((ag.posture === "gantry" || ag.posture === "supine") && SLOPED_ZONES.has(zoneId)) return;
  ag.workerEntry.worker.postMessage({ type: "teleport", agentId: ag.agentId, pos: z.spawn, yaw: z.yaw });
  pg.cameraMode = "follow";
  pg.followOffset.set(0, 0, 0);
  tmpPos.set(z.spawn[0], z.spawn[1], z.spawn[2] + 0.6).applyQuaternion(pg.world.quaternion);
  pg.controls.target.copy(tmpPos);
  pg.camera.position.set(tmpPos.x + 4.5, tmpPos.y + 3.6, tmpPos.z + 4.5);
  pg.controls.update();
  pushTelemetry(pg, true);
}

export function dropPropOnSelected(instanceId, kind) {
  const pg = instances.get(instanceId);
  if (!pg || !pg.selectedAgentId) return;
  const ag = pg.agents.get(pg.selectedAgentId);
  if (!ag) return;
  ag.workerEntry.worker.postMessage({ type: "dropProp", agentId: ag.agentId, kind });
}

export function shoveSelected(instanceId) {
  const pg = instances.get(instanceId);
  if (!pg || !pg.selectedAgentId) return;
  const ag = pg.agents.get(pg.selectedAgentId);
  if (!ag || ag.posture === "gantry" || ag.posture === "supine") return;
  const vx = 1.1, vy = 0.35;
  ag.workerEntry.worker.postMessage({ type: "push", agentId: ag.agentId, vx, vy });
  tmpPos.copy(ag.rootPos).applyQuaternion(pg.world.quaternion);
  pg.shoveArrow.position.copy(tmpPos).add(new THREE.Vector3(0, 0.35, 0));
  pg.shoveArrow.setDirection(new THREE.Vector3(vx, 0, -vy).normalize());
  pg.shoveArrow.visible = true;
  pg.shoveHideAt = performance.now() + 700;
}

export function shoveAll(instanceId) {
  const pg = instances.get(instanceId);
  if (!pg) return;
  const vx = 1.1, vy = 0.35;
  for (const entry of pg.workerPool) {
    entry.worker.postMessage({ type: "push", vx, vy });
  }
}

export function setEnvironment(instanceId, env) {
  const pg = instances.get(instanceId);
  if (!pg) return;
  pg.env = { ...pg.env, ...(env ?? {}) };
  for (const entry of pg.workerPool) {
    entry.worker.postMessage({ type: "env", env: pg.env });
  }
}

export function setAgentCommand(instanceId, agentId, vx, vy, wz, clear = false) {
  const pg = instances.get(instanceId);
  if (!pg || !agentId) return;
  const ag = pg.agents.get(agentId);
  if (!ag) return;
  ag.workerEntry.worker.postMessage({ type: "command", agentId, vx, vy, wz, clear });
}

export function disposePlayground(instanceId) {
  const pg = instances.get(instanceId);
  if (!pg) return;
  pg.disposed = true;
  cancelAnimationFrame(pg.rafId);
  pg.ro?.disconnect();
  pg.cleanupEvents?.();
  for (const aid of Array.from(pg.agents.keys())) {
    despawnAgent(instanceId, aid);
  }
  for (const entry of pg.workerPool) {
    try { entry.worker.postMessage({ type: "dispose" }); } catch { /* ignore */ }
    try { entry.worker.terminate(); } catch { /* ignore */ }
  }
  pg.workerPool.length = 0;
  pg.skinBufferCache.clear();
  pg.waterPuddle?.dispose?.();
  pg.particles?.dispose?.();
  pg.heatmap?.dispose?.();
  pg.softMat?.dispose?.();
  pg.perimeter?.dispose?.();
  pg.forces?.dispose?.();
  pg.audio?.dispose?.();
  pg.controls?.dispose();
  pg.renderer?.dispose();
  instances.delete(instanceId);
}

/** Item 2: Toggle PBR / Glass (refraction) / X-Ray (Fresnel) shader mode on every spawned agent. */
export function setShaderMode(instanceId, mode = "pbr") {
  const pg = instances.get(instanceId);
  if (!pg) return;
  pg.shaderMode = mode;
  for (const ag of pg.agents.values()) {
    for (const obj of ag.objects.values()) setMeshShaderMode(obj, mode);
    if (ag.skin?.root) setMeshShaderMode(ag.skin.root, mode);
  }
}

/** Items 12–14: Toggle procedural/spatial Web Audio cues (muted by default). */
export async function setAudioEnabled(instanceId, enabled) {
  const pg = instances.get(instanceId);
  if (!pg) return false;
  return pg.audio.setEnabled(Boolean(enabled));
}

/** Item 8: Toggle ground contact/foot-pressure heatmap. */
export function setShowHeatmap(instanceId, visible) {
  instances.get(instanceId)?.heatmap?.setVisible(Boolean(visible));
}

/** Item 10: Toggle 3D force/velocity arrows & load rings. */
export function setShowForces(instanceId, visible) {
  instances.get(instanceId)?.forces?.setVisible(Boolean(visible));
}

/** Item 7: Report browser WebGPU capability & active shader mode. */
export function getCapabilities(instanceId) {
  const pg = instances.get(instanceId);
  return {
    webGpu: hasWebGpuSupport(),
    shaderMode: pg?.shaderMode ?? "pbr",
    audioEnabled: pg?.audio?.enabled ?? false,
  };
}

/** Item 20: Live PCG heightfield arena swap driven by GET /api/global/playground/pcg. */
export function applyPcgArena(instanceId, payload) {
  const pg = instances.get(instanceId);
  if (!pg || !payload?.heights || !payload?.n) return false;
  const old = pg.world.userData.hfMesh;
  if (old) {
    pg.world.remove(old);
    old.geometry?.dispose?.();
    old.material?.dispose?.();
  }
  const n = payload.n;
  const half = payload.halfSizeM || 5.5;
  const topM = Math.max(0.02, payload.topM || 0.08);
  const geo = new THREE.PlaneGeometry(half * 2, half * 2, n - 1, n - 1);
  const posAttr = geo.attributes.position;
  const colors = new Float32Array(n * n * 3);
  const rgba = payload.rgba || [0.45, 0.42, 0.38, 1];
  const colLow = new THREE.Color(rgba[0] * 0.65, rgba[1] * 0.65, rgba[2] * 0.65);
  const colHigh = new THREE.Color(Math.min(1, rgba[0] * 1.25), Math.min(1, rgba[1] * 1.25), Math.min(1, rgba[2] * 1.25));
  const tmpC = new THREE.Color();
  for (let row = 0; row < n; row++) {
    const iy = (n - 1) - row;
    for (let ix = 0; ix < n; ix++) {
      const idx = row * n + ix;
      const h = payload.heights[iy * n + ix] ?? 0;
      posAttr.setZ(idx, h * topM * 2.2);
      tmpC.copy(colLow).lerp(colHigh, h);
      colors[idx * 3] = tmpC.r;
      colors[idx * 3 + 1] = tmpC.g;
      colors[idx * 3 + 2] = tmpC.b;
    }
  }
  geo.setAttribute("color", new THREE.BufferAttribute(colors, 3));
  geo.computeVertexNormals();
  const mesh = new THREE.Mesh(
    geo,
    new THREE.MeshStandardMaterial({ vertexColors: true, roughness: 0.88, metalness: 0.04 }),
  );
  mesh.position.set(BUMPY_HFIELD.centerX, BUMPY_HFIELD.centerY, 0.004);
  mesh.receiveShadow = true;
  mesh.castShadow = true;
  mesh.userData.isPcgHeightfield = true;
  pg.world.userData.hfMesh = mesh;
  pg.world.add(mesh);
  return true;
}

/** Item 17: One-shot browser Web Speech API voice command capture (graceful fallback when unsupported). */
export function listenVoiceCommand() {
  const Rec = window.SpeechRecognition || window.webkitSpeechRecognition;
  if (!Rec) {
    return Promise.resolve({ ok: false, transcript: "", error: "Speech recognition is not supported in this browser (try Edge or Chrome)." });
  }
  return new Promise((resolve) => {
    const rec = new Rec();
    rec.lang = "en-US";
    rec.interimResults = false;
    rec.maxAlternatives = 1;
    let done = false;
    const finish = (res) => { if (!done) { done = true; resolve(res); } };
    rec.onresult = (e) => finish({ ok: true, transcript: e.results?.[0]?.[0]?.transcript ?? "", error: "" });
    rec.onerror = (e) => finish({ ok: false, transcript: "", error: `Voice error: ${e.error ?? "unknown"}` });
    rec.onend = () => finish({ ok: false, transcript: "", error: "No speech heard." });
    try { rec.start(); } catch (err) { finish({ ok: false, transcript: "", error: String(err?.message ?? err) }); }
  });
}
