// UNITE Dual-Viewport & Multi-Camera Director (Item #3, PRD D5).
// Drives optional Picture-in-Picture (foot-contact close-up, overhead ZMP/support) and side-by-side
// split-screen profile rendering via THREE.WebGLRenderer setViewport/setScissor with zero per-frame allocations.
// Pure ES module over vendored three.js 0.180.0; same-origin CSP compliant.

import * as THREE from "../../lib/unite/three/three.module.min.js";

export const CAMERA_MODES = Object.freeze(["orbit", "pip_feet", "pip_overhead", "split_side"]);

export class CameraDirector {
  constructor(mainCamera) {
    this.mainCamera = mainCamera;
    this.mode = "orbit";
    this.autoFocusFall = true;

    this.auxCamera = new THREE.PerspectiveCamera(42, 1, 0.05, 160);
    this.auxCamera.up.set(0, 0, 1);

    this._auxPos = new THREE.Vector3(1.8, 0.0, 0.45);
    this._auxTarget = new THREE.Vector3(0, 0, 0.15);
    this._desiredPos = new THREE.Vector3();
    this._desiredTarget = new THREE.Vector3();
    this._rootWorld = new THREE.Vector3();
    this._initialized = false;
  }

  setMode(mode) {
    this.mode = CAMERA_MODES.includes(mode) ? mode : "orbit";
    this._initialized = false;
    return this.mode;
  }

  setAutoFocusFall(enabled) {
    this.autoFocusFall = !!enabled;
  }

  /** Compute auxiliary camera pose smoothly tracking creature feet, overhead ZMP, or side profile. */
  update(dt, rootPos, worldQuat, homeZ, fallRisk = 0, scrubbing = false) {
    if (this.mode === "orbit") return;
    const hz = Math.max(0.25, Number(homeZ) || 0.8);
    this._rootWorld.copy(rootPos).applyQuaternion(worldQuat);
    const rx = this._rootWorld.x;
    const ry = this._rootWorld.y;
    const rz = Math.max(0.05, this._rootWorld.z);

    if (this.mode === "pip_feet") {
      // Low-angle close-up on ankles/soles & ground contact AO; tightens zoom when fallRisk spikes
      const zoom = this.autoFocusFall && fallRisk > 0.65 ? 0.82 : 1.0;
      this._desiredPos.set(rx + 1.05 * hz * zoom, ry - 0.95 * hz * zoom, 0.24 * hz);
      this._desiredTarget.set(rx, ry, 0.14 * hz);
    } else if (this.mode === "pip_overhead") {
      // Top-down stability camera centered over pelvis/ZMP
      this._desiredPos.set(rx, ry - 0.08, rz + 2.85 * hz);
      this._desiredTarget.set(rx, ry, 0.05);
    } else {
      // split_side: orthogonal lateral profile view for posture, stride length, and ghost compare
      const dist = (2.15 * hz + 0.6) * (this.autoFocusFall && fallRisk > 0.72 ? 0.88 : 1.0);
      this._desiredPos.set(rx, ry - dist, Math.max(0.45, rz * 0.95));
      this._desiredTarget.set(rx, ry, Math.max(0.2, 0.65 * hz));
    }

    if (!this._initialized || scrubbing) {
      this._auxPos.copy(this._desiredPos);
      this._auxTarget.copy(this._desiredTarget);
      this._initialized = true;
    } else {
      const alpha = 1 - Math.exp(-Math.min(0.1, dt) * 9.0);
      this._auxPos.lerp(this._desiredPos, alpha);
      this._auxTarget.lerp(this._desiredTarget, alpha);
    }
    this.auxCamera.position.copy(this._auxPos);
    this.auxCamera.lookAt(this._auxTarget);
  }

  /** Render either single viewport, synchronized split-screen, or main + Picture-in-Picture inset. */
  render(renderer, scene, viewW, viewH) {
    const w = Math.max(1, Math.floor(viewW));
    const h = Math.max(1, Math.floor(viewH));

    if (this.mode === "orbit") {
      renderer.setScissorTest(false);
      renderer.setViewport(0, 0, w, h);
      if (Math.abs(this.mainCamera.aspect - w / h) > 1e-4) {
        this.mainCamera.aspect = w / h;
        this.mainCamera.updateProjectionMatrix();
      }
      renderer.render(scene, this.mainCamera);
      return;
    }

    renderer.setScissorTest(true);

    if (this.mode === "split_side") {
      const gap = 2;
      const halfW = Math.max(1, Math.floor((w - gap) / 2));
      const rightW = Math.max(1, w - halfW - gap);

      // Left pane: main orbit camera
      this.mainCamera.aspect = halfW / h;
      this.mainCamera.updateProjectionMatrix();
      renderer.setViewport(0, 0, halfW, h);
      renderer.setScissor(0, 0, halfW, h);
      renderer.render(scene, this.mainCamera);

      // Right pane: synchronized side-profile camera
      this.auxCamera.aspect = rightW / h;
      this.auxCamera.updateProjectionMatrix();
      renderer.setViewport(halfW + gap, 0, rightW, h);
      renderer.setScissor(halfW + gap, 0, rightW, h);
      renderer.render(scene, this.auxCamera);
    } else {
      // Full-frame main viewport
      this.mainCamera.aspect = w / h;
      this.mainCamera.updateProjectionMatrix();
      renderer.setViewport(0, 0, w, h);
      renderer.setScissor(0, 0, w, h);
      renderer.render(scene, this.mainCamera);

      // Bottom-right Picture-in-Picture inset (30% width, clamped cleanly for phones)
      const pad = Math.max(8, Math.round(Math.min(w, h) * 0.025));
      const pipW = Math.max(96, Math.min(260, Math.round(w * 0.30)));
      const pipH = Math.max(72, Math.min(180, Math.round(pipW * 0.72)));
      const px = Math.max(0, w - pipW - pad);
      const py = Math.max(0, pad); // WebGL origin is bottom-left

      this.auxCamera.aspect = pipW / pipH;
      this.auxCamera.updateProjectionMatrix();
      renderer.setViewport(px, py, pipW, pipH);
      renderer.setScissor(px, py, pipW, pipH);
      renderer.clearDepth();
      renderer.render(scene, this.auxCamera);
    }

    renderer.setScissorTest(false);
    renderer.setViewport(0, 0, w, h);
  }

  dispose() {
    this.mode = "orbit";
  }
}
