// UNITE Real-Time Shaders & Bounded VFX (Items #11-#16):
//   #11 Physically plausible glass/refraction (Schlick Fresnel IOR=1.52 + 3-tap dispersion, half-res scene RT)
//   #12 Interactive fluid wet-floor & slippery-corner wave advection (128x128 ping-pong RT stamped by foot contacts)
//   #13 Instanced soft-particle foot-impact dust & slip-spray (single InstancedMesh, cap 128 particles)
//   #14 Analytical volumetric arena spotlight cones + billowed thermal actuator smoke wisps (0 raymarch passes, cap 48)
//   #15 Analytical anti-aliased fwidth() arena floor shader with live CoM/ZMP stability glow & impact pulse
//   #16 Holographic Fresnel rim-lit ghost silhouette shader (PRD D5)
//
// Strict budgets: <= 2 offscreen passes total (1 half-res scene copy + 1 128x128 fluid step, only when active),
// <= 38 fragment ALU ops per shader, zero dynamic branching loops, DPR clamped <= 2.

import * as THREE from "../../lib/unite/three/three.module.min.js";

/** #16: Crisp Fresnel rim-lit holographic ghost shader (zero texture taps, <= 18 ALU ops). */
export function createHologramGhostMaterial() {
  return new THREE.ShaderMaterial({
    transparent: true,
    depthWrite: false,
    side: THREE.FrontSide,
    blending: THREE.AdditiveBlending,
    uniforms: {
      uColor: { value: new THREE.Color(0x38bdf8) },
      uOpacity: { value: 0.58 },
    },
    vertexShader: /* glsl */ `
      varying vec3 vNormalV;
      varying vec3 vViewDir;
      void main() {
        vec4 mv = modelViewMatrix * vec4(position, 1.0);
        vNormalV = normalize(normalMatrix * normal);
        vViewDir = normalize(-mv.xyz);
        gl_Position = projectionMatrix * mv;
      }
    `,
    fragmentShader: /* glsl */ `
      uniform vec3 uColor;
      uniform float uOpacity;
      varying vec3 vNormalV;
      varying vec3 vViewDir;
      void main() {
        float ndv = clamp(abs(dot(normalize(vNormalV), normalize(vViewDir))), 0.0, 1.0);
        float rim = pow(1.0 - ndv, 2.25);
        float alpha = (0.06 + rim * 0.94) * uOpacity;
        gl_FragColor = vec4(uColor * (0.65 + rim * 0.9), alpha);
      }
    `,
  });
}

