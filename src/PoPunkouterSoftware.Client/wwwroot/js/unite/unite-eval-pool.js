// UNITE Browser Parallel 10-Corner Evaluator Pool.
// Reuses the CSP-authorized /js/unite/unite-worker.js script across up to 4 concurrent Web Workers so all 10
// real-Earth envelope corners evaluate in parallel on the user's machine and pinpoint the worst failure automatically.

// Item #6: Historically highest-risk real-Earth corners run first so broken candidates surface failures immediately.
const CORNER_RISK_PRIORITY = Object.freeze({
  push: 100,
  rough: 92,
  slope: 88,
  latency_max: 80,
  friction_lo: 74,
  motor_weak: 68,
  payload_hi: 60,
  sensor_noise: 52,
  friction_hi: 40,
  nominal: 10,
});

export function orderCornersByRisk(cornersMap, historyMap = null) {
  const entries = Object.entries(cornersMap ?? {});
  const score = (name) => {
    let s = CORNER_RISK_PRIORITY[name] ?? 50;
    if (historyMap && Object.prototype.hasOwnProperty.call(historyMap, name) && historyMap[name] === false) {
      s += 100; // Previously failed corners always test first
    }
    return s;
  };
  return entries
    .map(([name, spec]) => ({ name, spec, risk: score(name) }))
    .sort((a, b) => (b.risk - a.risk) || a.name.localeCompare(b.name));
}

export async function runParallelCornerEval(opts, cornersMap, onProgress, signal = null) {
  const ordered = orderCornersByRisk(cornersMap, opts?.cornerHistory);
  if (ordered.length === 0) return { results: [], worstCorner: null, cancelled: false };

  const workerCount = Math.min(ordered.length, Math.max(1, Math.min(4, navigator.hardwareConcurrency || 2)));
  const queue = ordered.map(({ name, spec }) => ({ name, spec }));
  const totalCount = ordered.length;
  const failFast = !!opts?.failFast;
  const results = [];
  const activeWorkers = new Set();

  const abortAll = () => {
    queue.length = 0;
    for (const w of activeWorkers) {
      try { w.terminate(); } catch { /* ignore */ }
    }
    activeWorkers.clear();
  };
  if (signal) signal.addEventListener("abort", abortAll, { once: true });

  const runWorker = () => new Promise((resolve) => {
    if (signal?.aborted) { resolve(); return; }
    const worker = new Worker(new URL("./unite-worker.js", import.meta.url), { type: "module" });
    activeWorkers.add(worker);
    let initialized = false;
    let current = null;
    let done = false;

    const finish = (terminate = false) => {
      if (done) return;
      done = true;
      activeWorkers.delete(worker);
      if (terminate) {
        try { worker.terminate(); } catch { /* ignore */ }
      } else {
        try { worker.postMessage({ type: "dispose" }); } catch { /* ignore */ }
      }
      resolve();
    };

    const next = () => {
      if (signal?.aborted || queue.length === 0) {
        finish(!!signal?.aborted);
        return;
      }
      current = queue.shift();
      worker.postMessage({
        type: "evalCorner",
        cornerName: current.name,
        spec: current.spec,
        seconds: opts.seconds ?? 6.0,
      });
    };

    worker.onmessage = (e) => {
      if (done || signal?.aborted) return;
      const m = e.data;
      if (m.type === "ready" && !initialized) {
        initialized = true;
        next();
      } else if (m.type === "cornerResult") {
        current = null;
        results.push(m);
        onProgress?.(m, results.length, totalCount);
        if (failFast && !m.held) {
          queue.length = 0;
          finish(false);
          return;
        }
        next();
      } else if (m.type === "error") {
        if (current) {
          const fail = { cornerName: current.name, held: false, fellAtSec: 0, peakTorqueRatio: 0, error: m.text };
          current = null;
          results.push(fail);
          onProgress?.(fail, results.length, totalCount);
          next();
        } else {
          finish(true);
        }
      }
    };
    worker.onerror = (err) => {
      if (current) {
        const fail = {
          cornerName: current.name,
          held: false,
          fellAtSec: 0,
          peakTorqueRatio: 0,
          error: String(err?.message ?? "worker error"),
        };
        current = null;
        results.push(fail);
        onProgress?.(fail, results.length, totalCount);
      }
      finish(true);
    };
    worker.postMessage({
      type: "init",
      creature: opts.creature,
      gallery: opts.gallery,
      brain: opts.brain,
      noiseStd: opts.noiseStd,
      skipParity: true,
      eagerTerrain: true,
    });
  });

  await Promise.all(Array.from({ length: workerCount }, () => runWorker()));
  if (signal) signal.removeEventListener("abort", abortAll);

  // Any remaining queued corners (e.g. if all workers failed during init) are reported explicitly as failed.
  if (!signal?.aborted) {
    while (queue.length > 0) {
      const skipped = queue.shift();
      const fail = { cornerName: skipped.name, held: false, fellAtSec: 0, peakTorqueRatio: 0, error: "worker failed to initialize" };
      results.push(fail);
      onProgress?.(fail, results.length, totalCount);
    }
  }

  const failed = results.filter((r) => !r.held).sort((a, b) => (a.fellAtSec ?? 0) - (b.fellAtSec ?? 0));
  const worstCorner = failed[0]?.cornerName
    ?? results.slice().sort((a, b) => (b.peakTorqueRatio ?? 0) - (a.peakTorqueRatio ?? 0))[0]?.cornerName
    ?? null;
  return { results, worstCorner, cancelled: !!signal?.aborted };
}

