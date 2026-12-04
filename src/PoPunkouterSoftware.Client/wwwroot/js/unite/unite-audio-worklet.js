// UNITE Low-Latency Procedural Animal & Reactive Physics AudioWorklet (Items #17-#20).
// 128-sample render quantum (~2.67 ms at 48 kHz), zero audio assets downloaded, strictly opt-in via Step 5's Sim Audio.
// Synthesizes creature-specific animal/agent vocalizations (go2 canine bark/pant, spider4 FM chitin stridulation,
// worm peristaltic slither/squelch, zombie formant groan, R1 harmonic servo whine, humanoid breath), 4-mode
// material-aware footsteps & wet splash, drag-push tension whoosh, sling cable creak, and slow-mo/DVR cues.

class BiquadBand {
  constructor() {
    this.y1 = 0; this.y2 = 0;
    this.x1 = 0; this.x2 = 0;
  }

  process(x, freq, q, sr) {
    const w0 = (2 * Math.PI * Math.min(sr * 0.42, Math.max(40, freq))) / sr;
    const alpha = Math.sin(w0) / (2 * Math.max(0.5, q));
    const b0 = alpha, b2 = -alpha;
    const a0 = 1 + alpha, a1 = -2 * Math.cos(w0), a2 = 1 - alpha;
    const y = (b0 * x + b2 * this.x2 - a1 * this.y1 - a2 * this.y2) / a0;
    this.x2 = this.x1; this.x1 = x;
    this.y2 = this.y1; this.y1 = Number.isFinite(y) ? y : 0;
    return this.y1;
  }
}

class UnitePhysicsSynthProcessor extends AudioWorkletProcessor {
  constructor() {
    super();
    this.creature = "unitree_r1_a5";
    this.arena = "lab";
    this.timeScale = 1.0;
    this.wetness = 0.0;

    // Continuous telemetry targets
    this.servoPhase = 0;
    this.grainPhase = 0;
    this.servoFreq = 180;
    this.servoGain = 0;
    this.targetServoFreq = 180;
    this.targetServoGain = 0;
    this.scrapeGain = 0;
    this.targetScrapeGain = 0;
    this.meanVel = 0;
    this.instability = 0;
    this.dragTension = 0;

    // 4-mode damped footstep modal bank
    this.modalEnv = 0;
    this.modalPhases = [0, 0, 0, 0];
    this.modalFreqs = [95, 220, 480, 1150];
    this.splashEnv = 0;

    // Animal/creature vocalization voice state
    this.vocalEnv = 0;
    this.vocalPhase = 0;
    this.vocalModPhase = 0;
    this.vocalPitch = 160;
    this.pantPhase = 0;
    this.f1 = new BiquadBand();
    this.f2 = new BiquadBand();
    this.f3 = new BiquadBand();
    this.pantFilter = new BiquadBand();
    this.splashFilter = new BiquadBand();
    this.whooshBand = new BiquadBand();
    this.lpState = 0;
    this.shimmerPhase = 0;

    // Sling pluck & DVR scrub tick
    this.slingEnv = 0;
    this.slingPhase = 0;
    this.tickEnv = 0;
    this.tickPhase = 0;

    this.port.onmessage = (e) => {
      const m = e.data;
      if (m.type === "config") {
        this.creature = String(m.creature || "unitree_r1_a5").toLowerCase();
        this.arena = String(m.arena || "lab").toLowerCase();
        this.timeScale = Math.max(0.2, Math.min(2.0, Number(m.timeScale) || 1.0));
        this.wetness = Math.max(0, Math.min(1, Number(m.wetness) || 0));
      } else if (m.type === "telemetry") {
        const ts = this.timeScale;
        this.meanVel = Number(m.meanJointVel || 0);
        const torque = Number(m.peakTorqueRatio || 0);
        const slip = Number(m.maxSlip || 0);
        this.instability = Math.min(1, Math.max(0, (Number(m.jitter || 0) - 0.35) * 1.4));
        this.targetServoFreq = (140 + Math.min(1, this.meanVel / 8) * 500 + Math.min(1, torque) * 180) * ts;
        const isRobot = this.creature.includes("r1") || this.creature.includes("go2");
        this.targetServoGain = isRobot
          ? Math.min(0.16, torque * 0.13 + Math.min(1, this.meanVel / 10) * 0.04)
          : Math.min(0.06, Math.min(1, this.meanVel / 12) * 0.045);
        this.targetScrapeGain = Math.min(0.24, slip * (0.32 + this.wetness * 0.35));
      } else if (m.type === "impact") {
        const imp = Math.min(1.0, (Number(m.impulse || 100)) / 340);
        this.modalEnv = Math.min(1.0, this.modalEnv + imp * 0.85);
        const surf = String(m.surface || this.arena);
        if (surf === "court") this.modalFreqs = [135, 310, 680, 1850];
        else if (surf === "soft_mat") this.modalFreqs = [58, 120, 240, 510];
        else if (surf === "stairs" || surf === "rocky") this.modalFreqs = [110, 290, 820, 2100];
        else this.modalFreqs = [92, 215, 510, 1280];
        if (this.wetness > 0.2) this.splashEnv = Math.min(1.0, this.splashEnv + imp * 0.75 * this.wetness);
        // Trigger subtle creature reaction on strong impacts/stumbles
        if (imp > 0.62 && this.vocalEnv < 0.08) this.triggerVocal(imp);
      } else if (m.type === "vocal") {
        this.triggerVocal(Math.min(1.0, Number(m.strength || 0.75)));
      } else if (m.type === "drag") {
        this.dragTension = Math.max(0, Math.min(1, Number(m.tension || 0)));
      } else if (m.type === "sling") {
        this.slingEnv = Math.min(0.7, this.slingEnv + 0.45);
      } else if (m.type === "tick") {
        this.tickEnv = 0.32;
        this.tickPhase = 0;
      }
    };
  }