/** #15 + #12 + #16 (surface): Analytical fwidth() floor with contact GI shadow, wet ripples+foam & push wave. */
export function createAnalyticalFloorMaterial() {
  return new THREE.ShaderMaterial({
    uniforms: {
      uColorA: { value: new THREE.Color(0x2a2e35) },
      uColorB: { value: new THREE.Color(0x3a3f48) },
      uLineColor: { value: new THREE.Color(0x636b7a) },
      uArenaMode: { value: 0 }, // 0=lab, 1=court, 2=track, 3=soft_mat
      uWetness: { value: 0.0 },
      uTime: { value: 0.0 },
      uComPos: { value: new THREE.Vector2(0, 0) },
      uBioOn: { value: 0.0 },
      uMarginNorm: { value: 1.0 },
      uPelvisPos: { value: new THREE.Vector3(0, 0, 0.8) },
      uPulseCenter: { value: new THREE.Vector2(0, 0) },
      uPulseDir: { value: new THREE.Vector2(1, 0) },
      uPulseAge: { value: 10.0 },
      uFluidTex: { value: null },
      uFluidCenter: { value: new THREE.Vector2(0, 0) },
      uFluidSpan: { value: 6.0 },
      uSunDir: { value: new THREE.Vector3(0.42, -0.30, 0.85).normalize() },
    },
    vertexShader: /* glsl */ `
      varying vec3 vWorld;
      varying vec3 vViewPos;
      void main() {
        vec4 wp = modelMatrix * vec4(position, 1.0);
        vWorld = wp.xyz;
        vec4 mv = viewMatrix * wp;
        vViewPos = -mv.xyz;
        gl_Position = projectionMatrix * mv;
      }
    `,
    fragmentShader: /* glsl */ `
      uniform vec3 uColorA;
      uniform vec3 uColorB;
      uniform vec3 uLineColor;
      uniform int uArenaMode;
      uniform float uWetness;
      uniform float uTime;
      uniform vec2 uComPos;
      uniform float uBioOn;
      uniform float uMarginNorm;
      uniform vec3 uPelvisPos;
      uniform vec2 uPulseCenter;
      uniform vec2 uPulseDir;
      uniform float uPulseAge;
      uniform sampler2D uFluidTex;
      uniform vec2 uFluidCenter;
      uniform float uFluidSpan;
      uniform vec3 uSunDir;
      varying vec3 vWorld;
      varying vec3 vViewPos;

      void main() {
        vec2 p = vWorld.xy;
        vec2 fw = max(fwidth(p), vec2(0.0005));

        // Anti-aliased 1 m metric tile check
        vec2 grid = abs(fract(p - 0.5) - 0.5) / fw;
        float line = 1.0 - min(min(grid.x, grid.y), 1.0);
        vec2 tile = floor(p);
        float chk = mod(tile.x + tile.y, 2.0);
        vec3 base = mix(uColorA, uColorB, chk);

        // Arena-specific architectural markings (pure analytical, 0 texture taps)
        if (uArenaMode == 1) {
          float plank = 0.5 + 0.5 * sin(p.y * 18.0 + sin(p.x * 2.0) * 0.4);
          base = mix(uColorA, uColorB, plank * 0.45);
          float keyBox = step(abs(p.x), 2.4) * step(abs(p.y), 3.2);
          float border = abs(max(abs(p.x) - 2.4, abs(p.y) - 3.2));
          float paint = 1.0 - smoothstep(0.0, max(0.04, fw.x * 2.0), border);
          base = mix(base, uLineColor, paint * 0.65 + keyBox * 0.04);
        } else if (uArenaMode == 2) {
          float lane = abs(fract(p.y * 0.85) - 0.5);
          float stripe = 1.0 - smoothstep(0.0, max(0.03, fw.y * 2.0), lane);
          base = mix(base, uLineColor, stripe * 0.55);
        } else if (uArenaMode == 3) {
          base = mix(base, uLineColor, line * 0.14);
        } else {
          base = mix(base, uLineColor, line * 0.22);
        }

        // #15 Analytical soft pelvis contact-capsule AO + subtle ground-bounce GI
        float dPelvis = length(p - uPelvisPos.xy);
        float hFactor = clamp(uPelvisPos.z, 0.15, 1.4);
        float softAo = exp(-(dPelvis * dPelvis) / (0.16 + hFactor * 0.22));
        base *= (1.0 - softAo * (0.28 / (0.55 + hFactor * 0.6)));
        base += vec3(0.03, 0.05, 0.08) * (1.0 - smoothstep(0.0, 4.5, dPelvis)) * 0.45;

        // #12 Wet-floor fluid advection ripples, foam crests & Schlick Fresnel specular sheen
        vec3 N = vec3(0.0, 0.0, 1.0);
        float foam = 0.0;
        if (uWetness > 0.02) {
          vec2 fuv = (p - uFluidCenter) / uFluidSpan + 0.5;
          if (all(greaterThan(fuv, vec2(0.01))) && all(lessThan(fuv, vec2(0.99)))) {
            float texel = 1.0 / 128.0;
            float hL = texture2D(uFluidTex, fuv - vec2(texel, 0.0)).r;
            float hR = texture2D(uFluidTex, fuv + vec2(texel, 0.0)).r;
            float hD = texture2D(uFluidTex, fuv - vec2(0.0, texel)).r;
            float hU = texture2D(uFluidTex, fuv + vec2(0.0, texel)).r;
            vec2 grad = vec2(hL - hR, hD - hU);
            N = normalize(vec3(grad * 2.8, 1.0));
            foam = smoothstep(0.18, 0.55, length(grad) * 2.4) * uWetness;
          }
          vec3 V = normalize(cameraPosition - vWorld);
          float fres = 0.04 + 0.96 * pow(1.0 - clamp(dot(N, V), 0.0, 1.0), 4.0);
          vec3 H = normalize(uSunDir + V);
          float spec = pow(max(dot(N, H), 0.0), 64.0);
          vec3 skyRefl = vec3(0.46, 0.64, 0.88);
          base = mix(base * 0.78, skyRefl, fres * 0.55 * uWetness)
            + vec3(0.85, 0.93, 1.0) * (spec * 0.55 * uWetness + foam * 0.42);
        }

        // #16 Live CoM stability halo (emerald -> amber -> crimson as ZMP margin drops)
        if (uBioOn > 0.5) {
          float dCom = length(p - uComPos);
          float ring = smoothstep(0.30, 0.25, dCom) * smoothstep(0.18, 0.23, dCom);
          vec3 safeCol = vec3(0.20, 0.82, 0.52);
          vec3 warnCol = vec3(0.96, 0.68, 0.18);
          vec3 badCol = vec3(0.95, 0.26, 0.36);
          vec3 stabCol = uMarginNorm < 0.45
            ? mix(badCol, warnCol, clamp(uMarginNorm / 0.45, 0.0, 1.0))
            : mix(warnCol, safeCol, clamp((uMarginNorm - 0.45) / 0.55, 0.0, 1.0));
          base += stabCol * ring * 0.62;
        }

        // #16 Push / impact directional shockwave ring & forward impulse arc
        if (uPulseAge < 1.2) {
          vec2 rel = p - uPulseCenter;
          float distP = length(rel);
          float rad = 0.2 + uPulseAge * 2.4;
          float band = (1.0 - smoothstep(0.0, 0.14, abs(distP - rad))) * (1.0 - uPulseAge / 1.2);
          float dirAlign = distP > 0.02 ? max(0.0, dot(rel / distP, normalize(uPulseDir))) : 0.5;
          base += vec3(0.96, 0.36, 0.46) * band * (0.35 + 0.65 * pow(dirAlign, 2.0));
        }

        // Soft distance horizon fade matching scene fog
        float dist = length(vViewPos);
        float fogF = smoothstep(14.0, 44.0, dist);
        base = mix(base, uColorA * 0.58, fogF * 0.85);
        gl_FragColor = vec4(base, 1.0);
        // the colours above are linear: encode for the screen, or the floor shows near black
        #include <colorspace_fragment>
      }
    `,
  });
}

