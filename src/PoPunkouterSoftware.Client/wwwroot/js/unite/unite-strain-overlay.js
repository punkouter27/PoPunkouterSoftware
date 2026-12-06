// UNITE Skinned-Mesh Torque/Thermal Strain Overlay & Foot-Slip Scuff Decals (Item #4).
// Renders per-joint actuator load & thermal halos anchored to R47 body poses, tints skinned meshes
// cleanly on peak thermal/torque stress (restoring original emissives on disable), and stamps a pooled
// ring-buffer of fading floor slip scuffs wherever contacts skid (slip > 0.18 m/s).
// Pure ES module over vendored three.js 0.180.0; zero per-frame heap allocations.

import * as THREE from "../../lib/unite/three/three.module.min.js";

const MAX_HALOS = 28;
const MAX_SCUFFS = 32;
const SCUFF_LIFETIME_S = 4.5;
const SLIP_THRESHOLD_MPS = 0.18;

function makeScuffTexture() {
  const c = document.createElement("canvas");
  c.width = c.height = 64;
  const g = c.getContext("2d");
  const grad = g.createRadialGradient(32, 32, 4, 32, 32, 28);
  grad.addColorStop(0, "rgba(251, 146, 60, 0.75)");
  grad.addColorStop(0.55, "rgba(244, 63, 94, 0.35)");
  grad.addColorStop(1, "rgba(244, 63, 94, 0)");
  g.fillStyle = grad;
  g.fillRect(0, 0, 64, 64);
  return new THREE.CanvasTexture(c);
}

export class StrainAndScuffOverlay {
  constructor(world) {
    this.world = world;
    this.enabled = false;
    this.group = new THREE.Group();
    this.group.visible = false;
    world.add(this.group);

    // Pooled translucent strain halos positioned at stressed joints/bodies
    this.haloGeo = new THREE.SphereGeometry(0.055, 12, 10);
    this.halos = Array.from({ length: MAX_HALOS }, () => {
      const mat = new THREE.MeshBasicMaterial({
        color: 0x38bdf8,
        transparent: true,
        opacity: 0.0,
        depthWrite: false,
        blending: THREE.AdditiveBlending,
      });
      const mesh = new THREE.Mesh(this.haloGeo, mat);
      mesh.visible = false;
      this.group.add(mesh);
      return mesh;
    });

    // Lightweight per-actuator thermal model (deg C, ambient 25 C, derate 65 C, warn 80 C)
    this.thermalC = new Float32Array(MAX_HALOS).fill(25.0);
    this.peakThermalC = 25.0;

    // Pooled ring-buffer of floor slip-scuff decals
    this.scuffTex = makeScuffTexture();
    this.scuffGeo = new THREE.PlaneGeometry(0.24, 0.12);
    this.scuffs = Array.from({ length: MAX_SCUFFS }, () => {
      const mat = new THREE.MeshBasicMaterial({
        map: this.scuffTex,
        transparent: true,
        opacity: 0.0,
        depthWrite: false,
        polygonOffset: true,
        polygonOffsetFactor: -3,
      });
      const mesh = new THREE.Mesh(this.scuffGeo, mat);
      mesh.visible = false;
      this.group.add(mesh);
      return { mesh, age: SCUFF_LIFETIME_S, baseOpacity: 0 };
    });
    this.scuffCursor = 0;
    this.lastScuffMs = 0;
    this._tintedMats = new Map();
    this._tmpColor = new THREE.Color();
  }

  setEnabled(on, skin = null) {
    this.enabled = !!on;
    this.group.visible = this.enabled;
    if (!this.enabled) {
      this._restoreSkinEmissive(skin);
    }
  }

  reset() {
    this.thermalC.fill(25.0);
    this.peakThermalC = 25.0;
    for (const s of this.scuffs) {
      s.age = SCUFF_LIFETIME_S;
      s.mesh.visible = false;
    }
    for (const h of this.halos) h.visible = false;
  }

  _restoreSkinEmissive(skin) {
    if (this._tintedMats.size === 0) return;
    for (const [mat, saved] of this._tintedMats) {
      if (mat?.emissive) {
        mat.emissive.copy(saved.color);
        mat.emissiveIntensity = saved.intensity;
      }
    }
    this._tintedMats.clear();
    if (!skin?.root) return;
  }

  _stampScuff(px, py, pz, slip, headingRad) {
    const slot = this.scuffs[this.scuffCursor];
    this.scuffCursor = (this.scuffCursor + 1) % MAX_SCUFFS;
    slot.age = 0;
    slot.baseOpacity = Math.min(0.85, 0.25 + slip * 0.6);
    slot.mesh.position.set(px, py, pz + 0.006);
    slot.mesh.rotation.set(0, 0, headingRad);
    const stretch = Math.min(2.2, 1.0 + slip * 0.9);
    slot.mesh.scale.set(stretch, 1.0, 1.0);
    slot.mesh.material.opacity = slot.baseOpacity;
    slot.mesh.visible = true;
  }

