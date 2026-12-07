// UNITE real-time rendering FX, lighting rigs (MegaLights-style clustered lights), procedural IBL + contact AO
// (Lumen Lite equivalent), ghost comparison overlay (PRD D5), and biomechanical GRF/CoM/ZMP gizmos.
// Pure ES module over the vendored three.js 0.180.0 build; same-origin CSP compliant.

import * as THREE from "../../lib/unite/three/three.module.min.js";
import { createHologramGhostMaterial } from "./unite-shaders.js";

/** Arena visual & lighting presets matching PCG arenas and UE5 Lumen/MegaLights profiles. */
export const ARENA_PRESETS = Object.freeze({
  lab: {
    label: "Lab (Nominal)",
    bg: 0x1b1e24,
    fogNear: 14,
    fogFar: 46,
    hemiSky: 0xdfe8ff,
    hemiGround: 0x3a3020,
    hemiIntensity: 0.95,
    sunColor: 0xffffff,
    sunIntensity: 1.55,
    sunPos: [3.2, -2.2, 6.2],
    lights: [
      { pos: [-3.5, 3.0, 4.2], color: 0xcfe0ff, intensity: 14, distance: 16 },
      { pos: [3.5, 3.0, 4.2], color: 0xffe4c4, intensity: 12, distance: 16 },
    ],
    floorA: "#3a404a",
    floorB: "#565e6b",
    floorRoughness: 0.9,
  },
  court: {
    label: "Court (PoBasketballUnreal)",
    bg: 0x181c26,
    fogNear: 18,
    fogFar: 55,
    hemiSky: 0xfff1dc,
    hemiGround: 0x5c3e22,
    hemiIntensity: 0.9,
    sunColor: 0xfff5e6,
    sunIntensity: 1.35,
    sunPos: [2.0, -4.0, 7.5],
    // MegaLights-inspired multi-fixture arena floodlight cluster
    lights: [
      { pos: [-5, -4, 6.5], color: 0xfff2dc, intensity: 28, distance: 22 },
      { pos: [5, -4, 6.5], color: 0xfff2dc, intensity: 28, distance: 22 },
      { pos: [-5, 4, 6.5], color: 0xdbe9ff, intensity: 24, distance: 22 },
      { pos: [5, 4, 6.5], color: 0xdbe9ff, intensity: 24, distance: 22 },
    ],
    floorA: "#8a5a32",
    floorB: "#9b693c",
    floorRoughness: 0.42,
  },
  track: {
    label: "Track (PoRaceUnreal)",
    bg: 0x141a24,
    fogNear: 16,
    fogFar: 52,
    hemiSky: 0xc2d8ff,
    hemiGround: 0x3d2222,
    hemiIntensity: 0.85,
    sunColor: 0xffe6cc,
    sunIntensity: 1.7,
    sunPos: [-4.5, -3.0, 5.5],
    lights: [
      { pos: [-4, 0, 3.5], color: 0xff7043, intensity: 18, distance: 15 },
      { pos: [4, 0, 3.5], color: 0x4fc3f7, intensity: 18, distance: 15 },
      { pos: [0, 5, 4.0], color: 0xffffff, intensity: 20, distance: 18 },
    ],
    floorA: "#6e2f2b",
    floorB: "#7d3833",
    floorRoughness: 0.82,
  },
  stairs: {
    label: "Stairs & Curbs (PCG)",
    bg: 0x1a1d22,
    fogNear: 14,
    fogFar: 44,
    hemiSky: 0xd8e4f5,
    hemiGround: 0x34383e,
    hemiIntensity: 1.0,
    sunColor: 0xf7faff,
    sunIntensity: 1.6,
    sunPos: [4.0, -2.5, 6.5],
    lights: [
      { pos: [0, -3.5, 3.8], color: 0x90caf9, intensity: 16, distance: 16 },
      { pos: [0, 3.5, 3.8], color: 0xffcc80, intensity: 16, distance: 16 },
    ],
    floorA: "#3c414a",
    floorB: "#484f59",
    floorRoughness: 0.88,
  },
  soft_mat: {
    label: "Soft Gym Mat (Compliant)",
    bg: 0x171d24,
    fogNear: 15,
    fogFar: 46,
    hemiSky: 0xe3f2fd,
    hemiGround: 0x1e3547,
    hemiIntensity: 1.0,
    sunColor: 0xffffff,
    sunIntensity: 1.45,
    sunPos: [2.8, -2.5, 6.0],
    lights: [
      { pos: [-3.5, -2.5, 4.5], color: 0x80deea, intensity: 18, distance: 16 },
      { pos: [3.5, 2.5, 4.5], color: 0xe1f5fe, intensity: 16, distance: 16 },
    ],
    floorA: "#1e4b6b",
    floorB: "#255b80",
    floorRoughness: 0.78,
  },
  night_glare: {
    label: "Night / Glare Stress",
    bg: 0x090b10,
    fogNear: 8,
    fogFar: 28,
    hemiSky: 0x263452,
    hemiGround: 0x111319,
    hemiIntensity: 0.42,
    sunColor: 0x88b4ff,
    sunIntensity: 0.8,
    sunPos: [-3.0, 2.5, 4.0],
    lights: [
      { pos: [-2.8, -2.8, 2.4], color: 0x42a5f5, intensity: 30, distance: 14 },
      { pos: [2.8, -2.8, 2.4], color: 0xffa726, intensity: 30, distance: 14 },
      { pos: [0.0, 3.2, 2.8], color: 0xab47bc, intensity: 22, distance: 14 },
    ],
    floorA: "#151820",
    floorB: "#1e222e",
    floorRoughness: 0.25,
  },
});

