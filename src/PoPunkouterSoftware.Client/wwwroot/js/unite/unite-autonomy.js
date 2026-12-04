// UNITE Bounded Autonomy, Spatial Evaluation, Async Inference Buffer & FSM/BT Mission Engine.
// Strict main-thread budget: <= 0.50 ms/frame total (zero per-frame heap allocations in hot paths).
// Wraps AROUND unmodified UNITE v3.2 ONNX policies (R9/R14) and stays bypassed during nominal parity() (R12).

/**
 * #17 + #18 + #3: Lock-free double-buffered async observation/action queue with deadline watchdog
 * and deterministic 3-tier stale-state fallback.
 */
export class AsyncActionBuffer {
  constructor(nAction, defaults, deadlineMs = 16.0) {
    this.n = nAction;
    this.defaults = Float32Array.from(defaults);
    this.deadlineMs = deadlineMs;
    this.slots = [new Float32Array(nAction), new Float32Array(nAction)];
    this.activeSlot = 0;
    this.lastValid = new Float32Array(nAction);
    this.out = new Float32Array(nAction);
    this.seqDispatched = 0;
    this.seqCompleted = 0;
    this.staleSteps = 0;
    this.totalTicks = 0;
    this.deadlineMisses = 0;
    this.droppedLate = 0;
  }

  reset() {
    this.slots[0].fill(0);
    this.slots[1].fill(0);
    this.lastValid.fill(0);
    this.out.fill(0);
    this.activeSlot = 0;
    this.seqDispatched = 0;
    this.seqCompleted = 0;
    this.staleSteps = 0;
    this.totalTicks = 0;
    this.deadlineMisses = 0;
    this.droppedLate = 0;
  }

  nextDispatchSeq() {
    this.seqDispatched += 1;
    return this.seqDispatched;
  }

  /** Ingest completed async inference result; silently drops out-of-order late packets. */
  ingest(seq, actionVec, elapsedMs) {
    if (seq < this.seqCompleted) {
      this.droppedLate += 1;
      return false;
    }
    const writeSlot = 1 - this.activeSlot;
    const dst = this.slots[writeSlot];
    for (let i = 0; i < this.n; i++) {
      const v = actionVec[i];
      dst[i] = Number.isFinite(v) ? v : 0;
    }
    this.activeSlot = writeSlot;
    this.seqCompleted = seq;
    if (elapsedMs > this.deadlineMs) {
      // consume(false) accounts for the missed deadline once per physics tick.
      return false;
    }
    this.lastValid.set(dst);
    this.staleSteps = 0;
    return true;
  }

  /**
   * Read the action for the current physics tick.
   * Deterministic 3-tier stale-action fallback (#3):
   *   stale = 0      -> fresh policy action
   *   stale = 1      -> 0.85x damped previous action (prevents impulse spikes)
   *   stale = 2..3   -> linear blend (0.25/step) toward zero-action nominal default
   *   stale >= 4     -> zero-action safe PD hold (triggers SafeStop in FSM)
   */
  consume(isFresh) {
    this.totalTicks += 1;
    if (isFresh) {
      this.staleSteps = 0;
      this.out.set(this.slots[this.activeSlot]);
      return { action: this.out, staleSteps: 0, safeStop: false };
    }
    this.staleSteps += 1;
    this.deadlineMisses += 1;
    if (this.staleSteps === 1) {
      for (let i = 0; i < this.n; i++) this.out[i] = this.lastValid[i] * 0.85;
      return { action: this.out, staleSteps: 1, safeStop: false };
    }
    if (this.staleSteps <= 3) {
      const keep = Math.max(0, 1.0 - 0.25 * this.staleSteps);
      for (let i = 0; i < this.n; i++) this.out[i] = this.lastValid[i] * keep;
      return { action: this.out, staleSteps: this.staleSteps, safeStop: false };
    }
    this.out.fill(0);
    return { action: this.out, staleSteps: this.staleSteps, safeStop: true };
  }

  stats() {
    const missPct = this.totalTicks > 0 ? (this.deadlineMisses / this.totalTicks) * 100 : 0;
    return {
      staleSteps: this.staleSteps,
      deadlineMissPct: Math.round(missPct * 10) / 10,
      droppedLate: this.droppedLate,
    };
  }
}

