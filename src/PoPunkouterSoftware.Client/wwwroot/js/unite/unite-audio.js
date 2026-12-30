// Spatial & procedural Web Audio engine for UNITE (Items 12, 13, 14).
// Zero external MP3/WAV assets: synthesizes surface-aware footsteps (MetaSounds-style grain/filter bursts),
// formant-based animal/creature vocalizations, and servo whine/strain cues scaled by live simulation telemetry.
// Muted by default until the user toggles sound on (satisfies browser autoplay policy).

function makeNoiseBuffer(ctx, seconds = 1.0) {
  const len = Math.floor(ctx.sampleRate * seconds);
  const buf = ctx.createBuffer(1, len, ctx.sampleRate);
  const data = buf.getChannelData(0);
  for (let i = 0; i < len; i++) data[i] = Math.random() * 2 - 1;
  return buf;
}

export class UniteAudioEngine {
  constructor() {
    this.ctx = null;
    this.master = null;
    this.noiseBuf = null;
    this.enabled = false;
    this.lastStepAt = new Map();
    this.lastVocalAt = new Map();
  }

  ensureContext() {
    if (this.ctx) return this.ctx;
    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    if (!AudioCtx) return null;
    this.ctx = new AudioCtx();
    this.master = this.ctx.createGain();
    this.master.gain.value = 0.28;
    this.master.connect(this.ctx.destination);
    this.noiseBuf = makeNoiseBuffer(this.ctx, 1.0);
    return this.ctx;
  }

  async setEnabled(on) {
    this.enabled = Boolean(on);
    if (!this.enabled) {
      if (this.master && this.ctx) this.master.gain.setTargetAtTime(0.0, this.ctx.currentTime, 0.04);
      return false;
    }
    const ctx = this.ensureContext();
    if (!ctx) {
      this.enabled = false;
      return false;
    }
    if (ctx.state === "suspended") await ctx.resume();
    this.master.gain.setTargetAtTime(0.28, ctx.currentTime, 0.05);
    return true;
  }

  setListener(x, y, z, fwdX = 0, fwdY = 1, fwdZ = 0) {
    if (!this.ctx || !this.enabled) return;
    const l = this.ctx.listener;
    if (l.positionX) {
      l.positionX.value = x;
      l.positionY.value = y;
      l.positionZ.value = z;
      l.forwardX.value = fwdX;
      l.forwardY.value = fwdY;
      l.forwardZ.value = fwdZ;
      l.upX.value = 0;
      l.upY.value = 0;
      l.upZ.value = 1;
    }
  }

  _makePanner(x = 0, y = 0, z = 0) {
    const p = this.ctx.createPanner();
    p.panningModel = "HRTF";
    p.distanceModel = "inverse";
    p.refDistance = 2.5;
    p.maxDistance = 36;
    p.rolloffFactor = 1.2;
    if (p.positionX) {
      p.positionX.value = x;
      p.positionY.value = y;
      p.positionZ.value = z;
    } else {
      p.setPosition(x, y, z);
    }
    p.connect(this.master);
    return p;
  }

  /** Item 12: Surface-aware granular footstep / impact cue. */
  playFootstep(agentId, { surface = "concrete", speed = 0.5, x = 0, y = 0, z = 0 } = {}) {
    if (!this.enabled || !this.ctx || !this.noiseBuf) return;
    const nowMs = performance.now();
    const minInterval = Math.max(140, 480 - speed * 140);
    if (nowMs - (this.lastStepAt.get(agentId) ?? 0) < minInterval) return;
    this.lastStepAt.set(agentId, nowMs);

    const t = this.ctx.currentTime;
    const src = this.ctx.createBufferSource();
    src.buffer = this.noiseBuf;
    const filt = this.ctx.createBiquadFilter();
    const env = this.ctx.createGain();
    const pan = this._makePanner(x, y, z);

    const presets = {
      concrete: { type: "bandpass", freq: 920, q: 2.2, dur: 0.055, vol: 0.22 },
      rocky: { type: "bandpass", freq: 1450, q: 1.5, dur: 0.075, vol: 0.26 },
      stairs: { type: "bandpass", freq: 640, q: 3.0, dur: 0.065, vol: 0.28 },
      soft_mat: { type: "lowpass", freq: 380, q: 0.9, dur: 0.095, vol: 0.20 },
      water: { type: "bandpass", freq: 2100, q: 1.2, dur: 0.14, vol: 0.24 },
    };
    const pr = presets[surface] ?? presets.concrete;
    filt.type = pr.type;
    filt.frequency.setValueAtTime(pr.freq * (0.88 + Math.random() * 0.24), t);
    filt.Q.value = pr.q;

    const gain = Math.min(0.45, pr.vol * (0.45 + speed * 0.55));
    env.gain.setValueAtTime(0.0001, t);
    env.gain.exponentialRampToValueAtTime(gain, t + 0.008);
    env.gain.exponentialRampToValueAtTime(0.0001, t + pr.dur);

    src.connect(filt);
    filt.connect(env);
    env.connect(pan);
    src.start(t, Math.random() * 0.7, pr.dur + 0.02);
    src.onended = () => pan.disconnect();
  }