/** Build a procedural studio PMREM environment map (Lumen Lite indirect bounce equivalent). */
export function buildProceduralIbl(renderer) {
  const pmrem = new THREE.PMREMGenerator(renderer);
  const envScene = new THREE.Scene();
  envScene.background = new THREE.Color(0x222834);

  const panelGeo = new THREE.PlaneGeometry(8, 8);
  const panels = [
    { pos: [0, 0, 6], rot: [Math.PI, 0, 0], color: 0xffffff, intensity: 2.2 },
    { pos: [6, 0, 2], rot: [0, -Math.PI / 2, 0], color: 0xcbe0ff, intensity: 1.4 },
    { pos: [-6, 0, 2], rot: [0, Math.PI / 2, 0], color: 0xffe4c4, intensity: 1.2 },
    { pos: [0, 0, -4], rot: [0, 0, 0], color: 0x3b352d, intensity: 0.7 },
  ];
  const mats = [];
  for (const spec of panels) {
    const mat = new THREE.MeshBasicMaterial({ color: new THREE.Color(spec.color).multiplyScalar(spec.intensity) });
    mats.push(mat);
    const mesh = new THREE.Mesh(panelGeo, mat);
    mesh.position.set(...spec.pos);
    mesh.rotation.set(...spec.rot);
    envScene.add(mesh);
  }
  const rt = pmrem.fromScene(envScene, 0.04);
  for (const m of mats) m.dispose();
  panelGeo.dispose();
  pmrem.dispose();
  return rt;
}

/** Generate a soft radial contact-shadow / AO decal texture for grounded foot contacts. */
function makeContactAoTexture() {
  const c = document.createElement("canvas");
  c.width = c.height = 64;
  const g = c.getContext("2d");
  const grad = g.createRadialGradient(32, 32, 3, 32, 32, 30);
  grad.addColorStop(0, "rgba(0,0,0,0.58)");
  grad.addColorStop(0.55, "rgba(0,0,0,0.22)");
  grad.addColorStop(1, "rgba(0,0,0,0)");
  g.fillStyle = grad;
  g.fillRect(0, 0, 64, 64);
  return new THREE.CanvasTexture(c);
}

/** Clustered arena lighting controller + renderer capabilities report. */
export class ArenaLightingRig {
  constructor(scene, renderer, hemi, sun) {
    this.scene = scene;
    this.renderer = renderer;
    this.hemi = hemi;
    this.sun = sun;
    this.clusterGroup = new THREE.Group();
    this.scene.add(this.clusterGroup);
    this.clusterLights = [];
    this.presetId = "lab";
    this.ibl = buildProceduralIbl(renderer);
    this.scene.environment = this.ibl.texture;
    this.scene.environmentIntensity = 0.65;
    this.webGpuSupported = typeof navigator !== "undefined" && !!navigator.gpu;
    this.applyPreset("lab", new THREE.Vector3());
  }