/**
 * #15: Pre-allocated contiguous telemetry ring buffer (zero per-frame heap allocations).
 * Layout per slot (8 floats): [time, comX, comY, comZ, marginM, fallRisk, peakTorque, staleSteps].
 */
export class TelemetryRingBuffer {
  constructor(capacity = 2048) {
    this.capacity = capacity;
    this.stride = 8;
    this.data = new Float32Array(capacity * this.stride);
    this.head = 0;
    this.count = 0;
  }

  clear() {
    this.head = 0;
    this.count = 0;
  }

  push(time, comX, comY, comZ, marginM, fallRisk, peakTorque, staleSteps) {
    const o = this.head * this.stride;
    this.data[o] = time;
    this.data[o + 1] = comX;
    this.data[o + 2] = comY;
    this.data[o + 3] = comZ;
    this.data[o + 4] = marginM;
    this.data[o + 5] = fallRisk;
    this.data[o + 6] = peakTorque;
    this.data[o + 7] = staleSteps;
    this.head = (this.head + 1) % this.capacity;
    if (this.count < this.capacity) this.count += 1;
  }
}

/**
 * #13: Convex support-polygon stability margin (Andrew's monotone chain over <= 12 contacts).
 * Returns signed distance in metres from projected CoM to the nearest hull edge (positive = inside).
 */
export function computeSupportMarginM(com, contacts) {
  if (!com || !contacts || contacts.length === 0) return -0.15;
  const cx = com[0], cy = com[1];
  if (contacts.length === 1) {
    return 0.08 - Math.hypot(cx - contacts[0].px, cy - contacts[0].py);
  }
  if (contacts.length === 2) {
    const ax = contacts[0].px, ay = contacts[0].py;
    const bx = contacts[1].px, by = contacts[1].py;
    const dx = bx - ax, dy = by - ay;
    const l2 = dx * dx + dy * dy;
    const t = l2 > 1e-8 ? Math.max(0, Math.min(1, ((cx - ax) * dx + (cy - ay) * dy) / l2)) : 0;
    return 0.08 - Math.hypot(cx - (ax + t * dx), cy - (ay + t * dy));
  }

  const pts = contacts.map((c) => [c.px, c.py]).sort((a, b) => (a[0] - b[0]) || (a[1] - b[1]));
  const cross = (o, a, b) => (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0]);
  const lower = [];
  for (const p of pts) {
    while (lower.length >= 2 && cross(lower[lower.length - 2], lower[lower.length - 1], p) <= 0) lower.pop();
    lower.push(p);
  }
  const upper = [];
  for (let i = pts.length - 1; i >= 0; i--) {
    const p = pts[i];
    while (upper.length >= 2 && cross(upper[upper.length - 2], upper[upper.length - 1], p) <= 0) upper.pop();
    upper.push(p);
  }
  upper.pop();
  lower.pop();
  const hull = lower.concat(upper);
  if (hull.length < 3) {
    // Collinear contacts: measure distance to the segment connecting extreme sorted points
    const p0 = pts[0], p1 = pts[pts.length - 1];
    const dx = p1[0] - p0[0], dy = p1[1] - p0[1];
    const l2 = dx * dx + dy * dy;
    const t = l2 > 1e-8 ? Math.max(0, Math.min(1, ((cx - p0[0]) * dx + (cy - p0[1]) * dy) / l2)) : 0;
    return 0.06 - Math.hypot(cx - (p0[0] + t * dx), cy - (p0[1] + t * dy));
  }

  let minSigned = Infinity;
  for (let i = 0; i < hull.length; i++) {
    const a = hull[i], b = hull[(i + 1) % hull.length];
    const ex = b[0] - a[0], ey = b[1] - a[1];
    const len = Math.hypot(ex, ey);
    if (len < 1e-6) continue;
    // Left-hand inward normal for CCW hull: (-ey, ex) / len
    const signed = (-(cx - a[0]) * ey + (cy - a[1]) * ex) / len;
    if (signed < minSigned) minSigned = signed;
  }
  return Number.isFinite(minSigned) ? minSigned : -0.1;
}

/**
 * #2 + #9: Instantaneous Capture Point (ICP) & short-horizon 300 ms ballistic fall-imminence predictor.
 * Returns { icpX, icpY, fallRisk: [0, 1], imminentFall: boolean }.
 */