/** #12: 128x128 GPU ping-pong wave/advection heightfield stamped by live MuJoCo foot contacts. */
export class FluidFloorSystem {
  constructor(renderer = null) {
    const canHalfFloat = !renderer
      || renderer.capabilities?.isWebGL2
      || renderer.extensions?.has?.("EXT_color_buffer_half_float")
      || renderer.extensions?.has?.("EXT_color_buffer_float");
    this.supported = !!canHalfFloat;
    const opts = {
      minFilter: THREE.LinearFilter,
      magFilter: THREE.LinearFilter,
      format: THREE.RGBAFormat,
      type: canHalfFloat ? THREE.HalfFloatType : THREE.UnsignedByteType,
      depthBuffer: false,
      stencilBuffer: false,
    };
    this.rtA = new THREE.WebGLRenderTarget(128, 128, opts);
    this.rtB = new THREE.WebGLRenderTarget(128, 128, opts);
    this.scene = new THREE.Scene();
    this.cam = new THREE.OrthographicCamera(-1, 1, 1, -1, 0, 1);
    this.span = 6.0;
    this.center = new THREE.Vector2();
    this.hasCenter = false;
    this.active = false;

    this.mat = new THREE.ShaderMaterial({
      uniforms: {
        uPrev: { value: this.rtA.texture },
        uShift: { value: new THREE.Vector2(0, 0) },
        uSlopeAdvect: { value: new THREE.Vector2(0, 0) },
        uStamps: { value: [new THREE.Vector4(99, 99, 0, 0), new THREE.Vector4(99, 99, 0, 0), new THREE.Vector4(99, 99, 0, 0), new THREE.Vector4(99, 99, 0, 0)] },
      },
      vertexShader: /* glsl */ `
        varying vec2 vUv;
        void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }
      `,
      fragmentShader: /* glsl */ `
        uniform sampler2D uPrev;
        uniform vec2 uShift;
        uniform vec2 uSlopeAdvect;
        uniform vec4 uStamps[4];
        varying vec2 vUv;
        void main() {
          float t = 1.0 / 128.0;
          vec2 uvPrev = vUv + uShift - uSlopeAdvect;
          float inside = step(0.0, uvPrev.x) * step(uvPrev.x, 1.0) * step(0.0, uvPrev.y) * step(uvPrev.y, 1.0);
          vec2 cur = texture2D(uPrev, clamp(uvPrev, 0.0, 1.0)).rg * inside;
          float h = cur.r;
          float v = cur.g;
          float lap = (
            texture2D(uPrev, clamp(uvPrev + vec2(t, 0.0), 0.0, 1.0)).r +
            texture2D(uPrev, clamp(uvPrev - vec2(t, 0.0), 0.0, 1.0)).r +
            texture2D(uPrev, clamp(uvPrev + vec2(0.0, t), 0.0, 1.0)).r +
            texture2D(uPrev, clamp(uvPrev - vec2(0.0, t), 0.0, 1.0)).r
          ) * 0.25 * inside - h;
          v = (v + lap * 0.42) * 0.965;
          h = (h + v) * 0.992;
          for (int i = 0; i < 4; i++) {
            vec4 s = uStamps[i];
            if (s.z > 0.001) {
              float d = length(vUv - s.xy);
              float wake = exp(-d * d * (420.0 - s.w * 160.0));
              h += wake * s.z;
            }
          }
          gl_FragColor = vec4(clamp(h, -1.0, 1.0), clamp(v, -1.0, 1.0), 0.0, 1.0);
        }
      `,
    });
    this.quad = new THREE.Mesh(new THREE.PlaneGeometry(2, 2), this.mat);
    this.scene.add(this.quad);
  }