  triggerVocal(strength) {
    this.vocalEnv = Math.min(1.0, 0.35 + strength * 0.65);
    if (this.creature.includes("go2")) this.vocalPitch = 280 + strength * 140;
    else if (this.creature.includes("spider")) this.vocalPitch = 3100 + strength * 1200;
    else if (this.creature.includes("worm")) this.vocalPitch = 240 + strength * 180;
    else if (this.creature.includes("zombie")) this.vocalPitch = 78 + strength * 26;
    else this.vocalPitch = 165 + strength * 45;
  }

  process(_inputs, outputs) {
    const out = outputs[0]?.[0];
    if (!out) return true;
    const sr = sampleRate || 48000;
    const rateScale = 48000 / sr;
    const decay = (d48) => Math.pow(d48, rateScale);
    const ts = this.timeScale;
    const isGo2 = this.creature.includes("go2");
    const isSpider = this.creature.includes("spider");
    const isWorm = this.creature.includes("worm");
    const isZombie = this.creature.includes("zombie");
    const isRobot = this.creature.includes("r1") || isGo2;

    for (let i = 0; i < out.length; i++) {
      this.servoFreq += (this.targetServoFreq - this.servoFreq) * 0.0025;
      this.servoGain += (this.targetServoGain - this.servoGain) * 0.004;
      this.scrapeGain += (this.targetScrapeGain - this.scrapeGain) * 0.005;
      const noise = Math.random() * 2 - 1;
      this.lpState += (noise - this.lpState) * 0.16;

      // 1. Locomotion bed: R1/Go2 granular servo whine, Worm peristaltic slither, Humanoid breath/cloth
      let loco = 0;
      this.servoPhase = (this.servoPhase + this.servoFreq / sr) % 1;
      this.grainPhase = (this.grainPhase + (24 * ts) / sr) % 1;
      const win = 0.5 - 0.5 * Math.cos(2 * Math.PI * this.grainPhase);
      if (isWorm) {
        const sweep = 210 + Math.min(440, this.meanVel * 55) * (0.5 + 0.5 * Math.sin(2 * Math.PI * this.grainPhase));
        loco = this.f1.process(noise, sweep * ts, 3.2, sr) * Math.min(0.24, this.meanVel * 0.035 + this.scrapeGain);
      } else if (isRobot) {
        loco = (Math.sin(2 * Math.PI * this.servoPhase) * 0.72 + Math.sin(4 * Math.PI * this.servoPhase) * 0.28)
          * win * this.servoGain;
      } else {
        // Subtle rhythmic exertion/cloth swish for humanoids
        loco = (noise - this.lpState) * win * this.servoGain;
      }

      // Go2 rhythmic canine panting locked to velocity (dedicated filter avoids state clash with vocal f2)
      let pant = 0;
      if (isGo2 && this.meanVel > 0.8) {
        this.pantPhase = (this.pantPhase + (3.2 * ts) / sr) % 1;
        const pEnv = Math.pow(Math.max(0, Math.sin(Math.PI * this.pantPhase)), 2.5);
        pant = this.pantFilter.process(noise, 1250 * ts, 2.4, sr) * pEnv * Math.min(0.08, this.meanVel * 0.012);
      }

      // 2. Creature-specific procedural animal vocalization (#17)
      let vocal = 0;
      if (this.vocalEnv > 0.001) {
        const pitch = this.vocalPitch * ts * (0.72 + 0.38 * this.vocalEnv);
        if (isGo2) {
          // Canine bark/yip: sawtooth glottal excitation through 3 vocal-tract formants
          this.vocalPhase = (this.vocalPhase + pitch / sr) % 1;
          const glottal = (2 * this.vocalPhase - 1) * 0.75 + noise * 0.25;
          const v = this.f1.process(glottal, 460 * ts, 3.5, sr) * 0.6
            + this.f2.process(glottal, 1180 * ts, 4.0, sr) * 0.35
            + this.f3.process(glottal, 2400 * ts, 5.0, sr) * 0.15;
          vocal = v * this.vocalEnv * 0.55;
          this.vocalEnv *= decay(0.99935);
        } else if (isSpider) {
          // Arachnid FM chitin stridulation clicks
          this.vocalModPhase = (this.vocalModPhase + (260 * ts) / sr) % 1;
          const fm = Math.sin(2 * Math.PI * this.vocalModPhase) * 650;
          this.vocalPhase = (this.vocalPhase + Math.max(200, pitch + fm) / sr) % 1;
          const clickGate = (this.grainPhase < 0.25 || (this.grainPhase > 0.5 && this.grainPhase < 0.7)) ? 1 : 0.15;
          vocal = Math.sin(2 * Math.PI * this.vocalPhase) * clickGate * this.vocalEnv * 0.26;
          this.vocalEnv *= decay(0.9991);
        } else if (isWorm) {
          // Wet resonant suction squelch
          const squelch = this.f2.process(noise, (300 + this.vocalEnv * 900) * ts, 6.5, sr);
          vocal = squelch * this.vocalEnv * 0.45;
          this.vocalEnv *= decay(0.9992);
        } else if (isZombie) {
          // Guttural groan: sub-harmonic pulse + breath through low/mid formants
          this.vocalPhase = (this.vocalPhase + pitch / sr) % 1;
          const pulse = (this.vocalPhase < 0.28 ? 1 : -0.45) + noise * 0.35;
          const v = this.f1.process(pulse, 340 * ts, 4.2, sr) * 0.65
            + this.f2.process(pulse, 920 * ts, 3.8, sr) * 0.35;
          vocal = v * this.vocalEnv * 0.42;
          this.vocalEnv *= decay(0.99965);
        } else {
          // Humanoid / R1 pneumatic recovery puff
          vocal = this.f2.process(noise, 780 * ts, 2.5, sr) * this.vocalEnv * 0.22;
          this.vocalEnv *= decay(0.9992);
        }
      }

      // 3. 4-mode material-aware footstep modal bank + wet splash (#18)
      let impact = 0;
      if (this.modalEnv > 0.0005) {
        const weights = [0.46, 0.28, 0.16, 0.10];
        for (let m = 0; m < 4; m++) {
          this.modalPhases[m] = (this.modalPhases[m] + (this.modalFreqs[m] * ts) / sr) % 1;
          impact += Math.sin(2 * Math.PI * this.modalPhases[m]) * weights[m];
        }
        impact *= this.modalEnv * 0.42;
        this.modalEnv *= decay(0.9983);
      }
      let splash = 0;
      if (this.splashEnv > 0.0008) {
        splash = this.splashFilter.process(noise, (1600 + this.splashEnv * 1900) * ts, 1.8, sr) * this.splashEnv * 0.32;
        this.splashEnv *= decay(0.9988);
      }

      // 4. Slip scrape, drag-push tension whoosh, sling creak, instability shimmer, DVR tick (#19-#20)
      const scrape = (noise - this.lpState) * this.scrapeGain;
      const dragWhoosh = this.dragTension > 0.02
        ? this.whooshBand.process(noise, 240 + this.dragTension * 960, 2.2, sr) * this.dragTension * 0.28
        : 0;
      let sling = 0;
      if (this.slingEnv > 0.001) {
        this.slingPhase = (this.slingPhase + (190 * ts) / sr) % 1;
        sling = Math.sin(2 * Math.PI * this.slingPhase + Math.sin(4 * Math.PI * this.slingPhase) * 1.4) * this.slingEnv * 0.18;
        this.slingEnv *= decay(0.9994);
      }
      this.shimmerPhase = (this.shimmerPhase + (880 * ts) / sr) % 1;
      const shimmer = this.instability > 0.05
        ? Math.sin(2 * Math.PI * this.shimmerPhase) * win * this.instability * 0.08
        : 0;
      let tick = 0;
      if (this.tickEnv > 0.001) {
        this.tickPhase = (this.tickPhase + 1850 / sr) % 1;
        tick = Math.sin(2 * Math.PI * this.tickPhase) * this.tickEnv;
        this.tickEnv *= decay(0.985);
      }

      const mix = loco + pant + vocal + impact + splash + scrape + dragWhoosh + sling + shimmer + tick;
      out[i] = Math.max(-0.88, Math.min(0.88, mix));
    }
    return true;
  }
}

registerProcessor("unite-physics-synth", UnitePhysicsSynthProcessor);