  /** Item 13: Formant-synthesized species/creature vocalizations & fall reactions. */
  playVocal(agentId, { kind = "humanoid", fell = false, speed = 0.4, x = 0, y = 0, z = 0.4 } = {}) {
    if (!this.enabled || !this.ctx) return;
    const nowMs = performance.now();
    if (!fell && nowMs - (this.lastVocalAt.get(agentId) ?? 0) < 4200) return;
    this.lastVocalAt.set(agentId, nowMs);

    const t = this.ctx.currentTime;
    const pan = this._makePanner(x, y, z);
    const osc = this.ctx.createOscillator();
    const formant = this.ctx.createBiquadFilter();
    const env = this.ctx.createGain();
    const k = (kind || "").toLowerCase();

    if (k.includes("spider") || k.includes("arachnid")) {
      osc.type = "square";
      osc.frequency.setValueAtTime(620 + Math.random() * 240, t);
      osc.frequency.exponentialRampToValueAtTime(1900, t + 0.045);
      formant.type = "bandpass";
      formant.frequency.value = 1800;
      formant.Q.value = 5.0;
      env.gain.setValueAtTime(0.0001, t);
      env.gain.exponentialRampToValueAtTime(0.11, t + 0.01);
      env.gain.exponentialRampToValueAtTime(0.0001, t + 0.09);
      osc.start(t);
      osc.stop(t + 0.10);
    } else if (k.includes("worm")) {
      osc.type = "triangle";
      osc.frequency.setValueAtTime(140, t);
      osc.frequency.exponentialRampToValueAtTime(280, t + 0.09);
      formant.type = "lowpass";
      formant.frequency.value = 600;
      env.gain.setValueAtTime(0.0001, t);
      env.gain.exponentialRampToValueAtTime(0.13, t + 0.02);
      env.gain.exponentialRampToValueAtTime(0.0001, t + 0.14);
      osc.start(t);
      osc.stop(t + 0.15);
    } else if (k.includes("quadruped") || k.includes("dog") || k.includes("panther") || k.includes("cheetah")) {
      osc.type = "sawtooth";
      const base = fell ? 180 : 280 + speed * 90;
      osc.frequency.setValueAtTime(base, t);
      osc.frequency.exponentialRampToValueAtTime(base * (fell ? 0.55 : 0.72), t + 0.16);
      formant.type = "bandpass";
      formant.frequency.value = 780;
      formant.Q.value = 3.2;
      env.gain.setValueAtTime(0.0001, t);
      env.gain.exponentialRampToValueAtTime(0.18, t + 0.018);
      env.gain.exponentialRampToValueAtTime(0.0001, t + 0.20);
      osc.start(t);
      osc.stop(t + 0.22);
    } else {
      // Humanoid / zombie groan or robot effort cue
      osc.type = "sawtooth";
      const base = fell ? 115 : 138 + Math.random() * 25;
      osc.frequency.setValueAtTime(base, t);
      osc.frequency.exponentialRampToValueAtTime(base * (fell ? 0.62 : 0.88), t + 0.34);
      formant.type = "bandpass";
      formant.frequency.value = fell ? 420 : 560;
      formant.Q.value = 4.0;
      env.gain.setValueAtTime(0.0001, t);
      env.gain.exponentialRampToValueAtTime(0.14, t + 0.05);
      env.gain.exponentialRampToValueAtTime(0.0001, t + 0.36);
      osc.start(t);
      osc.stop(t + 0.38);
    }
    osc.connect(formant);
    formant.connect(env);
    env.connect(pan);
    osc.onended = () => pan.disconnect();
  }

  /** Item 14: Subtle harmonic servo whine / actuator strain cue. */
  playServoBlip(speed = 0.6, { x = 0, y = 0, z = 0.4 } = {}) {
    if (!this.enabled || !this.ctx || speed < 0.75) return;
    const t = this.ctx.currentTime;
    const pan = this._makePanner(x, y, z);
    const osc = this.ctx.createOscillator();
    const env = this.ctx.createGain();
    osc.type = "sine";
    const f = 320 + Math.min(800, speed * 310);
    osc.frequency.setValueAtTime(f, t);
    osc.frequency.linearRampToValueAtTime(f * 1.12, t + 0.07);
    env.gain.setValueAtTime(0.0001, t);
    env.gain.exponentialRampToValueAtTime(Math.min(0.06, speed * 0.025), t + 0.015);
    env.gain.exponentialRampToValueAtTime(0.0001, t + 0.09);
    osc.connect(env);
    env.connect(pan);
    osc.start(t);
    osc.stop(t + 0.10);
    osc.onended = () => pan.disconnect();
  }

  dispose() {
    this.enabled = false;
    try { this.ctx?.close?.(); } catch { /* ignore */ }
    this.ctx = null;
  }
}