  applyPreset(presetId, followPos) {
    const preset = ARENA_PRESETS[presetId] ?? ARENA_PRESETS.lab;
    this.presetId = presetId in ARENA_PRESETS ? presetId : "lab";
    this.scene.background = new THREE.Color(preset.bg);
    this.scene.fog = new THREE.Fog(preset.bg, preset.fogNear, preset.fogFar);
    this.hemi.color.setHex(preset.hemiSky);
    this.hemi.groundColor.setHex(preset.hemiGround);
    this.hemi.intensity = preset.hemiIntensity;
    this.sun.color.setHex(preset.sunColor);
    this.sun.intensity = preset.sunIntensity;

    for (const item of this.clusterLights) {
      this.clusterGroup.remove(item.light);
      item.light.dispose?.();
    }
    this.clusterLights = [];
    for (const spec of preset.lights) {
      const light = new THREE.PointLight(spec.color, spec.intensity, spec.distance, 1.8);
      light.position.set(followPos.x + spec.pos[0], followPos.y + spec.pos[1], spec.pos[2]);
      this.clusterGroup.add(light);
      this.clusterLights.push({ light, basePos: spec.pos });
    }
    this.updateFollow(followPos);
    return preset;
  }

  updateFollow(followPos) {
    const preset = ARENA_PRESETS[this.presetId] ?? ARENA_PRESETS.lab;
    this.sun.position.set(followPos.x + preset.sunPos[0], followPos.y + preset.sunPos[1], preset.sunPos[2]);
    this.sun.target.position.set(followPos.x, followPos.y, 0);
    for (const item of this.clusterLights) {
      item.light.position.set(followPos.x + item.basePos[0], followPos.y + item.basePos[1], item.basePos[2]);
    }
  }

  dispose() {
    for (const item of this.clusterLights) {
      this.clusterGroup.remove(item.light);
      item.light.dispose?.();
    }
    this.clusterLights = [];
    this.scene.environment = null;
    this.ibl?.dispose();
    this.scene.remove(this.clusterGroup);
  }
}

/**
 * Biomechanical 3D diagnostics overlay:
 * - Grounded foot contact AO decals (Lumen-style contact grounding)
 * - Ground Reaction Force (GRF) vectors
 * - Center of Mass (CoM) + Zero-Moment Point (ZMP) floor projection markers
 * - Interactive drag-push arrow & virtual overhead safety sling line
 * - Emissive torque-saturation heat tint on skin meshes
 */
export class BiomechanicsOverlay {
  constructor(world) {
    this.world = world;
    this.group = new THREE.Group();
    this.group.visible = false;
    world.add(this.group);

    this.aoGroup = new THREE.Group();
    world.add(this.aoGroup);
    this.aoTex = makeContactAoTexture();
    this.aoMat = new THREE.MeshBasicMaterial({
      map: this.aoTex,
      transparent: true,
      depthWrite: false,
      polygonOffset: true,
      polygonOffsetFactor: -2,
    });
    this.aoGeo = new THREE.PlaneGeometry(0.42, 0.42);
    this.aoDecals = Array.from({ length: 8 }, () => {
      const m = new THREE.Mesh(this.aoGeo, this.aoMat);
      m.visible = false;
      this.aoGroup.add(m);
      return m;
    });

    // CoM sphere + vertical plumb line + floor ring
    this.comMesh = new THREE.Mesh(
      new THREE.SphereGeometry(0.055, 16, 12),
      new THREE.MeshBasicMaterial({ color: 0x38bdf8 }),
    );
    this.comRing = new THREE.Mesh(
      new THREE.RingGeometry(0.06, 0.095, 24),
      new THREE.MeshBasicMaterial({ color: 0x38bdf8, side: THREE.DoubleSide }),
    );
    this.zmpRing = new THREE.Mesh(
      new THREE.RingGeometry(0.04, 0.075, 24),
      new THREE.MeshBasicMaterial({ color: 0x4ade80, side: THREE.DoubleSide }),
    );
    this.plumbLine = new THREE.Line(
      new THREE.BufferGeometry().setFromPoints([new THREE.Vector3(), new THREE.Vector3(0, 0, 1)]),
      new THREE.LineBasicMaterial({ color: 0x38bdf8, transparent: true, opacity: 0.75 }),
    );
    this.group.add(this.comMesh, this.comRing, this.zmpRing, this.plumbLine);

    // Pool of GRF arrows (up to 12 contact points)
    this.grfArrows = Array.from({ length: 12 }, () => {
      const a = new THREE.ArrowHelper(new THREE.Vector3(0, 0, 1), new THREE.Vector3(), 0.3, 0xf97316, 0.1, 0.055);
      a.visible = false;
      this.group.add(a);
      return a;
    });

    // Overhead safety sling visual cord (always attached to world, visible only when sling is on)
    this.slingLine = new THREE.Line(
      new THREE.BufferGeometry().setFromPoints([new THREE.Vector3(0, 0, 1), new THREE.Vector3(0, 0, 2.4)]),
      new THREE.LineBasicMaterial({ color: 0xfacc15 }),
    );
    this.slingLine.visible = false;
    world.add(this.slingLine);

    // Interactive drag-push preview arrow
    this.dragArrow = new THREE.ArrowHelper(new THREE.Vector3(1, 0, 0), new THREE.Vector3(), 0.5, 0xf43f5e, 0.14, 0.08);
    this.dragArrow.visible = false;
    world.add(this.dragArrow);

    this.enabled = false;
    this.slingEnabled = false;
    this._emissiveDirty = false;
    this._tmpDir = new THREE.Vector3();
  }