  /** Advance thermal integration, update joint strain halos, skin emissive tint, and scuff decay. */
  update(dt, telemetry, bxpos, skin, scrubbing = false) {
    const safeDt = Math.min(0.1, Math.max(0.001, dt || 0.02));
    const ratios = telemetry?.jointTorqueRatios;
    let peakTemp = 25.0;

    if (!scrubbing && ratios && ratios.length > 0) {
      const n = Math.min(MAX_HALOS, ratios.length);
      for (let i = 0; i < n; i++) {
        const r = Math.min(1.5, Math.abs(ratios[i] || 0));
        // Joule-style I^2 R heating with convective cooling back toward 25 C
        const next = this.thermalC[i] + (r * r * 14.0 - (this.thermalC[i] - 25.0) * 0.22) * safeDt;
        this.thermalC[i] = Math.max(25.0, Math.min(105.0, next));
        if (this.thermalC[i] > peakTemp) peakTemp = this.thermalC[i];
      }
    } else {
      for (let i = 0; i < MAX_HALOS; i++) {
        if (this.thermalC[i] > peakTemp) peakTemp = this.thermalC[i];
      }
    }
    this.peakThermalC = peakTemp;

    // Decay existing scuffs smoothly even while paused/toggled
    for (const s of this.scuffs) {
      if (!s.mesh.visible) continue;
      s.age += safeDt;
      if (s.age >= SCUFF_LIFETIME_S) {
        s.mesh.visible = false;
      } else {
        s.mesh.material.opacity = s.baseOpacity * (1.0 - s.age / SCUFF_LIFETIME_S);
      }
    }

    if (!this.enabled) return;

    // Position strain halos on body anchors (body index i+1 maps to actuated joint i when available)
    const bodyCount = bxpos ? Math.floor(bxpos.length / 3) : 0;
    const nAct = ratios ? Math.min(MAX_HALOS, ratios.length) : 0;
    for (let i = 0; i < MAX_HALOS; i++) {
      const halo = this.halos[i];
      if (i >= nAct || i + 2 >= bodyCount) {
        halo.visible = false;
        continue;
      }
      const r = Math.min(1.4, Math.abs(ratios[i] || 0));
      const thermalNorm = Math.max(0, Math.min(1, (this.thermalC[i] - 35.0) / 45.0));
      const stress = Math.max(r, thermalNorm);
      if (stress < 0.45) {
        halo.visible = false;
        continue;
      }
      const bIdx = (i + 2) * 3;
      halo.position.set(bxpos[bIdx], bxpos[bIdx + 1], bxpos[bIdx + 2]);
      const scale = 0.75 + stress * 1.15;
      halo.scale.set(scale, scale, scale);
      // Cool cyan (0.45) -> Amber (0.72) -> Crimson (0.95+)
      if (stress >= 0.82) {
        this._tmpColor.setHex(0xf43f5e);
      } else if (stress >= 0.64) {
        this._tmpColor.setHex(0xf59e0b);
      } else {
        this._tmpColor.setHex(0x38bdf8);
      }
      halo.material.color.copy(this._tmpColor);
      halo.material.opacity = Math.min(0.68, (stress - 0.40) * 1.1);
      halo.visible = true;
    }

    // Stamp new floor scuff decals on skidding contacts
    const now = performance.now();
    if (!scrubbing && now - this.lastScuffMs > 95 && telemetry?.contacts) {
      for (const c of telemetry.contacts) {
        if (c.slip >= SLIP_THRESHOLD_MPS) {
          const heading = Math.atan2(-(c.fy || 0), -(c.fx || 1e-4));
          this._stampScuff(c.px, c.py, c.pz, c.slip, heading);
          this.lastScuffMs = now;
        }
      }
    }

    // Subtle emissive rim stress tint on skinned meshes when peak load or thermal stress is high
    if (skin?.root) {
      const peakStress = Math.max(telemetry?.peakTorqueRatio ?? 0, (peakTemp - 40.0) / 45.0);
      const intensity = peakStress > 0.65 ? Math.min(0.45, (peakStress - 0.65) * 1.1) : 0.0;
      const tintHex = peakStress > 0.85 ? 0xf43f5e : 0xf59e0b;
      skin.root.traverse((o) => {
        if (!o.isMesh || !o.material?.emissive) return;
        const m = o.material;
        if (!this._tintedMats.has(m)) {
          this._tintedMats.set(m, { color: m.emissive.clone(), intensity: m.emissiveIntensity ?? 0 });
        }
        if (intensity > 0.01) {
          m.emissive.setHex(tintHex);
          m.emissiveIntensity = intensity;
        } else {
          const saved = this._tintedMats.get(m);
          m.emissive.copy(saved.color);
          m.emissiveIntensity = saved.intensity;
        }
      });
    }
  }

  dispose(skin = null) {
    this._restoreSkinEmissive(skin);
    this.haloGeo.dispose();
    for (const h of this.halos) h.material.dispose();
    this.scuffGeo.dispose();
    this.scuffTex.dispose();
    for (const s of this.scuffs) s.mesh.material.dispose();
    this.world.remove(this.group);
  }
}