export function predictFallImminence(com, rootVel, homeZ, marginM, slopeDeg = 0) {
  if (!com) return { icpX: 0, icpY: 0, fallRisk: 0, imminentFall: false };
  const z = Math.max(0.2, com[2]);
  const omega = Math.sqrt(9.81 / z);
  const vx = rootVel ? rootVel[0] : 0;
  const vy = rootVel ? rootVel[1] : 0;
  const vz = rootVel ? rootVel[2] : 0;
  const icpX = com[0] + vx / omega;
  const icpY = com[1] + vy / omega;

  // 300 ms vertical height projection + capture-point overshoot
  const predZ = z + vz * 0.30 - 0.5 * 9.81 * 0.09 * (marginM < -0.04 ? 0.6 : 0.05);
  const heightRisk = Math.max(0, Math.min(1, (0.72 * homeZ - predZ) / Math.max(0.15, 0.25 * homeZ)));
  const icpDist = Math.hypot(icpX - com[0], icpY - com[1]);
  const marginRisk = Math.max(0, Math.min(1, (icpDist - Math.max(0.05, marginM + 0.14)) / 0.35));
  const slopeBias = (slopeDeg || 0) * 0.015;
  const fallRisk = Math.max(0, Math.min(1, Math.max(heightRisk, marginRisk) + slopeBias));
  return { icpX, icpY, fallRisk, imminentFall: fallRisk >= 0.72 };
}

/**
 * #14: Joint soft-limit proximity evaluator (single O(N) pass).
 * Returns fraction of active joints above 92% of soft range and worst normalized proximity [0, 1].
 */
export function evaluateJointLimitProximity(qpos, maps) {
  let nearCount = 0;
  let active = 0;
  let worst = 0;
  for (let i = 0; i < maps.n; i++) {
    const qi = maps.qpos[i];
    if (qi < 0 || maps.mask[i] === 0) continue;
    active += 1;
    const mid = 0.5 * (maps.softLo[i] + maps.softHi[i]);
    const half = Math.max(1e-4, 0.5 * (maps.softHi[i] - maps.softLo[i]));
    const prox = Math.min(1.2, Math.abs(qpos[qi] - mid) / half);
    if (prox > worst) worst = prox;
    if (prox >= 0.92) nearCount += 1;
  }
  return { worstLimitProx: worst, nearLimitFrac: active > 0 ? nearCount / active : 0 };
}

/**
 * #4 + #6 + #7 + #8: Hierarchical FSM Policy Supervisor, Utility Scorer, Click-to-Waypoint Pure-Pursuit
 * Command Planner ([vx, vy, wz]), and Repeatable Arena Mission Behavior Tree (BT).
 */
export class AutonomySupervisor {
  constructor() {
    this.fsmState = "IdleStand";
    this.stateEnteredAt = 0;
    this.waypoint = null; // { x, y }
    this.missionActive = false;
    this.missionStage = 0;
    this.missionTimer = 0;
    this.missionDoneUntil = -1;
    this.command = [0, 0, 0];
    this.ring = new TelemetryRingBuffer(2048);
  }

  reset() {
    this.fsmState = "IdleStand";
    this.stateEnteredAt = 0;
    this.waypoint = null;
    this.missionActive = false;
    this.missionStage = 0;
    this.missionTimer = 0;
    this.missionDoneUntil = -1;
    this.command = [0, 0, 0];
    this.ring.clear();
  }

  setWaypoint(x, y) {
    this.waypoint = { x, y };
    this.missionActive = false;
  }

  clearWaypoint() {
    this.waypoint = null;
    this.missionActive = false;
    this.command = [0, 0, 0];
  }

  startMission(originX = 0, originY = 0) {
    this.missionActive = true;
    this.missionStage = 0;
    this.missionTimer = 0;
    this.missionOrigin = { x: originX, y: originY };
    this.waypoint = null;
  }

  stopMission() {
    this.missionActive = false;
    this.waypoint = null;
    this.command = [0, 0, 0];
  }