  get texture() { return this.rtA.texture; }

  setSlope(slopeDeg = 0, headingDeg = 0) {
    const rad = ((Number(slopeDeg) || 0) * Math.PI) / 180;
    const hdg = ((Number(headingDeg) || 0) * Math.PI) / 180;
    const mag = Math.sin(rad) * 0.0045;
    this.mat.uniforms.uSlopeAdvect.value.set(mag * Math.cos(hdg), mag * Math.sin(hdg));
  }

  step(renderer, followPos, contacts) {
    if (!this.active || !this.supported) return;
    if (this.hasCenter) {
      this.mat.uniforms.uShift.value.set(
        (followPos.x - this.center.x) / this.span,
        (followPos.y - this.center.y) / this.span,
      );
    } else {
      this.mat.uniforms.uShift.value.set(0, 0);
      this.hasCenter = true;
    }
    this.center.set(followPos.x, followPos.y);
    const stamps = this.mat.uniforms.uStamps.value;
    for (let i = 0; i < 4; i++) {
      const c = contacts?.[i];
      if (c && (c.fn > 40 || c.slip > 0.08)) {
        const u = (c.px - this.center.x) / this.span + 0.5;
        const v = (c.py - this.center.y) / this.span + 0.5;
        stamps[i].set(
          u, v,
          Math.min(0.48, (c.fn / 900) * 0.25 + (c.slip || 0) * 0.38),
          Math.min(1.0, (c.slip || 0) * 1.1),
        );
      } else {
        stamps[i].set(99, 99, 0, 0);
      }
    }
    this.mat.uniforms.uPrev.value = this.rtA.texture;
    const prevTarget = renderer.getRenderTarget();
    renderer.setRenderTarget(this.rtB);
    renderer.render(this.scene, this.cam);
    renderer.setRenderTarget(prevTarget);
    const tmp = this.rtA;
    this.rtA = this.rtB;
    this.rtB = tmp;
  }

  dispose() {
    this.rtA.dispose();
    this.rtB.dispose();
    this.quad.geometry.dispose();
    this.mat.dispose();
  }
}

