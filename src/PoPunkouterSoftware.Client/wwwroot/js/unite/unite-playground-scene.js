// Three.js scene, landscape, geometry, skinning, stand/mat, label, and PCG heightfield helpers
// for THE PLAYGROUND (imported by unite-playground.js).

import * as THREE from "../../lib/unite/three/three.module.min.js";
import {
  BUMPY_HFIELD, GANTRY_STAND_ROW, PLAYGROUND_BOXES, PLAYGROUND_ZONES, sampleBumpyNorm,
} from "./unite-playground-terrain.js";
import { buildGantryStand, buildSupineMat } from "./unite-gantry-stand.js";

const GEOM = { PLANE: 0, SPHERE: 2, CAPSULE: 3, ELLIPSOID: 4, CYLINDER: 5, BOX: 6, MESH: 7 };
const tmpM = new THREE.Matrix4();

export function worldMatrix(out, pos, mat, idx) {
  const p = idx * 3, m = idx * 9;
  return out.set(
    mat[m], mat[m + 1], mat[m + 2], pos[p],
    mat[m + 3], mat[m + 4], mat[m + 5], pos[p + 1],
    mat[m + 6], mat[m + 7], mat[m + 8], pos[p + 2],
    0, 0, 0, 1,
  );
}

export function geometryFor(d) {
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
  // Studio dark-slate checkerboard (matches 3D Inspector for crisp figure-ground contrast on white/silver robots)
  ctx.fillStyle = "#242c3c";
  ctx.fillRect(0, 0, size, size);
  ctx.fillStyle = "#2d374b";
  const step = size / 4;
  for (let y = 0; y < 4; y++) {
    for (let x = 0; x < 4; x++) {
      if ((x + y) % 2 === 0) ctx.fillRect(x * step, y * step, step, step);
    }
  }
  ctx.strokeStyle = "rgba(148, 163, 184, 0.16)";
  ctx.lineWidth = 2;
  ctx.strokeRect(1, 1, size - 2, size - 2);
  const tex = new THREE.CanvasTexture(c);
  tex.wrapS = THREE.RepeatWrapping;
  tex.wrapT = THREE.RepeatWrapping;
  tex.repeat.set(22, 22);
  tex.anisotropy = 4;
  tex.colorSpace = THREE.SRGBColorSpace;
  return tex;
}

let sharedCrateTex = null;
let sharedBallTex = null;

function getCrateTexture() {
  if (sharedCrateTex) return sharedCrateTex;
  const c = document.createElement("canvas");
  c.width = 256; c.height = 256;
  const ctx = c.getContext("2d");
  ctx.fillStyle = "#b4692c";
  ctx.fillRect(0, 0, 256, 256);
  ctx.strokeStyle = "#6c3912";
  ctx.lineWidth = 14;
  ctx.strokeRect(7, 7, 242, 242);
  ctx.lineWidth = 10;
  ctx.beginPath();
  ctx.moveTo(14, 14); ctx.lineTo(242, 242);
  ctx.moveTo(242, 14); ctx.lineTo(14, 242);
  ctx.stroke();
  ctx.strokeStyle = "rgba(68, 32, 8, 0.45)";
  ctx.lineWidth = 4;
  for (let y = 48; y < 220; y += 40) {
    ctx.beginPath(); ctx.moveTo(16, y); ctx.lineTo(240, y); ctx.stroke();
  }
  sharedCrateTex = new THREE.CanvasTexture(c);
  sharedCrateTex.colorSpace = THREE.SRGBColorSpace;
  return sharedCrateTex;
}

function getBallTexture() {
  if (sharedBallTex) return sharedBallTex;
  const c = document.createElement("canvas");
  c.width = 256; c.height = 128;
  const ctx = c.getContext("2d");
  ctx.fillStyle = "#f97316";
  ctx.fillRect(0, 0, 256, 128);
  ctx.fillStyle = "#f8fafc";
  ctx.fillRect(0, 52, 256, 24);
  ctx.fillStyle = "#0f172a";
  ctx.fillRect(0, 48, 256, 4);
  ctx.fillRect(0, 76, 256, 4);
  sharedBallTex = new THREE.CanvasTexture(c);
  sharedBallTex.colorSpace = THREE.SRGBColorSpace;
  return sharedBallTex;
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

export function buildPlaygroundLandscape(world) {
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

export function attachAgentSkin(world, gltf, bodies) {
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

function disposeMaterialSafe(m) {
  if (!m || m.userData?._sharedVfx) return;
  if (m.map && m.map !== sharedCrateTex && m.map !== sharedBallTex) m.map.dispose?.();
  m.dispose?.();
}

export function disposeObjectTree(root) {
  if (!root) return;
  root.traverse((o) => {
    o.geometry?.dispose?.();
    if (Array.isArray(o.material)) o.material.forEach(disposeMaterialSafe);
    else disposeMaterialSafe(o.material);
    if (o.userData?._origMat && o.userData._origMat !== o.material) {
      if (Array.isArray(o.userData._origMat)) o.userData._origMat.forEach(disposeMaterialSafe);
      else disposeMaterialSafe(o.userData._origMat);
    }
  });
}

export function updateAgentStand(pg, agent, stand) {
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

export function updateAgentMat(pg, agent, mat) {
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

export function removeAgentVisuals(pg, agent) {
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

export function makeAgentLabel(text) {
  const c = document.createElement("canvas");
  c.width = 448; c.height = 72;
  const ctx = c.getContext("2d");
  ctx.fillStyle = "rgba(15, 23, 42, 0.88)";
  ctx.beginPath();
  ctx.roundRect(4, 4, 440, 64, 16);
  ctx.fill();
  ctx.strokeStyle = "rgba(96, 165, 250, 0.65)";
  ctx.lineWidth = 3;
  ctx.stroke();
  ctx.fillStyle = "#f8fafc";
  ctx.font = "700 26px Inter, system-ui, sans-serif";
  ctx.textAlign = "center";
  ctx.textBaseline = "middle";
  ctx.fillText(text, 224, 37);
  const tex = new THREE.CanvasTexture(c);
  tex.colorSpace = THREE.SRGBColorSpace;
  const sp = new THREE.Sprite(new THREE.SpriteMaterial({ map: tex, transparent: true, depthTest: false }));
  sp.scale.set(2.05, 0.34, 1);
  return sp;
}

export function applyAgentFrame(pg, agent, msg) {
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
      const isSphere = pr.kind === "sphere";
      const geo = isSphere
        ? new THREE.SphereGeometry(pr.size[0], 24, 16)
        : new THREE.BoxGeometry(pr.size[0] * 2, pr.size[1] * 2, pr.size[2] * 2);
      const mat = new THREE.MeshStandardMaterial({
        map: isSphere ? getBallTexture() : getCrateTexture(),
        color: isSphere ? new THREE.Color(pr.rgba[0], pr.rgba[1], pr.rgba[2]).lerp(new THREE.Color(0xffffff), 0.35) : new THREE.Color(0xffffff),
        roughness: isSphere ? 0.38 : 0.68,
        metalness: isSphere ? 0.08 : 0.04,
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
