// UNITE Real-Time 131-Observation Policy Saliency Probe (Item #17).
// Computes finite-difference Jacobian sensitivity ||d(action)/d(obs_i)||_2 over the canonical UNITE v1
// 131-float role-ordered observation vector directly against the unmodified R9 plain-MLP ONNX session.
// Runs inside unite-worker.js without mutating simulation state or affecting R12 nominal parity.

export const UNITE_V1_OBS_SLOTS = Object.freeze([
  { name: "joint_pos_rel", label: "Joint Pos", start: 0, end: 28 },
  { name: "joint_vel", label: "Joint Vel", start: 28, end: 56 },
  { name: "prev_action", label: "Prev Action", start: 56, end: 84 },
  { name: "base_ang_vel", label: "Base Gyro", start: 84, end: 87 },
  { name: "projected_gravity", label: "Gravity", start: 87, end: 90 },
  { name: "velocity_commands", label: "Velocity Cmd", start: 90, end: 93 },
  { name: "gait_phase", label: "Gait Phase", start: 93, end: 95 },
  { name: "role_mask", label: "Role Mask", start: 95, end: 123 },
  { name: "morphology_onehot", label: "Morphology", start: 123, end: 131 },
]);

function l2Diff(a, b) {
  let sum = 0;
  const n = Math.min(a.length, b.length);
  for (let i = 0; i < n; i++) {
    const d = (a[i] || 0) - (b[i] || 0);
    if (Number.isFinite(d)) sum += d * d;
  }
  return Math.sqrt(sum);
}

/**
 * Compute central-difference observation saliency over `baseObs` using async `policyFn(Float32Array)`.
 * Returns ranked slot attribution shares (%) and actionable sim-to-real sensitivity warnings.
 */
export async function computePolicySaliency(policyFn, baseObs, epsilon = 0.02) {
  const n = baseObs?.length ?? 0;
  if (!policyFn || n === 0) {
    return { ok: false, error: "No loaded ONNX policy or observation vector.", slots: [], warnings: [] };
  }
  const eps = Math.max(1e-4, Number(epsilon) || 0.02);
  const inv2Eps = 1 / (2 * eps);
  const work = Float32Array.from(baseObs);
  const sens = new Float32Array(n);

  for (let i = 0; i < n; i++) {
    const orig = work[i];
    work[i] = orig + eps;
    const plus = Float32Array.from(await policyFn(work));
    work[i] = orig - eps;
    const minus = Float32Array.from(await policyFn(work));
    work[i] = orig;
    sens[i] = l2Diff(plus, minus) * inv2Eps;
  }

  let total = 0;
  for (let i = 0; i < n; i++) total += sens[i];
  const denom = total > 1e-9 ? total : 1;

  const slots = [];
  for (const s of UNITE_V1_OBS_SLOTS) {
    const hi = Math.min(s.end, n);
    if (s.start >= hi) continue;
    let slotSum = 0;
    let peakIdx = s.start;
    let peakVal = -1;
    for (let i = s.start; i < hi; i++) {
      slotSum += sens[i];
      if (sens[i] > peakVal) {
        peakVal = sens[i];
        peakIdx = i;
      }
    }
    slots.push({
      slot: s.name,
      label: s.label,
      sharePct: Math.round((slotSum / denom) * 1000) / 10,
      peakIndex: peakIdx,
      peakSensitivity: Math.round(peakVal * 1000) / 1000,
    });
  }
  slots.sort((a, b) => b.sharePct - a.sharePct);

  const byName = Object.fromEntries(slots.map((s) => [s.slot, s.sharePct]));
  const warnings = [];
  const velShare = (byName.joint_vel ?? 0) + (byName.base_ang_vel ?? 0);
  if (velShare > 55) {
    warnings.push(`High velocity-sensor sensitivity (${velShare.toFixed(1)}%): increase R37 sensor noise DR.`);
  }
  if ((byName.prev_action ?? 0) > 45) {
    warnings.push(`Heavy prev_action reliance (${byName.prev_action.toFixed(1)}%): watch latency_max oscillation.`);
  }
  if ((byName.projected_gravity ?? 0) < 3 && n >= 90) {
    warnings.push("Low gravity attribution (< 3%): verify slope balance robustness.");
  }
  if (total <= 1e-6) {
    warnings.push("Near-zero policy gradient: outputs appear saturated or constant.");
  }
  if (warnings.length === 0) {
    warnings.push("Attribution balanced across proprioception and orientation channels.");
  }

  return {
    ok: true,
    obsDim: n,
    totalNorm: Math.round(total * 1000) / 1000,
    slots,
    warnings,
  };
}