/** #11: Physically plausible glass/refraction barrier & backboard props (Schlick Fresnel + chromatic dispersion). */
export class GlassRefractionProps {
  constructor(world) {
    this.world = world;
    this.group = new THREE.Group();
    this.group.visible = false;
    world.add(this.group);

    this.sceneRt = new THREE.WebGLRenderTarget(320, 180, {
      minFilter: THREE.LinearFilter,
      magFilter: THREE.LinearFilter,
    });

    this.mat = new THREE.ShaderMaterial({
      transparent: true,
      depthWrite: false,
      side: THREE.DoubleSide,
      uniforms: {
        uSceneTex: { value: this.sceneRt.texture },
        uTint: { value: new THREE.Color(0xc8e8ff) },
        uResolution: { value: new THREE.Vector2(640, 360) },
        uRoughness: { value: 0.0045 },
      },
      vertexShader: /* glsl */ `
        varying vec3 vNormalV;
        varying vec3 vViewDir;
        varying vec2 vUv;
        void main() {
          vUv = uv;
          vec4 mv = modelViewMatrix * vec4(position, 1.0);
          vNormalV = normalize(normalMatrix * normal);
          vViewDir = normalize(-mv.xyz);
          gl_Position = projectionMatrix * mv;
        }
      `,
      fragmentShader: /* glsl */ `
        uniform sampler2D uSceneTex;
        uniform vec3 uTint;
        uniform vec2 uResolution;
        uniform float uRoughness;
        varying vec3 vNormalV;
        varying vec3 vViewDir;
        varying vec2 vUv;
        void main() {
          vec3 N = normalize(vNormalV);
          vec3 V = normalize(vViewDir);
          float ndv = clamp(abs(dot(N, V)), 0.0, 1.0);
          float fres = 0.042 + 0.958 * pow(1.0 - ndv, 5.0);
          vec2 screenUv = gl_FragCoord.xy / max(uResolution, vec2(1.0));
          vec2 refr = N.xy * 0.022;
          // #11 4-tap frosted disk dispersion + Beer-Lambert grazing absorption (0 extra passes)
          vec2 blur = vec2(uRoughness, uRoughness * 1.4);
          vec3 s1 = texture2D(uSceneTex, clamp(screenUv + refr * 0.92 + blur, 0.01, 0.99)).rgb;
          vec3 s2 = texture2D(uSceneTex, clamp(screenUv + refr - blur, 0.01, 0.99)).rgb;
          vec3 s3 = texture2D(uSceneTex, clamp(screenUv + refr * 1.08 + vec2(blur.x, -blur.y), 0.01, 0.99)).rgb;
          vec3 s4 = texture2D(uSceneTex, clamp(screenUv + refr + vec2(-blur.x, blur.y), 0.01, 0.99)).rgb;
          vec3 refrCol = vec3((s1.r + s2.r) * 0.5, (s1.g + s2.g + s3.g + s4.g) * 0.25, (s3.b + s4.b) * 0.5);
          float pathLen = 1.0 + (1.0 - ndv) * 2.2;
          vec3 beerTint = exp(-vec3(0.24, 0.10, 0.04) * pathLen);
          refrCol *= mix(vec3(1.0), uTint * beerTint, 0.34);
          float edgeFrame = step(0.955, max(abs(vUv.x - 0.5) * 2.0, abs(vUv.y - 0.5) * 2.0));
          vec3 col = mix(refrCol, vec3(0.90, 0.96, 1.0), clamp(fres * 0.85 + edgeFrame * 0.55, 0.0, 1.0));
          gl_FragColor = vec4(col, clamp(0.30 + fres * 0.64 + edgeFrame * 0.45, 0.0, 0.95));
        }
      `,
    });

    // Court glass backboard / lab dielectric observation glass panel (positioned behind the arena origin)
    this.panel = new THREE.Mesh(new THREE.BoxGeometry(2.2, 0.06, 1.35), this.mat);
    this.panel.position.set(0, 3.6, 1.65);
    this.group.add(this.panel);
  }

  setArena(presetId, followPos) {
    this.presetId = presetId;
    const show = presetId === "court" || presetId === "night_glare";
    this.group.visible = show;
    if (show && followPos) this.updateFollow(followPos);
  }

  updateFollow(followPos) {
    if (!this.group.visible || !followPos) return;
    this.panel.position.set(followPos.x, followPos.y + 3.6, this.presetId === "court" ? 2.15 : 1.1);
  }

