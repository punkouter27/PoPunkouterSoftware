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
  }

  async enable(arena = "lab", creature = "unitree_r1_a5") {
    this.arena = arena || "lab";
    this.creature = creature || "unitree_r1_a5";
    if (!this.ctx) {
      const AudioCtx = window.AudioContext || window.webkitAudioContext;
      if (!AudioCtx) throw new Error("Web Audio API is unavailable in this browser.");
      this.ctx = new AudioCtx({ latencyHint: "interactive" });
      await this.ctx.audioWorklet.addModule(new URL("./unite-audio-worklet.js", import.meta.url));
      this.node = new AudioWorkletNode(this.ctx, "unite-physics-synth");

      this.panner = this.ctx.createPanner();
      this.panner.panningModel = "HRTF";
      this.panner.distanceModel = "inverse";
      this.panner.refDistance = 1.2;
      this.panner.maxDistance = 30;
      this.panner.rolloffFactor = 1.0;

      this.convolver = this.ctx.createConvolver();
      this.wetGain = this.ctx.createGain();
      this.master = this.ctx.createGain();
      this.master.gain.value = 0.65;

      this.node.connect(this.panner);
      this.panner.connect(this.master);
      this.panner.connect(this.convolver);
      this.convolver.connect(this.wetGain);
      this.wetGain.connect(this.master);
      this.master.connect(this.ctx.destination);
      this.setArena(this.arena);
    }
    if (this.ctx.state === "suspended") await this.ctx.resume();
    this.enabled = true;
    this.syncConfig();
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
