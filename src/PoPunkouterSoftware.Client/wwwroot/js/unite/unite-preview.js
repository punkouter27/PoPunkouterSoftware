// Interactive 3D preview for non-skinned programmatic UNITE models (Step 1 · Add a model).
// Renders the exact compiled MuJoCo primitive geoms (box, capsule, cylinder, sphere, ellipsoid)
// in MuJoCo's Z-up frame using the bundled Three.js + OrbitControls — zero external network requests.

import * as THREE from "../../lib/unite/three/three.module.min.js";
import { OrbitControls } from "../../lib/unite/three/OrbitControls.js";

const viewers = new Map();
let nextViewerId = 1;

function geometryFor(g) {
  const [a = 0.05, b = 0.05, c = 0.05] = g.size || [];
  switch ((g.type || "").toLowerCase()) {
    case "sphere":
      return new THREE.SphereGeometry(a, 24, 16);
    case "ellipsoid": {
      const s = new THREE.SphereGeometry(1, 24, 16);
      s.scale(a, b, c);
      return s;
    }
    case "capsule": {
      const s = new THREE.CapsuleGeometry(a, 2 * b, 10, 20);
      s.rotateX(Math.PI / 2);
      return s;
    }
    case "cylinder": {
      const s = new THREE.CylinderGeometry(a, a, 2 * b, 24);
      s.rotateX(Math.PI / 2);
      return s;
    }
    case "box":
      return new THREE.BoxGeometry(2 * a, 2 * b, 2 * c);
    default:
      return null;
  }
}

function disposeGroup(group) {
  while (group.children.length > 0) {
    const child = group.children[group.children.length - 1];
    group.remove(child);
    child.traverse((o) => {
      o.geometry?.dispose?.();
      if (Array.isArray(o.material)) {
        for (const m of o.material) m?.dispose?.();
      } else {
        o.material?.dispose?.();
      }
    });
  }
}

function frameCamera(v, bounds) {
  const lo = bounds?.min ?? [-0.25, -0.25, 0];
  const hi = bounds?.max ?? [0.25, 0.25, 0.5];
  const cx = (lo[0] + hi[0]) * 0.5;
  const cy = (lo[1] + hi[1]) * 0.5;
  const cz = (lo[2] + hi[2]) * 0.5;
  const dx = Math.max(0.08, hi[0] - lo[0]);
  const dy = Math.max(0.08, hi[1] - lo[1]);
  const dz = Math.max(0.08, hi[2] - lo[2]);
  const radius = Math.max(0.18, Math.hypot(dx, dy, dz) * 0.55);
  const fovRad = (v.camera.fov * Math.PI) / 180;
  const dist = Math.max(0.55, (radius / Math.sin(fovRad * 0.5)) * 1.15);

  v.controls.target.set(cx, cy, cz);
  // +X is forward in UNITE: place camera at a 3/4 front-right elevated vantage.
  v.camera.position.set(cx + dist * 0.78, cy - dist * 0.76, cz + dist * 0.54);
  v.camera.near = Math.max(0.01, dist * 0.01);
  v.camera.far = Math.max(30, dist * 25);
  v.camera.updateProjectionMatrix();
  v.controls.update();

  // Scale floor grid gently around the model size so tiny worms and tall cabinets both read well.
  const span = Math.max(1.2, Math.ceil(Math.max(dx, dy) * 3.5));
  if (v.grid) {
    v.scene.remove(v.grid);
    v.grid.geometry?.dispose?.();
    v.grid.material?.dispose?.();
  }
  const divisions = Math.min(40, Math.max(10, Math.round(span * 5)));
  const grid = new THREE.GridHelper(span, divisions, 0x64748b, 0x334155);
  grid.rotation.x = Math.PI / 2;
  grid.position.set(cx, cy, 0.0005);
  v.scene.add(grid);
  v.grid = grid;

  // Move key light shadow frustum to fit the model cleanly.
  const s = Math.max(1.0, radius * 2.5);
  v.keyLight.position.set(cx + s * 1.4, cy - s * 1.2, cz + s * 2.2);
  v.keyLight.target.position.set(cx, cy, cz);
  v.keyLight.target.updateMatrixWorld();
  const sc = v.keyLight.shadow.camera;
  sc.left = -s;
  sc.right = s;
  sc.top = s;
  sc.bottom = -s;
  sc.near = 0.05;
  sc.far = s * 8;
  sc.updateProjectionMatrix();
}