  setVisible(on) {
    this.enabled = !!on;
    this.group.visible = this.enabled;
  }

  setSlingVisible(on) {
    this.slingEnabled = !!on;
    this.slingLine.visible = this.slingEnabled;
  }

  setDragVector(origin, dir, length) {
    if (!origin || !dir || length < 0.05) {
      this.dragArrow.visible = false;
      return;
    }
    this.dragArrow.position.copy(origin);
    this.dragArrow.setDirection(dir);
    this.dragArrow.setLength(Math.min(2.2, length), 0.14, 0.08);
    this.dragArrow.visible = true;
  }

  update(telemetry, skin, rootPos) {
    // Contact AO decals always run for crisp Lumen-Lite grounding even when HUD gizmos are hidden
    const contacts = telemetry?.contacts ?? [];
    for (let i = 0; i < this.aoDecals.length; i++) {
      const dec = this.aoDecals[i];
      if (i < contacts.length) {
        const c = contacts[i];
        dec.position.set(c.px, c.py, c.pz + 0.004);
        const s = Math.min(1.5, Math.max(0.55, 0.55 + c.fn / 400));
        dec.scale.set(s, s, 1);
        dec.visible = true;
      } else {
        dec.visible = false;
      }
    }

    // Overhead sling cord
    if (this.slingEnabled && rootPos) {
      const pos = this.slingLine.geometry.attributes.position;
      pos.setXYZ(0, rootPos.x, rootPos.y, rootPos.z);
      pos.setXYZ(1, rootPos.x, rootPos.y, Math.max(rootPos.z + 1.1, 2.2));
      pos.needsUpdate = true;
    }

    // Smooth indigo -> amber -> crimson torque stress ramp on skin.glb when GRF/CoM is on
    if (skin?.root && (this.enabled || this._emissiveDirty)) {
      const peakTorque = telemetry?.peakTorqueRatio ?? 0;
      const r = this.enabled && peakTorque > 0.55 ? Math.min(1, (peakTorque - 0.55) / 0.45) : 0;
      skin.root.traverse((o) => {
        if (o.isMesh && o.material && "emissive" in o.material) {
          if (!o.userData._origEmissive) o.userData._origEmissive = o.material.emissive.clone();
          if (r <= 0.01) {
            o.material.emissive.copy(o.userData._origEmissive);
          } else if (r < 0.5) {
            const t = r * 2;
            o.material.emissive.setRGB(0.18 + t * 0.25, 0.14 + t * 0.12, 0.28 * (1 - t));
          } else {
            const t = (r - 0.5) * 2;
            o.material.emissive.setRGB(0.43 + t * 0.18, 0.26 * (1 - t), 0.02);
          }
        }
      });
      this._emissiveDirty = r > 0.01;
    }

    if (!this.enabled || !telemetry) return;

    if (telemetry.com) {
      const [cx, cy, cz] = telemetry.com;
      this.comMesh.position.set(cx, cy, cz);
      this.comRing.position.set(cx, cy, 0.008);
      const pAttr = this.plumbLine.geometry.attributes.position;
      pAttr.setXYZ(0, cx, cy, 0.008);
      pAttr.setXYZ(1, cx, cy, cz);
      pAttr.needsUpdate = true;
    }

    if (telemetry.zmp) {
      this.zmpRing.position.set(telemetry.zmp[0], telemetry.zmp[1], 0.01);
      this.zmpRing.visible = true;
    } else {
      this.zmpRing.visible = false;
    }

    const tmpDir = this._tmpDir;
    for (let i = 0; i < this.grfArrows.length; i++) {
      const arrow = this.grfArrows[i];
      if (i < contacts.length) {
        const c = contacts[i];
        const mag = Math.hypot(c.fx, c.fy, c.fz);
        if (mag > 1.0) {
          tmpDir.set(c.fx / mag, c.fy / mag, c.fz / mag);
          arrow.position.set(c.px, c.py, c.pz);
          arrow.setDirection(tmpDir);
          const len = Math.min(1.4, Math.max(0.12, mag / 350));
          arrow.setLength(len, 0.09, 0.045);
          arrow.setColor(c.slip > 0.15 ? 0xef4444 : 0xf97316);
          arrow.visible = true;
        } else {
          arrow.visible = false;
        }
      } else {
        arrow.visible = false;
      }
    }
  }