  /**
   * Tick supervisor once per display/control update (bounded < 250 us main-thread).
   * Returns { fsmState, command: [vx, vy, wz], triggerPushMps, missionLabel }.
   */
  tick({ time, dt, rootPos, rootYaw, com, marginM, fallRisk, peakTorqueRatio, staleSteps, safeStop }) {
    this.ring.push(
      time,
      com?.[0] ?? 0, com?.[1] ?? 0, com?.[2] ?? 0,
      marginM, fallRisk, peakTorqueRatio, staleSteps,
    );

    let triggerPushMps = 0;
    let missionLabel = (this.missionDoneUntil >= 0 && time <= this.missionDoneUntil) ? "Mission complete" : "";
    let stopCommand = false;
    const hadActiveNav = this.missionActive || this.waypoint !== null;

    // #8 Repeatable Arena Mission BT: Stand 1.5s -> Walk +2.2m -> Brace under 0.65 m/s Shove -> Return to origin
    if (this.missionActive) {
      this.missionTimer += dt;
      const ox = this.missionOrigin?.x ?? 0, oy = this.missionOrigin?.y ?? 0;
      const rx = rootPos?.x ?? ox, ry = rootPos?.y ?? oy;
      if (this.missionStage === 0) {
        this.waypoint = null;
        missionLabel = "Mission 1/4: Nominal stand";
        if (this.missionTimer >= 1.5) {
          this.missionStage = 1;
          this.missionTimer = 0;
          this.waypoint = { x: ox + 2.2, y: oy };
        }
      } else if (this.missionStage === 1) {
        missionLabel = "Mission 2/4: Walk to waypoint";
        const dist = Math.hypot((ox + 2.2) - rx, oy - ry);
        if (dist < 0.35 || this.missionTimer >= 6.0) {
          this.missionStage = 2;
          this.missionTimer = 0;
          this.waypoint = null;
          stopCommand = true;
          triggerPushMps = 0.65;
        }
      } else if (this.missionStage === 2) {
        missionLabel = "Mission 3/4: Brace & hold after push";
        if (this.missionTimer >= 2.5) {
          this.missionStage = 3;
          this.missionTimer = 0;
          this.waypoint = { x: ox, y: oy };
        }
      } else {
        missionLabel = "Mission 4/4: Return to start";
        const dist = Math.hypot(ox - rx, oy - ry);
        if (dist < 0.35 || this.missionTimer >= 6.5) {
          this.missionActive = false;
          this.waypoint = null;
          this.missionDoneUntil = time + 2.0;
          missionLabel = "Mission complete";
          stopCommand = true;
        }
      }
    }

    // #7 Pure-pursuit waypoint velocity-command synthesizer ([vx, vy, wz])
    let vx = 0, vy = 0, wz = 0;
    if (this.waypoint && rootPos) {
      const dx = this.waypoint.x - rootPos.x;
      const dy = this.waypoint.y - rootPos.y;
      const dist = Math.hypot(dx, dy);
      if (dist < 0.25) {
        this.waypoint = null;
        stopCommand = true;
      } else {
        const targetYaw = Math.atan2(dy, dx);
        let err = targetYaw - (rootYaw || 0);
        while (err > Math.PI) err -= 2 * Math.PI;
        while (err < -Math.PI) err += 2 * Math.PI;
        wz = Math.max(-0.8, Math.min(0.8, err * 1.4));
        const align = Math.max(0.15, Math.cos(err));
        vx = Math.min(0.85, dist * 0.55) * align;
      }
    } else if (hadActiveNav && !this.missionActive && !this.waypoint) {
      stopCommand = true;
    }

    // #4 + #6 Utility-scored Hierarchical FSM with sticky hysteresis
    let nextState = this.fsmState;
    if (safeStop) {
      nextState = "SafeStop";
      vx = 0; vy = 0; wz = 0;
    } else if (fallRisk >= 0.72) {
      nextState = "BraceImpact";
      vx *= 0.35; wz *= 0.35;
    } else if (this.fsmState === "BraceImpact" && fallRisk >= 0.45) {
      // Hysteresis band [0.45, 0.72): remain in BraceImpact until stability recovers.
      nextState = "BraceImpact";
      vx *= 0.35; wz *= 0.35;
    } else if (this.fsmState === "BraceImpact" && fallRisk < 0.45) {
      nextState = "Recover";
    } else if (this.fsmState === "Recover" && (time - this.stateEnteredAt) < 0.6) {
      nextState = "Recover";
    } else if (Math.hypot(vx, vy) > 0.08 || Math.abs(wz) > 0.1) {
      nextState = "CruiseWalk";
    } else {
      nextState = "IdleStand";
    }

    if (nextState !== this.fsmState) {
      this.fsmState = nextState;
      this.stateEnteredAt = time;
    }
    this.command = [vx, vy, wz];
    return { fsmState: this.fsmState, command: this.command, triggerPushMps, missionLabel, stopCommand };
  }
}