function populate(v, data) {
  disposeGroup(v.modelGroup);
  const geoms = Array.isArray(data?.geoms) ? data.geoms : [];
  for (const g of geoms) {
    const geo = geometryFor(g);
    if (!geo) continue;
    const [r = 0.7, gr = 0.72, b = 0.76, a = 1] = g.rgba || [];
    const mat = new THREE.MeshStandardMaterial({
      color: new THREE.Color(r, gr, b),
      roughness: 0.48,
      metalness: 0.14,
      transparent: a < 0.99,
      opacity: a,
      wireframe: v.wireframe,
    });
    const mesh = new THREE.Mesh(geo, mat);
    mesh.castShadow = true;
    mesh.receiveShadow = true;
    const p = g.pos || [0, 0, 0];
    const m = g.mat || [1, 0, 0, 0, 1, 0, 0, 0, 1];
    mesh.matrixAutoUpdate = false;
    mesh.matrix.set(
      m[0], m[1], m[2], p[0],
      m[3], m[4], m[5], p[1],
      m[6], m[7], m[8], p[2],
      0, 0, 0, 1,
    );
    mesh.matrixWorldNeedsUpdate = true;
    v.modelGroup.add(mesh);
  }
  frameCamera(v, data?.bounds);
}

export function mount(canvas, data) {
  if (!canvas) return 0;
  const id = nextViewerId++;

  const renderer = new THREE.WebGLRenderer({ canvas, antialias: true, alpha: false, powerPreference: "high-performance" });
  renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
  renderer.shadowMap.enabled = true;
  renderer.shadowMap.type = THREE.PCFSoftShadowMap;
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  renderer.toneMappingExposure = 1.08;

  const scene = new THREE.Scene();
  scene.background = new THREE.Color(0x111622);

  const camera = new THREE.PerspectiveCamera(42, 4 / 3, 0.02, 50);
  camera.up.set(0, 0, 1);

  const controls = new OrbitControls(camera, canvas);
  controls.enableDamping = true;
  controls.dampingFactor = 0.08;
  controls.autoRotate = true;
  controls.autoRotateSpeed = 1.4;
  controls.maxPolarAngle = Math.PI * 0.495;

  // Studio 3-point lighting
  const hemi = new THREE.HemisphereLight(0xe2e8f0, 0x1e293b, 0.85);
  hemi.position.set(0, 0, 4);
  scene.add(hemi);

  const keyLight = new THREE.DirectionalLight(0xffffff, 1.35);
  keyLight.castShadow = true;
  keyLight.shadow.mapSize.set(1024, 1024);
  keyLight.shadow.bias = -0.0005;
  keyLight.shadow.normalBias = 0.01; // no self-shadow specks (shadow acne) on curved meshes
  scene.add(keyLight);
  scene.add(keyLight.target);

  const rimLight = new THREE.DirectionalLight(0x93c5fd, 0.45);
  rimLight.position.set(-2.5, 2.5, 1.8);
  scene.add(rimLight);

  // Matte shadow-catching ground plane at z = 0
  const floorGeo = new THREE.PlaneGeometry(40, 40);
  const floorMat = new THREE.MeshStandardMaterial({ color: 0x171d2c, roughness: 0.92, metalness: 0.0 });
  const floor = new THREE.Mesh(floorGeo, floorMat);
  floor.receiveShadow = true;
  scene.add(floor);

  const modelGroup = new THREE.Group();
  scene.add(modelGroup);

  const v = {
    id,
    canvas,
    renderer,
    scene,
    camera,
    controls,
    keyLight,
    floor,
    grid: null,
    modelGroup,
    wireframe: false,
    raf: 0,
    disposed: false,
    contextLost: false,
    observer: null,
    cleanupEvents: null,
    lostBanner: null,
  };

  function resize() {
    if (v.disposed) return;
    const rect = canvas.getBoundingClientRect();
    const w = Math.max(240, Math.round(rect.width));
    const h = Math.max(180, Math.round(rect.height));
    renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
    renderer.setSize(w, h, false);
    camera.aspect = w / h;
    camera.updateProjectionMatrix();
  }

  function showLostBanner(visible) {
    const parent = canvas.parentElement;
    if (!parent) return;
    if (visible) {
      if (!v.lostBanner) {
        const el = document.createElement("div");
        el.setAttribute("role", "alert");
        el.textContent = "3D preview WebGL context was lost. Waiting for the browser to restore it…";
        el.style.cssText = "position:absolute;inset:0;display:flex;align-items:center;justify-content:center;padding:12px;text-align:center;background:rgba(15,23,42,0.85);color:#f8fafc;font-size:0.85rem;";
        if (getComputedStyle(parent).position === "static") parent.style.position = "relative";
        parent.appendChild(el);
        v.lostBanner = el;
      }
    } else if (v.lostBanner) {
      v.lostBanner.remove();
      v.lostBanner = null;
    }
  }

  function tick() {
    if (v.disposed || v.contextLost) {
      v.raf = 0;
      return;
    }
    v.raf = requestAnimationFrame(tick);
    controls.update();
    renderer.render(scene, camera);
  }

  const onContextLost = (e) => {
    e.preventDefault();
    v.contextLost = true;
    if (v.raf) {
      cancelAnimationFrame(v.raf);
      v.raf = 0;
    }
    showLostBanner(true);
  };
  const onContextRestored = () => {
    if (v.disposed) return;
    v.contextLost = false;
    showLostBanner(false);
    resize();
    if (!v.raf) tick();
  };
  canvas.addEventListener("webglcontextlost", onContextLost);
  canvas.addEventListener("webglcontextrestored", onContextRestored);
  v.cleanupEvents = () => {
    canvas.removeEventListener("webglcontextlost", onContextLost);
    canvas.removeEventListener("webglcontextrestored", onContextRestored);
    showLostBanner(false);
  };

  resize();
  if (typeof ResizeObserver !== "undefined") {
    v.observer = new ResizeObserver(resize);
    v.observer.observe(canvas);
  }

  populate(v, data);
  tick();

  viewers.set(id, v);
  return id;
}

export function update(id, data) {
  const v = viewers.get(id);
  if (!v || v.disposed) return;
  populate(v, data);
}

export function setSpin(id, enabled) {
  const v = viewers.get(id);
  if (!v || v.disposed) return;
  v.controls.autoRotate = Boolean(enabled);
}

export function setWireframe(id, enabled) {
  const v = viewers.get(id);
  if (!v || v.disposed) return;
  v.wireframe = Boolean(enabled);
  v.modelGroup.traverse((o) => {
    if (o.isMesh && o.material) o.material.wireframe = v.wireframe;
  });
}

export function dispose(id) {
  const v = viewers.get(id);
  if (!v) return;
  v.disposed = true;
  viewers.delete(id);
  if (v.raf) cancelAnimationFrame(v.raf);
  v.cleanupEvents?.();
  v.observer?.disconnect?.();
  v.controls?.dispose?.();
  disposeGroup(v.modelGroup);
  if (v.grid) {
    v.grid.geometry?.dispose?.();
    v.grid.material?.dispose?.();
  }
  v.floor.geometry?.dispose?.();
  v.floor.material?.dispose?.();
  v.renderer?.dispose?.();
}