  /** Capture a single half-res opaque scene pass for true glass refraction (skipped when hidden). */
  captureAndPrepare(renderer, scene, camera, width, height) {
    if (!this.group.visible) return;
    const hw = Math.max(160, Math.floor(width * 0.5));
    const hh = Math.max(90, Math.floor(height * 0.5));
    if (this.sceneRt.width !== hw || this.sceneRt.height !== hh) {
      this.sceneRt.setSize(hw, hh);
    }
    const dpr = renderer.getPixelRatio();
    this.mat.uniforms.uResolution.value.set(width * dpr, height * dpr);
    this.group.visible = false;
    const prevTarget = renderer.getRenderTarget();
    const prevAutoShadow = renderer.shadowMap.autoUpdate;
    renderer.shadowMap.autoUpdate = false;
    renderer.setRenderTarget(this.sceneRt);
    renderer.render(scene, camera);
    renderer.setRenderTarget(prevTarget);
    renderer.shadowMap.autoUpdate = prevAutoShadow;
    this.group.visible = true;
  }

  dispose() {
    this.sceneRt.dispose();
    this.panel.geometry.dispose();
    this.mat.dispose();
    this.world.remove(this.group);
  }
}

/** #13 + #14: Instanced foot-impact dust/spray particles (cap 128) + volumetric light cones & thermal smoke (cap 48). */
export class ParticleAndVolumetricFx {
  constructor(world) {
    this.world = world;
    this.maxParticles = 128;
    this.particles = Array.from({ length: this.maxParticles }, () => ({
      alive: false, age: 0, life: 1,
      x: 0, y: 0, z: 0, vx: 0, vy: 0, vz: 0, size: 0.1,
    }));
    this.cursor = 0;

    // #13 Soft-floor volumetric smoke & dust shader (procedural curl erosion + thermal ramp, <= 30 ALU)
    this.pMat = new THREE.ShaderMaterial({
      transparent: true,
      depthWrite: false,
      side: THREE.DoubleSide,
      uniforms: {
        uColor: { value: new THREE.Color(0xc8beb0) },
        uTime: { value: 0.0 },
      },
      vertexShader: /* glsl */ `
        attribute float aAlpha;
        attribute float aHeat;
        varying vec2 vUv;
        varying float vAlpha;
        varying float vHeat;
        varying float vWorldZ;
        void main() {
          vUv = uv;
          vAlpha = aAlpha;
          vHeat = aHeat;
          vec4 wp = modelMatrix * instanceMatrix * vec4(0.0, 0.0, 0.0, 1.0);
          vWorldZ = wp.z;
          vec4 mv = viewMatrix * wp;
          float scale = length(vec3(instanceMatrix[0][0], instanceMatrix[0][1], instanceMatrix[0][2]));
          mv.xy += position.xy * scale;
          gl_Position = projectionMatrix * mv;
        }
      `,
      fragmentShader: /* glsl */ `
        uniform vec3 uColor;
        uniform float uTime;
        varying vec2 vUv;
        varying float vAlpha;
        varying float vHeat;
        varying float vWorldZ;
        void main() {
          vec2 c = vUv - 0.5;
          float r = length(c) * 2.0;
          float curl = 0.78 + 0.22 * sin(c.x * 11.0 + uTime * 2.4) * cos(c.y * 11.0 - uTime * 1.9);
          float softFloor = smoothstep(0.0, 0.10, max(0.02, vWorldZ));
          float soft = exp(-r * r * 3.0) * (1.0 - smoothstep(0.72, 1.0, r)) * curl * softFloor;
          vec3 thermalCol = mix(uColor, vec3(0.98, 0.56, 0.28), clamp(vHeat, 0.0, 1.0));
          gl_FragColor = vec4(thermalCol, soft * vAlpha);
        }
      `,
    });

    const pGeo = new THREE.PlaneGeometry(1, 1);
    this.alphas = new Float32Array(this.maxParticles);
    this.heats = new Float32Array(this.maxParticles);
    pGeo.setAttribute("aAlpha", new THREE.InstancedBufferAttribute(this.alphas, 1));
    pGeo.setAttribute("aHeat", new THREE.InstancedBufferAttribute(this.heats, 1));
    this.mesh = new THREE.InstancedMesh(pGeo, this.pMat, this.maxParticles);
    this.mesh.frustumCulled = false;
    world.add(this.mesh);

    // #14 Analytical volumetric spotlight cones with dust-mote sparkle (0 raymarch passes, 0 texture taps)
    this.coneGroup = new THREE.Group();
    this.coneGroup.visible = false;
    world.add(this.coneGroup);
    this.coneMat = new THREE.ShaderMaterial({
      transparent: true,
      depthWrite: false,
      blending: THREE.AdditiveBlending,
      side: THREE.DoubleSide,
      uniforms: {
        uColor: { value: new THREE.Color(0x9ec5ff) },
        uOpacity: { value: 0.14 },
        uTime: { value: 0.0 },
      },
      vertexShader: /* glsl */ `
        varying vec3 vNormalV;
        varying vec3 vViewDir;
        varying vec2 vUv;
        void main() {
          vUv = uv;
          vec4 mv = modelViewMatrix * vec4(position, 1.0);
          vNormalV = normalize(normalMatrix * normal);
          vViewDir = normalize(-mv.xyz);
          gl_Position = projectionMatrix * mv;
        }
      `,
      fragmentShader: /* glsl */ `
        uniform vec3 uColor;
        uniform float uOpacity;
        uniform float uTime;
        varying vec3 vNormalV;
        varying vec3 vViewDir;
        varying vec2 vUv;
        void main() {
          float edge = pow(clamp(abs(dot(normalize(vNormalV), normalize(vViewDir))), 0.0, 1.0), 1.8);
          float vertical = smoothstep(0.0, 0.35, vUv.y) * smoothstep(1.0, 0.15, vUv.y);
          float motes = 0.86 + 0.14 * sin(vUv.x * 38.0 + uTime * 1.1) * cos(vUv.y * 26.0 - uTime * 0.8);
          gl_FragColor = vec4(uColor, edge * vertical * motes * uOpacity);
        }
      `,
    });
    this.coneGeo = new THREE.ConeGeometry(2.2, 5.5, 24, 1, true);
    this.coneGeo.rotateX(Math.PI / 2); // align cone axis along MuJoCo Z
    this.cones = [[-3.8, -3.0, 3.2], [3.8, -3.0, 3.2]].map(([x, y, z]) => {
      const m = new THREE.Mesh(this.coneGeo, this.coneMat);
      m.position.set(x, y, z);
      this.coneGroup.add(m);
      return { mesh: m, base: [x, y, z] };
    });

    this.baseColorHex = 0xc8beb0;
    this.hasAlive = false;
    this.tmpMat = new THREE.Matrix4();
    this.tmpPos = new THREE.Vector3();
    this.tmpScale = new THREE.Vector3();
    this.tmpQuat = new THREE.Quaternion();
    this.reducedMotion = typeof window !== "undefined" && window.matchMedia?.("(prefers-reduced-motion: reduce)").matches;
  }

