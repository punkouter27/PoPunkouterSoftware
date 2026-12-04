// UNITE & Azure Ops Local Zero-Cost Triage Engine (Client-Side Rule & Pattern Analyzer).
// Provides instant structured diagnostics of training logs, rollout telemetry, and Azure exception summaries
// with zero cloud token spend when Azure AI is disabled or rate-limited.

export function getLocalAiCapabilities() {
  const hasWebGpu = typeof navigator !== "undefined" && !!navigator.gpu;
  return {
    webGpuAvailable: hasWebGpu,
    mode: "Client-side rule & pattern analyzer",
  };
}

/** Analyze a candidate's rollout metrics, corner pass/fail map, and optional log text offline. */
export function triageRolloutLocally(input) {
  const findings = [];
  const suggestions = [];
  const corners = input?.corners ?? {};
  const failedCorners = Object.entries(corners).filter(([, ok]) => !ok).map(([k]) => k);
  const torque = Number(input?.peakTorqueRatio ?? 0);
  const jitter = Number(input?.jitter ?? 0);
  const fellAt = input?.fellAtSec;
  const logText = String(input?.logText ?? "");

  const hasNanOrInf = /\b(nan|inf)\b/i.test(logText) || /explod/i.test(logText);
  const earlyFall = fellAt != null && fellAt >= 0 && fellAt < 2.0;
  const highJitter = jitter >= 0.55;

  if (hasNanOrInf) {
    findings.push("Numerical instability (NaN/Inf) detected in training log.");
    suggestions.push("Clamp reward terms to [-2, 2], lower learning rate by 2x, and inspect observation scaling.");
  }
  if (/preempt|spot|terminated|QUOTA_EXCEEDED/i.test(logText)) {
    findings.push("Cloud Spot VM preemption or quota limit interrupted the run.");
    suggestions.push("Resume from the saved checkpoint (--continue-from) — at most 5 min of progress was lost.");
  }
  if (torque >= 0.88) {
    findings.push(`Actuator saturation detected (${Math.round(torque * 100)}% peak torque).`);
    suggestions.push("Increase torque/action-rate penalty weight to protect physical Unitree R1 servos (R43).");
  }
  if (highJitter) {
    findings.push(`High-frequency joint chatter detected (jitter index ${jitter.toFixed(2)}).`);
    suggestions.push("Add an action-smoothness penalty on (a_t - a_{t-1})^2 and verify action latency DR.");
  }
  if (failedCorners.length > 0) {
    findings.push(`Failed ${failedCorners.length} envelope corner(s): ${failedCorners.join(", ")}.`);
    if (failedCorners.some((c) => /rough|slope/i.test(c))) {
      suggestions.push("Widen slope/roughness domain randomization and raise foot-clearance reward.");
    }
    if (failedCorners.some((c) => /push|payload/i.test(c))) {
      suggestions.push("Increase torso uprightness margin and widen push/payload domain randomization.");
    }
    if (failedCorners.some((c) => /slip|fric/i.test(c))) {
      suggestions.push("Penalize tangential foot slip velocity during stance phase.");
    }
  }
  if (earlyFall) {
    findings.push(`Early fall at t = ${fellAt.toFixed(2)} s indicates unstable initial stand/transition.`);
    suggestions.push("Check default joint pose offsets and increase initial upright survival bonus.");
  }
  if (findings.length === 0) {
    findings.push("Nominal stability and actuator headroom look healthy across available signals.");
    suggestions.push("Run the parallel 10-corner check and verify sim-to-real MCAP diff (< 5 deg) before Mark Complete.");
  }

  const severity = (hasNanOrInf || failedCorners.length > 3 || torque >= 0.95 || earlyFall)
    ? "high"
    : (failedCorners.length > 0 || torque >= 0.85 || highJitter)
      ? "medium"
      : "low";

  return {
    engine: getLocalAiCapabilities().mode,
    severity,
    findings,
    suggestions,
    recommendedPrompt: suggestions.join(" "),
  };
}