const SECTOR_NAMES = ["front", "front-left", "left", "back-left", "back", "back-right", "right", "front-right"];

function sectorForAngle(deg) {
  const idx = Math.round((((deg % 360) + 360) % 360) / 45) % 8;
  return SECTOR_NAMES[idx];
}

/**
 * Item #11: Parallel 360-degree binary-search polar push-envelope sweeper across Web Workers.
 * Finds the exact maximum survivable push impulse (m/s) per compass angle and verifies the R37 0.8 m/s floor.
 */
export async function runPolarPushSweep(opts, numAngles = 8, onProgress = null, signal = null) {
  const count = Math.max(4, Math.min(16, Math.round(Number(numAngles) || 8)));
  const step = 360 / count;
  const queue = Array.from({ length: count }, (_, i) => ({ angleDeg: Math.round(i * step * 10) / 10 }));
  const workerCount = Math.min(count, Math.max(1, Math.min(4, navigator.hardwareConcurrency || 2)));
  const rays = [];
  const activeWorkers = new Set();

  const abortAll = () => {
    queue.length = 0;
    for (const w of activeWorkers) {
      try { w.terminate(); } catch { /* ignore */ }
    }
    activeWorkers.clear();
  };
  if (signal) signal.addEventListener("abort", abortAll, { once: true });

  const runWorker = () => new Promise((resolve) => {
    if (signal?.aborted) { resolve(); return; }
    const worker = new Worker(new URL("./unite-worker.js", import.meta.url), { type: "module" });
    activeWorkers.add(worker);
    let initialized = false;
    let current = null;
    let done = false;

    const finish = (terminate = false) => {
      if (done) return;
      done = true;
      activeWorkers.delete(worker);
      if (terminate) {
        try { worker.terminate(); } catch { /* ignore */ }
      } else {
        try { worker.postMessage({ type: "dispose" }); } catch { /* ignore */ }
      }
      resolve();
    };

    const next = () => {
      if (signal?.aborted || queue.length === 0) {
        finish(!!signal?.aborted);
        return;
      }
      current = queue.shift();
      worker.postMessage({
        type: "sweepPushAngle",
        angleDeg: current.angleDeg,
        maxPushMps: 2.0,
        iterations: 5,
      });
    };

    worker.onmessage = (e) => {
      if (done || signal?.aborted) return;
      const m = e.data;
      if (m.type === "ready" && !initialized) {
        initialized = true;
        next();
      } else if (m.type === "pushRayResult") {
        current = null;
        const ray = {
          angleDeg: m.angleDeg,
          sector: sectorForAngle(m.angleDeg),
          maxSurvivableMps: m.maxSurvivableMps,
          passesR37: !!m.passesR37,
        };
        rays.push(ray);
        onProgress?.(ray, rays.length, count);
        next();
      } else if (m.type === "error") {
        if (current) {
          const fail = { angleDeg: current.angleDeg, sector: sectorForAngle(current.angleDeg), maxSurvivableMps: 0, passesR37: false };
          current = null;
          rays.push(fail);
          onProgress?.(fail, rays.length, count);
          next();
        } else {
          finish(true);
        }
      }
    };
    worker.onerror = () => finish(true);
    worker.postMessage({
      type: "init",
      creature: opts.creature,
      gallery: opts.gallery,
      brain: opts.brain,
      noiseStd: opts.noiseStd,
      skipParity: true,
      eagerTerrain: false,
    });
  });

  await Promise.all(Array.from({ length: workerCount }, () => runWorker()));
  if (signal) signal.removeEventListener("abort", abortAll);

  rays.sort((a, b) => a.angleDeg - b.angleDeg);
  if (rays.length === 0) {
    return { rays: [], minMps: 0, meanMps: 0, weakestAngleDeg: 0, weakestSector: "front", r37Pass: false, cancelled: !!signal?.aborted };
  }
  const weakest = rays.reduce((a, b) => (b.maxSurvivableMps < a.maxSurvivableMps ? b : a), rays[0]);
  const meanMps = Math.round((rays.reduce((s, r) => s + r.maxSurvivableMps, 0) / rays.length) * 100) / 100;
  return {
    rays,
    minMps: weakest.maxSurvivableMps,
    meanMps,
    weakestAngleDeg: weakest.angleDeg,
    weakestSector: weakest.sector,
    r37Pass: weakest.maxSurvivableMps >= 0.8,
    cancelled: !!signal?.aborted,
  };
}