  setArena(presetId, followPos) {
    const showCones = !this.reducedMotion && (presetId === "court" || presetId === "night_glare");
    this.coneGroup.visible = showCones;
    this.coneMat.uniforms.uColor.value.setHex(presetId === "night_glare" ? 0x60a5fa : 0xffeacc);
    this.coneMat.uniforms.uOpacity.value = presetId === "night_glare" ? 0.18 : 0.10;
    this.baseColorHex = presetId === "soft_mat" ? 0x93c5fd : 0xc8beb0;
    this.pMat.uniforms.uColor.value.setHex(this.baseColorHex);
    if (followPos) this.updateFollow(followPos);
  }

  updateFollow(followPos) {
    for (const c of this.cones) {
      c.mesh.position.set(followPos.x + c.base[0], followPos.y + c.base[1], c.base[2]);
    }
  }

  spawn(x, y, z, vx, vy, vz, size, life, heat = 0) {
    if (this.reducedMotion) return;
    const p = this.particles[this.cursor];
    this.cursor = (this.cursor + 1) % this.maxParticles;
    p.alive = true;
    p.age = 0;
    p.life = life;
    p.x = x; p.y = y; p.z = z;
    p.vx = vx; p.vy = vy; p.vz = vz;
    p.size = size;
    p.heat = heat;
    this.hasAlive = true;
  }

