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
    const decay = this.arena === "court" ? 1.15 : this.arena === "track" ? 0.35 : 0.6;
    const len = Math.floor(this.ctx.sampleRate * decay);
    const ir = this.ctx.createBuffer(2, Math.max(1, len), this.ctx.sampleRate);
    for (let ch = 0; ch < 2; ch++) {
      const data = ir.getChannelData(ch);
      for (let i = 0; i < len; i++) {
        data[i] = (Math.random() * 2 - 1) * Math.pow(1 - i / len, 2.6);
      }
    }
    this.convolver.buffer = ir;
    this.wetGain.gain.value = this.arena === "court" ? 0.28 : this.arena === "track" ? 0.08 : 0.16;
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

  update(telemetry, cameraPos, cameraDir, rootPos, fellNow) {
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
    if (rootPos && this.panner?.positionX) {
      this.panner.positionX.value = rootPos.x;
      this.panner.positionY.value = rootPos.z;
      this.panner.positionZ.value = -rootPos.y;
    }

    if (telemetry) {
      this.node.port.postMessage({
        type: "telemetry",
        meanJointVel: telemetry.meanJointVel ?? 0,
        peakTorqueRatio: telemetry.peakTorqueRatio ?? 0,
        maxSlip: telemetry.maxSlip ?? 0,
        jitter: telemetry.jitter ?? 0,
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
