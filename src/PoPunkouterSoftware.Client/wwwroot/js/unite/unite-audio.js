// UNITE Opt-In 3D Spatial & Procedural Creature Audio Engine (Items #17-#20).
// Routes low-latency AudioWorklet procedural animal vocalizations, material-aware footsteps, wet splashes,
// drag-push tension whoosh, sling cable creaks, and DVR ticks through HRTF PannerNode + arena reverb.
// Strictly OFF until the owner explicitly toggles "Sim Audio" in Step 5.

export class UniteSpatialAudio {
  constructor() {
    this.ctx = null;
    this.node = null;
    this.panner = null;
    this.convolver = null;
    this.wetGain = null;
    this.master = null;
    this.enabled = false;
    this.creature = "unitree_r1_a5";
    this.arena = "lab";
    this.timeScale = 1.0;
    this.wetness = 0.0;
    this.prevContactCount = 0;
    this.prevFell = false;
    this.prevCamDist = null;
    this.prevUpdateMs = 0;
    this._enabling = null;
  }

  async enable(arena = "lab", creature = "unitree_r1_a5") {
    this.arena = arena || "lab";
    this.creature = creature || "unitree_r1_a5";
    if (this._enabling) {
      await this._enabling;
      return;
    }
    this._enabling = (async () => {
      if (!this.ctx || !this.node) {
        const AudioCtx = window.AudioContext || window.webkitAudioContext;
        if (!AudioCtx) throw new Error("Web Audio API is unavailable in this browser.");
        const ctx = new AudioCtx({ latencyHint: "interactive" });
        if (!ctx.audioWorklet) {
          ctx.close().catch(() => { });
          throw new Error("AudioWorklet requires a secure context (HTTPS or localhost).");
        }
        try {
          await ctx.audioWorklet.addModule(new URL("./unite-audio-worklet.js", import.meta.url));
          const node = new AudioWorkletNode(ctx, "unite-physics-synth");

          const panner = ctx.createPanner();
          panner.panningModel = "HRTF";
          panner.distanceModel = "inverse";
          panner.refDistance = 1.2;
          panner.maxDistance = 30;
          panner.rolloffFactor = 1.0;

          const convolver = ctx.createConvolver();
          const wetGain = ctx.createGain();
          const master = ctx.createGain();
          master.gain.value = 0.65;

          node.connect(panner);
          panner.connect(master);
          panner.connect(convolver);
          convolver.connect(wetGain);
          wetGain.connect(master);
          master.connect(ctx.destination);

          this.ctx = ctx;
          this.node = node;
          this.panner = panner;
          this.convolver = convolver;
          this.wetGain = wetGain;
          this.master = master;
          this.setArena(this.arena);
        } catch (err) {
          ctx.close().catch(() => { });
          this.ctx = null;
          this.node = null;
          throw err;
        }
      }
      if (this.ctx.state === "suspended") await this.ctx.resume();
      this.enabled = true;
      this.syncConfig();
    })();
    try {
      await this._enabling;
    } finally {
      this._enabling = null;
    }
  }

  disable() {
    this.enabled = false;
    if (this.ctx && this.ctx.state === "running") {
      this.ctx.suspend().catch(() => { });
    }
  }

  syncConfig() {
    this.node?.port.postMessage({
      type: "config",
      creature: this.creature,
      arena: this.arena,
      timeScale: this.timeScale,
      wetness: this.wetness,
    });
  }

  setCreature(creature) {
    this.creature = creature || "unitree_r1_a5";
    this.syncConfig();
  }

  setTimeScale(scale) {
    this.timeScale = Math.max(0.2, Math.min(2.0, Number(scale) || 1.0));
    this.syncConfig();
  }

  setWetness(wetness) {
    this.wetness = Math.max(0, Math.min(1, Number(wetness) || 0));
    this.syncConfig();
  }