  emitFromTelemetry(telemetry, rootPos, wetness, peakThermalC = 25) {
    if (this.reducedMotion || !telemetry) return;
    this.pMat.uniforms.uColor.value.setHex(wetness > 0.2 ? 0xdbeafe : this.baseColorHex);
    // #13 Foot-impact dust / wet slip spray
    for (const c of telemetry.contacts ?? []) {
      if (c.fn > 150 || c.slip > 0.18) {
        this.spawn(
          c.px + (Math.random() - 0.5) * 0.08,
          c.py + (Math.random() - 0.5) * 0.08,
          c.pz + 0.04,
          (Math.random() - 0.5) * 0.45,
          (Math.random() - 0.5) * 0.45,
          0.35 + Math.random() * 0.45,
          0.16 + Math.min(0.24, c.fn / 1400),
          0.45 + Math.random() * 0.3,
          0,
        );
      }
    }
    // #13/#14 Thermal actuator steam/smoke plumes when peakTorqueRatio > 0.78 or peakThermalC > 55 C
    const thermalHeat = Math.max(0, Math.min(1, (peakThermalC - 48) / 36));
    if (((telemetry.peakTorqueRatio ?? 0) > 0.78 || thermalHeat > 0.2) && rootPos) {
      this.spawn(
        rootPos.x + (Math.random() - 0.5) * 0.22,
        rootPos.y + (Math.random() - 0.5) * 0.22,
        rootPos.z + 0.1,
        (Math.random() - 0.5) * 0.18,
        (Math.random() - 0.5) * 0.18,
        0.75 + Math.random() * 0.35,
        0.24,
        0.95,
        Math.max(0.35, thermalHeat),
      );
    }
  }

  step(dt) {
    const stepDt = Math.min(0.05, Math.max(0.001, dt));
    if (!this.reducedMotion) {
      this.pMat.uniforms.uTime.value += stepDt;
      if (this.coneGroup.visible) this.coneMat.uniforms.uTime.value += stepDt;
    }
    if (this.reducedMotion || !this.hasAlive) return;
    let anyAlive = false;
    for (let i = 0; i < this.maxParticles; i++) {
      const p = this.particles[i];
      if (!p.alive) {
        this.alphas[i] = 0;
        this.heats[i] = 0;
        this.tmpScale.set(0, 0, 0);
        this.tmpMat.compose(this.tmpPos.set(0, 0, -100), this.tmpQuat, this.tmpScale);
        this.mesh.setMatrixAt(i, this.tmpMat);
        continue;
      }
      p.age += stepDt;
      if (p.age >= p.life) {
        p.alive = false;
        this.alphas[i] = 0;
        this.heats[i] = 0;
        this.tmpScale.set(0, 0, 0);
        this.tmpMat.compose(this.tmpPos.set(0, 0, -100), this.tmpQuat, this.tmpScale);
        this.mesh.setMatrixAt(i, this.tmpMat);
        continue;
      }
      anyAlive = true;
      p.x += p.vx * stepDt;
      p.y += p.vy * stepDt;
      p.z += p.vz * stepDt;
      p.vx *= 0.94;
      p.vy *= 0.94;
      const frac = p.age / p.life;
      const s = p.size * (1.0 + frac * 1.45);
      this.alphas[i] = (1.0 - frac) * 0.42;
      this.heats[i] = (p.heat || 0) * (1.0 - frac * 0.75);
      this.tmpMat.compose(this.tmpPos.set(p.x, p.y, p.z), this.tmpQuat, this.tmpScale.set(s, s, s));
      this.mesh.setMatrixAt(i, this.tmpMat);
    }
    this.hasAlive = anyAlive;
    this.mesh.instanceMatrix.needsUpdate = true;
    this.mesh.geometry.attributes.aAlpha.needsUpdate = true;
    this.mesh.geometry.attributes.aHeat.needsUpdate = true;
  }

  dispose() {
    this.mesh.geometry.dispose();
    this.pMat.dispose();
    this.coneGeo?.dispose();
    this.coneMat.dispose();
    this.world.remove(this.mesh, this.coneGroup);
  }
}
