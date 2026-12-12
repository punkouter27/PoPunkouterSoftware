// Shared 3D gantry test stand (MuJoCo Z-up coordinates: +X forward, +Y left, +Z up).
// Used by both The Playground (unite-playground.js) and the single-robot UNITE live viewer (unite-live.js)
// so every stand-only (gantry posture) R1 behavior is visibly mounted on the same stand.

export function buildGantryStand(THREE, anchorRelZ) {
  const h = Math.max(0.45, Number(anchorRelZ) || 0.91);
  const g = new THREE.Group();
  g.userData.anchorRelZ = h;

  const steel = new THREE.MeshStandardMaterial({ color: 0x334155, roughness: 0.45, metalness: 0.65 });
  const clampMat = new THREE.MeshStandardMaterial({ color: 0x94a3b8, roughness: 0.32, metalness: 0.78 });
  const accentMat = new THREE.MeshStandardMaterial({ color: 0xf59e0b, roughness: 0.42, metalness: 0.25 });
  const footMat = new THREE.MeshStandardMaterial({ color: 0x1e293b, roughness: 0.85, metalness: 0.1 });

  const addBox = (sx, sy, sz, x, y, z, mat) => {
    const m = new THREE.Mesh(new THREE.BoxGeometry(sx, sy, sz), mat);
    m.position.set(x, y, z);
    m.castShadow = true;
    m.receiveShadow = true;
    g.add(m);
    return m;
  };

  // Wide H-frame base rails leaving an open bay directly below swinging feet
  const mastX = -0.52;
  addBox(0.88, 0.06, 0.045, -0.18, 0.40, 0.032, steel);
  addBox(0.88, 0.06, 0.045, -0.18, -0.40, 0.032, steel);
  addBox(0.08, 0.86, 0.05, mastX, 0, 0.035, steel);

  // Corner rubber leveling pads
  for (const [fx, fy] of [[-0.58, 0.40], [-0.58, -0.40], [0.22, 0.40], [0.22, -0.40]]) {
    const pad = new THREE.Mesh(new THREE.CylinderGeometry(0.045, 0.05, 0.018, 16), footMat);
    pad.rotation.x = Math.PI / 2;
    pad.position.set(fx, fy, 0.009);
    pad.receiveShadow = true;
    g.add(pad);
  }

  // Rear vertical steel column + amber cap
  const mastH = h + 0.07;
  addBox(0.075, 0.075, mastH, mastX, 0, mastH * 0.5 + 0.01, steel);
  addBox(0.084, 0.084, 0.022, mastX, 0, mastH + 0.021, accentMat);

  // Lower rear-column side gussets onto the cross-beam
  for (const sy of [-0.14, 0.14]) {
    const brace = new THREE.Mesh(new THREE.BoxGeometry(0.04, 0.04, 0.28), steel);
    brace.position.set(mastX, sy, 0.14);
    brace.rotation.x = sy > 0 ? 0.62 : -0.62;
    brace.castShadow = true;
    g.add(brace);
  }

  // Horizontal pelvis support boom extending from rear mast to behind pelvis
  const boomEndX = -0.075;
  const boomLen = boomEndX - mastX;
  addBox(boomLen, 0.058, 0.058, (mastX + boomEndX) * 0.5, 0, h, steel);

  // Diagonal under-brace from mast to boom
  const strutDx = 0.26;
  const strutDz = Math.min(0.28, h * 0.35);
  const strutLen = Math.hypot(strutDx, strutDz);
  const strut = new THREE.Mesh(new THREE.BoxGeometry(strutLen, 0.04, 0.04), steel);
  strut.position.set(mastX + strutDx * 0.5, 0, h - strutDz * 0.5);
  strut.rotation.y = -Math.atan2(strutDz, strutDx);
  strut.castShadow = true;
  g.add(strut);

  // Safety amber collar + machined pelvis mounting clamp
  addBox(0.042, 0.072, 0.072, -0.145, 0, h, accentMat);
  addBox(0.068, 0.145, 0.092, -0.065, 0, h, clampMat);

  return g;
}

/**
 * Cushioned floor exercise mat for supine-posture R1 behaviors (MuJoCo Z-up: head at -X, feet at +X,
 * pelvis at origin). Visual-only; sits flush on ground Z with generous margin around head, feet and arms.
 */
export function buildSupineMat(THREE) {
  const g = new THREE.Group();

  const trimMat = new THREE.MeshStandardMaterial({ color: 0x1e293b, roughness: 0.92, metalness: 0.04 });
  const foamMat = new THREE.MeshStandardMaterial({ color: 0x0f766e, roughness: 0.88, metalness: 0.02 });
  const stripeMat = new THREE.MeshStandardMaterial({ color: 0x5eead4, roughness: 0.8, metalness: 0.05 });

  // Outer stitched charcoal border (1.94 m x 1.09 m x 1.0 cm), centered at x=+0.10 m (head -0.60..feet +0.80)
  const border = new THREE.Mesh(new THREE.BoxGeometry(1.94, 1.09, 0.010), trimMat);
  border.position.set(0.10, 0, 0.005);
  border.receiveShadow = true;
  g.add(border);

  // Inner cushioned teal foam surface (1.84 m x 0.99 m x 1.4 cm)
  const pad = new THREE.Mesh(new THREE.BoxGeometry(1.84, 0.99, 0.014), foamMat);
  pad.position.set(0.10, 0, 0.007);
  pad.receiveShadow = true;
  g.add(pad);

  // Subtle alignment stripe near the head end (-X)
  const stripe = new THREE.Mesh(new THREE.BoxGeometry(0.045, 0.92, 0.002), stripeMat);
  stripe.position.set(-0.68, 0, 0.0145);
  stripe.receiveShadow = true;
  g.add(stripe);

  return g;
}