  setArena(arena) {
    this.arena = arena || "lab";
    this.syncConfig();
    if (!this.ctx || !this.convolver || !this.wetGain) return;
    // #19 Distinct procedural early-reflection + decaying tail IR per PCG arena
    const profile = this.arena === "court"
      ? { decay: 1.25, wet: 0.28, taps: [0.011, 0.023, 0.037, 0.058], damp: 2.2 }
      : this.arena === "soft_mat"
        ? { decay: 0.28, wet: 0.07, taps: [0.006, 0.014], damp: 4.2 }
        : this.arena === "track"
          ? { decay: 0.38, wet: 0.09, taps: [0.028, 0.062], damp: 3.4 }
          : this.arena === "stairs"
            ? { decay: 0.85, wet: 0.22, taps: [0.009, 0.019, 0.033, 0.049], damp: 2.5 }
            : { decay: 0.58, wet: 0.15, taps: [0.008, 0.018, 0.031], damp: 2.9 };
    const sr = this.ctx.sampleRate;
    const len = Math.max(1, Math.floor(sr * profile.decay));
    const ir = this.ctx.createBuffer(2, len, sr);
    for (let ch = 0; ch < 2; ch++) {
      const data = ir.getChannelData(ch);
      for (let i = 0; i < len; i++) {
        data[i] = (Math.random() * 2 - 1) * Math.pow(1 - i / len, profile.damp);
      }
      // Inject crisp decorrelated early wall reflections per ear
      for (let k = 0; k < profile.taps.length; k++) {
        const idx = Math.min(len - 1, Math.floor((profile.taps[k] + ch * 0.0017) * sr));
        data[idx] += (k % 2 === 0 ? 1 : -1) * (0.45 / (k + 1));
      }
    }
    this.convolver.buffer = ir;
    this.wetGain.gain.value = profile.wet;
  }

  triggerVocal(strength = 0.8) {
    if (this.enabled) this.node?.port.postMessage({ type: "vocal", strength });
  }

  setDragTension(tension) {
    if (this.enabled) this.node?.port.postMessage({ type: "drag", tension });
  }

  triggerSlingCatch() {
    if (this.enabled) this.node?.port.postMessage({ type: "sling" });
  }

  triggerScrubTick() {
    if (this.enabled) this.node?.port.postMessage({ type: "tick" });
  }

  update(telemetry, cameraPos, cameraDir, rootPos, fellNow, peakThermalC = 25) {
    if (!this.enabled || !this.node || !this.ctx) return;

    const l = this.ctx.listener;
    if (cameraPos && l.positionX) {
      l.positionX.value = cameraPos.x;
      l.positionY.value = cameraPos.z;
      l.positionZ.value = -cameraPos.y;
    }
    if (cameraDir && l.forwardX) {
      l.forwardX.value = cameraDir.x;
      l.forwardY.value = cameraDir.z;
      l.forwardZ.value = -cameraDir.y;
      l.upX.value = 0;
      l.upY.value = 1;
      l.upZ.value = 0;
    }

    // #19 Stereo contact centroid pan + radial velocity Doppler shift
    let doppler = 1.0;
    if (rootPos && cameraPos) {
      const dist = Math.hypot(rootPos.x - cameraPos.x, rootPos.y - cameraPos.y, rootPos.z - cameraPos.z);
      const now = performance.now();
      if (this.prevCamDist !== null && now > this.prevUpdateMs) {
        const dt = Math.max(0.01, (now - this.prevUpdateMs) / 1000);
        const radialVel = (this.prevCamDist - dist) / dt; // + approaching camera
        doppler = Math.max(0.90, Math.min(1.12, 1.0 + radialVel / 34.0));
      }
      this.prevCamDist = dist;
      this.prevUpdateMs = now;
    }

    if (rootPos && this.panner?.positionX) {
      // Shift source subtly toward the latest active foot contact for binaural L/R footfall localization
      const c0 = telemetry?.contacts?.[0];
      const sx = c0 ? rootPos.x * 0.65 + c0.px * 0.35 : rootPos.x;
      const sy = c0 ? rootPos.y * 0.65 + c0.py * 0.35 : rootPos.y;
      const sz = c0 ? rootPos.z * 0.75 + c0.pz * 0.25 : rootPos.z;
      this.panner.positionX.value = sx;
      this.panner.positionY.value = sz;
      this.panner.positionZ.value = -sy;
    }

    if (telemetry) {
      this.node.port.postMessage({
        type: "telemetry",
        meanJointVel: telemetry.meanJointVel ?? 0,
        peakTorqueRatio: telemetry.peakTorqueRatio ?? 0,
        maxSlip: telemetry.maxSlip ?? 0,
        jitter: telemetry.jitter ?? 0,
        peakThermalC,
        fallRisk: telemetry.fallRisk ?? 0,
        doppler,
      });
      const count = telemetry.contacts?.length ?? 0;
      if (count > this.prevContactCount) {
        const peakFn = telemetry.contacts.reduce((m, c) => Math.max(m, c.fn ?? 0), 0);
        this.node.port.postMessage({ type: "impact", impulse: peakFn, surface: this.arena });
      }
      this.prevContactCount = count;
    }

    if (fellNow && !this.prevFell) {
      this.node.port.postMessage({ type: "impact", impulse: 420, surface: this.arena });
      this.node.port.postMessage({ type: "vocal", strength: 0.95 });
    }
    this.prevFell = !!fellNow;
  }

  dispose() {
    this.enabled = false;
    this.node?.disconnect();
    this.ctx?.close().catch(() => { });
    this.ctx = null;
  }
}
