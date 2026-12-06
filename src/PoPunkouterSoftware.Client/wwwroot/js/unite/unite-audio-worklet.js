// UNITE Low-Latency Procedural Animal, Granular Surface & Reactive Physics AudioWorklet (Items #17-#20).
// 128-sample render quantum (~2.67 ms at 48 kHz), zero audio assets downloaded, strictly opt-in via Step 5 Sim Audio.
//   #17 Multi-species physical-modeling animal vocal tract & FM syrinx (go2 canine growl/bark/pant/yelp,
//       spider4 dual-FM chitin stridulation & mandibular clicks, worm3 peristaltic slither & wet bubble pops,
//       zombie sub-harmonic vocal fry groan, avian two-voice syrinx chirp, primate grunt, R1 pneumatic/servo, humanoid)
//   #18 4-voice overlapping Hann-windowed granular surface-contact engine (court sneaker squeak, gravel crunch, foam)
//   #20 Continuous telemetry-coupled thermal servo grit, ZMP/fallRisk tension swell, Doppler & slow-mo DVR cues.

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

    // Continuous telemetry targets (#20)
    this.servoPhase = 0;
    this.grainPhase = 0;
    this.servoFreq = 180;
    this.servoGain = 0;
    this.targetServoFreq = 180;
    this.targetServoGain = 0;
    this.scrapeGain = 0;
    this.targetScrapeGain = 0;
    this.meanVel = 0;
    this.slipSpeed = 0;
    this.instability = 0;
    this.thermalNorm = 0;
    this.fallRisk = 0;
    this.doppler = 1.0;
    this.dragTension = 0;

    // 4-mode damped footstep modal bank + wet splash
    this.modalEnv = 0;
    this.modalPhases = [0, 0, 0, 0];
    this.modalFreqs = [95, 220, 480, 1150];
    this.splashEnv = 0;

    // #18 4-voice overlapping Hann-windowed granular surface cloud
    this.grains = Array.from({ length: 4 }, (_, idx) => ({
      phase: idx * 0.25,
      freq: 900 + idx * 320,
      q: 4.0,
      band: new BiquadBand(),
    }));

    // #17 Multi-species animal vocal tract + FM syrinx + worm bubble voice
    this.vocalEnv = 0;
    this.vocalPhase = 0;
    this.vocalSubPhase = 0;
    this.vocalModPhase = 0;
    this.vocalPitch = 160;
    this.vocalStrength = 0.7;
    this.pantPhase = 0;
    this.bubbleEnv = 0;
    this.bubbleFreq = 420;
    this.f1 = new BiquadBand();
    this.f2 = new BiquadBand();
    this.f3 = new BiquadBand();
    this.f4 = new BiquadBand();
    this.pantFilter = new BiquadBand();
    this.bubbleFilter = new BiquadBand();
    this.splashFilter = new BiquadBand();
    this.whooshBand = new BiquadBand();
    this.lpState = 0;
    this.shimmerPhase = 0;
    this.tensionPhase = 0;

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
        this.slipSpeed = slip;
        this.instability = Math.min(1, Math.max(0, (Number(m.jitter || 0) - 0.35) * 1.4));
        const tempC = Number(m.peakThermalC || 25);
        this.thermalNorm = Math.min(1, Math.max(0, (tempC - 42) / 42));
        this.fallRisk = Math.min(1, Math.max(0, Number(m.fallRisk || 0)));
        this.doppler = Math.max(0.88, Math.min(1.14, Number(m.doppler || 1.0)));

        this.targetServoFreq = (140 + Math.min(1, this.meanVel / 8) * 500 + Math.min(1, torque) * 180) * ts * this.doppler;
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
    this.vocalStrength = Math.max(0.2, Math.min(1.0, strength));
    this.vocalEnv = Math.min(1.0, 0.35 + this.vocalStrength * 0.65);
    if (this.creature.includes("go2")) this.vocalPitch = (this.fallRisk > 0.6 ? 390 : 250) + strength * 160;
    else if (this.creature.includes("spider")) this.vocalPitch = 3000 + strength * 1400;
    else if (this.creature.includes("worm")) this.vocalPitch = 220 + strength * 210;
    else if (this.creature.includes("zombie")) this.vocalPitch = 74 + strength * 28;
    else if (this.creature.includes("bird") || this.creature.includes("avian") || this.creature.includes("raptor")) {
      this.vocalPitch = 1450 + strength * 950;
    } else if (this.creature.includes("ape") || this.creature.includes("gorilla") || this.creature.includes("primate")) {
      this.vocalPitch = 105 + strength * 48;
    } else this.vocalPitch = 165 + strength * 45;
  }

  process(_inputs, outputs) {
    const out = outputs[0]?.[0];
    if (!out) return true;
    const sr = sampleRate || 48000;
    const rateScale = 48000 / sr;
    const decay = (d48) => Math.pow(d48, rateScale);
    const ts = this.timeScale * this.doppler;
    const isGo2 = this.creature.includes("go2");
    const isSpider = this.creature.includes("spider");
    const isWorm = this.creature.includes("worm");
    const isZombie = this.creature.includes("zombie");
    const isAvian = this.creature.includes("bird") || this.creature.includes("avian") || this.creature.includes("raptor");
    const isPrimate = this.creature.includes("ape") || this.creature.includes("gorilla") || this.creature.includes("primate");
    const isRobot = this.creature.includes("r1") || isGo2;
    const isCourt = this.arena === "court";
    const isRocky = this.arena === "stairs" || this.arena === "rocky";
    const isSoft = this.arena === "soft_mat";

    for (let i = 0; i < out.length; i++) {
      this.servoFreq += (this.targetServoFreq - this.servoFreq) * 0.0025;
      this.servoGain += (this.targetServoGain - this.servoGain) * 0.004;
      this.scrapeGain += (this.targetScrapeGain - this.scrapeGain) * 0.005;
      const noise = Math.random() * 2 - 1;
      this.lpState += (noise - this.lpState) * 0.16;

      // 1. Locomotion bed: R1/Go2 thermal-grit servo whine, Worm peristaltic slither + wet bubbles, Humanoid cloth/breath
      let loco = 0;
      this.servoPhase = (this.servoPhase + this.servoFreq / sr) % 1;
      this.grainPhase = (this.grainPhase + (24 * ts) / sr) % 1;
      const win = 0.5 - 0.5 * Math.cos(2 * Math.PI * this.grainPhase);
      if (isWorm) {
        const sweep = 210 + Math.min(460, this.meanVel * 58) * (0.5 + 0.5 * Math.sin(2 * Math.PI * this.grainPhase));
        loco = this.f1.process(noise, sweep * ts, 3.4, sr) * Math.min(0.24, this.meanVel * 0.035 + this.scrapeGain);
        // Stochastic wet-bubble suction pops scaled by peristaltic speed
        if (this.bubbleEnv < 0.01 && this.meanVel > 0.35 && Math.random() < (0.00018 * this.meanVel * rateScale)) {
          this.bubbleEnv = 0.35 + Math.random() * 0.4;
          this.bubbleFreq = 320 + Math.random() * 680;
        }
        if (this.bubbleEnv > 0.002) {
          loco += this.bubbleFilter.process(noise, (this.bubbleFreq + (1 - this.bubbleEnv) * 420) * ts, 7.5, sr) * this.bubbleEnv * 0.28;
          this.bubbleEnv *= decay(0.9965);
        }
      } else if (isRobot) {
        const rawServo = Math.sin(2 * Math.PI * this.servoPhase) * 0.70
          + Math.sin(4 * Math.PI * this.servoPhase) * 0.22
          + Math.sin(6 * Math.PI * this.servoPhase) * (0.08 + this.thermalNorm * 0.18);
        // #20 Soft-clip harmonic grit as motor temperature climbs
        const drive = 1.0 + this.thermalNorm * 1.4;
        loco = Math.tanh(rawServo * drive) * win * this.servoGain;
      } else {
        loco = (noise - this.lpState) * win * this.servoGain;
      }

      // Go2 rhythmic canine panting locked to exertion speed
      let pant = 0;
      if (isGo2 && this.meanVel > 0.8) {
        this.pantPhase = (this.pantPhase + ((2.8 + Math.min(2.0, this.meanVel * 0.35)) * ts) / sr) % 1;
        const pEnv = Math.pow(Math.max(0, Math.sin(Math.PI * this.pantPhase)), 2.4);
        pant = this.pantFilter.process(noise, (1180 + pEnv * 260) * ts, 2.5, sr) * pEnv * Math.min(0.085, this.meanVel * 0.013);
      }

      // 2. #17 Multi-species physical-modeling animal vocal tract & FM syrinx
      let vocal = 0;
      if (this.vocalEnv > 0.001) {
        const pitch = this.vocalPitch * ts * (0.72 + 0.40 * this.vocalEnv);
        if (isGo2) {
          // Canine growl-to-bark / yelp with dynamic 4-formant glide + chest sub-harmonic
          this.vocalPhase = (this.vocalPhase + pitch / sr) % 1;
          this.vocalSubPhase = (this.vocalSubPhase + (pitch * 0.5) / sr) % 1;
          const glottal = (2 * this.vocalPhase - 1) * 0.68 + Math.sin(2 * Math.PI * this.vocalSubPhase) * 0.18 + noise * 0.14;
          const glide = 1.0 + (1.0 - this.vocalEnv) * 0.35;
          const v = this.f1.process(glottal, 440 * glide * ts, 3.6, sr) * 0.52
            + this.f2.process(glottal, 1140 * glide * ts, 4.2, sr) * 0.32
            + this.f3.process(glottal, 2350 * ts, 5.0, sr) * 0.14
            + this.f4.process(glottal, 3400 * ts, 5.5, sr) * 0.06;
          vocal = v * this.vocalEnv * 0.56;
          this.vocalEnv *= decay(0.99935);
        } else if (isSpider) {
          // Arachnid dual-carrier FM chitin stridulation + mandibular click bursts
          this.vocalModPhase = (this.vocalModPhase + ((240 + this.instability * 140) * ts) / sr) % 1;
          const fm = Math.sin(2 * Math.PI * this.vocalModPhase) * (620 + this.vocalStrength * 340);
          this.vocalPhase = (this.vocalPhase + Math.max(220, pitch + fm) / sr) % 1;
          const clickGate = (this.grainPhase < 0.22 || (this.grainPhase > 0.48 && this.grainPhase < 0.68)) ? 1 : 0.12;
          vocal = (Math.sin(2 * Math.PI * this.vocalPhase) * 0.78 + noise * 0.22) * clickGate * this.vocalEnv * 0.27;
          this.vocalEnv *= decay(0.9991);
        } else if (isWorm) {
          // Wet resonant peristaltic suction squelch
          const squelch = this.f2.process(noise, (290 + this.vocalEnv * 940) * ts, 6.8, sr);
          vocal = squelch * this.vocalEnv * 0.45;
          this.vocalEnv *= decay(0.9992);
        } else if (isZombie) {
          // Guttural groan: sub-harmonic vocal fry + breathy low/mid/upper formants
          this.vocalPhase = (this.vocalPhase + pitch / sr) % 1;
          this.vocalSubPhase = (this.vocalSubPhase + (pitch * 0.48) / sr) % 1;
          const pulse = (this.vocalPhase < 0.28 ? 1 : -0.45) * 0.65 + (this.vocalSubPhase < 0.4 ? 0.22 : -0.22) + noise * 0.30;
          const v = this.f1.process(pulse, 330 * ts, 4.2, sr) * 0.60
            + this.f2.process(pulse, 900 * ts, 3.8, sr) * 0.32
            + this.f3.process(pulse, 1950 * ts, 4.5, sr) * 0.08;
          vocal = v * this.vocalEnv * 0.44;
          this.vocalEnv *= decay(0.99965);
        } else if (isAvian) {
          // Two-voice avian syrinx FM chirp / alarm squawk
          this.vocalModPhase = (this.vocalModPhase + (42 * ts) / sr) % 1;
          const sweep = pitch * (0.85 + 0.35 * Math.sin(2 * Math.PI * this.vocalModPhase));
          this.vocalPhase = (this.vocalPhase + sweep / sr) % 1;
          this.vocalSubPhase = (this.vocalSubPhase + (sweep * 1.498) / sr) % 1;
          vocal = (Math.sin(2 * Math.PI * this.vocalPhase) * 0.65 + Math.sin(2 * Math.PI * this.vocalSubPhase) * 0.35)
            * this.vocalEnv * 0.30;
          this.vocalEnv *= decay(0.9990);
        } else if (isPrimate) {
          // Chest-resonance primate grunt through 3 low formants
          this.vocalPhase = (this.vocalPhase + pitch / sr) % 1;
          const glottal = (2 * this.vocalPhase - 1) * 0.8 + noise * 0.2;
          vocal = (this.f1.process(glottal, 260 * ts, 3.5, sr) * 0.62
            + this.f2.process(glottal, 720 * ts, 3.8, sr) * 0.28
            + this.f3.process(glottal, 1550 * ts, 4.2, sr) * 0.10) * this.vocalEnv * 0.48;
          this.vocalEnv *= decay(0.9994);
        } else {
          // Humanoid exertion gasp / R1 pneumatic actuator recovery puff
          const puff = this.f2.process(noise, (740 + this.vocalEnv * 340) * ts, 2.6, sr) * 0.22;
          const chirp = isRobot ? Math.sin(2 * Math.PI * this.servoPhase * 2) * 0.08 : 0;
          vocal = (puff + chirp) * this.vocalEnv;
          this.vocalEnv *= decay(0.9992);
        }
      }

      // 3. 4-mode material-aware footstep modal bank + wet splash + #18 4-voice granular surface cloud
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

      let granular = 0;
      const grainEnergy = Math.min(1.0, this.slipSpeed * 1.4 + (this.modalEnv > 0.05 ? this.modalEnv * 0.6 : 0));
      if (grainEnergy > 0.04) {
        const grainRate = (isCourt ? 18 : isRocky ? 48 : isSoft ? 12 : 28) * (0.6 + grainEnergy * 1.2) * ts;
        for (let g = 0; g < 4; g++) {
          const voice = this.grains[g];
          voice.phase += grainRate / sr;
          if (voice.phase >= 1.0) {
            voice.phase -= 1.0;
            if (isCourt) {
              // Stick-slip rubber sneaker chirp on polished hardwood
              voice.freq = 2200 + Math.random() * 1450;
              voice.q = 9.5;
            } else if (isRocky) {
              // Crisp gravel / rock micro-crunch
              voice.freq = 850 + Math.random() * 2400;
              voice.q = 3.2;
            } else if (isSoft) {
              // Damped foam compression whoosh
              voice.freq = 220 + Math.random() * 340;
              voice.q = 1.6;
            } else {
              voice.freq = (900 + this.wetness * 1400) + Math.random() * 900;
              voice.q = 2.8;
            }
          }
          const hann = 0.5 - 0.5 * Math.cos(2 * Math.PI * voice.phase);
          granular += voice.band.process(noise, voice.freq * ts, voice.q, sr) * hann;
        }
        granular *= grainEnergy * (isCourt ? 0.14 : isRocky ? 0.16 : 0.11);
      }

      // 4. Slip scrape, drag-push tension whoosh, sling creak, instability/ZMP tension swell, DVR tick (#20)
      const scrape = (noise - this.lpState) * this.scrapeGain * 0.7;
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
        ? Math.sin(2 * Math.PI * this.shimmerPhase) * win * this.instability * 0.075
        : 0;
      this.tensionPhase = (this.tensionPhase + ((310 + this.fallRisk * 240) * ts) / sr) % 1;
      const zmpTension = this.fallRisk > 0.45
        ? Math.sin(2 * Math.PI * this.tensionPhase) * ((this.fallRisk - 0.45) / 0.55) * 0.055
        : 0;
      let tick = 0;
      if (this.tickEnv > 0.001) {
        this.tickPhase = (this.tickPhase + 1850 / sr) % 1;
        tick = Math.sin(2 * Math.PI * this.tickPhase) * this.tickEnv;
        this.tickEnv *= decay(0.985);
      }

      const mix = loco + pant + vocal + impact + splash + granular + scrape + dragWhoosh + sling + shimmer + zmpTension + tick;
      out[i] = Math.max(-0.88, Math.min(0.88, mix));
    }
    return true;
  }
}

registerProcessor("unite-physics-synth", UnitePhysicsSynthProcessor);