  dispose() {
    this.aoTex?.dispose();
    this.aoMat?.dispose();
    this.aoGeo?.dispose();
    for (const mesh of [this.comMesh, this.comRing, this.zmpRing, this.plumbLine, this.slingLine]) {
      mesh?.geometry?.dispose();
      mesh?.material?.dispose();
    }
    for (const arrow of [...this.grfArrows, this.dragArrow]) {
      arrow?.dispose?.();
    }
    this.world.remove(this.group, this.aoGroup, this.slingLine, this.dragArrow);
  }
}

/**
 * Ghost comparison renderer (PRD D5): renders a recorded baseline trajectory (or real R1 MCAP playback)
 * as a translucent cyan wireframe silhouette alongside the live candidate.
 */
export class GhostOverlay {
  constructor(world) {
    this.world = world;
    this.group = new THREE.Group();
    this.group.visible = false;
    world.add(this.group);
    this.meshes = new Map();
    this.frames = [];
    this.enabled = false;
    this.mat = createHologramGhostMaterial();
    this._tmpMat = new THREE.Matrix4();
  }

  buildFromObjects(objectsMap) {
    for (const m of this.meshes.values()) this.group.remove(m);
    this.meshes.clear();
    for (const [id, src] of objectsMap.entries()) {
      if (src.userData.plane) continue;
      const ghost = new THREE.Mesh(src.geometry, this.mat);
      ghost.matrixAutoUpdate = false;
      this.group.add(ghost);
      this.meshes.set(id, ghost);
    }
  }

  /** Save a snapshot of geom transforms for the current episode so the owner can compare after changing conditions. */
  recordBaseline(frames) {
    this.frames = frames;
  }

  setEnabled(on) {
    this.enabled = !!on;
    this.group.visible = this.enabled && this.frames.length > 0;
  }

  applyStep(stepIndex) {
    if (!this.enabled || this.frames.length === 0) {
      this.group.visible = false;
      return;
    }
    this.group.visible = true;
    const f = this.frames[Math.min(stepIndex, this.frames.length - 1)];
    if (!f?.xpos || !f?.xmat) return;
    const m = this._tmpMat;
    for (const [id, mesh] of this.meshes.entries()) {
      const i3 = id * 3, i9 = id * 9;
      if (i9 + 8 >= f.xmat.length) continue;
      m.set(
        f.xmat[i9], f.xmat[i9 + 1], f.xmat[i9 + 2], f.xpos[i3],
        f.xmat[i9 + 3], f.xmat[i9 + 4], f.xmat[i9 + 5], f.xpos[i3 + 1],
        f.xmat[i9 + 6], f.xmat[i9 + 7], f.xmat[i9 + 8], f.xpos[i3 + 2],
        0, 0, 0, 1,
      );
      mesh.matrix.copy(m);
      mesh.matrixWorldNeedsUpdate = true;
    }
  }

  dispose() {
    this.mat.dispose();
    this.world.remove(this.group);
  }
}
