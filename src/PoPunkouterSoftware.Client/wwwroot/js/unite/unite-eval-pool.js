// UNITE Browser Parallel 10-Corner Evaluator Pool.
// Reuses the CSP-authorized /js/unite/unite-worker.js script across up to 4 concurrent Web Workers so all 10
// real-Earth envelope corners evaluate in parallel on the user's machine and pinpoint the worst failure automatically.

export async function runParallelCornerEval(opts, cornersMap, onProgress) {
  const entries = Object.entries(cornersMap ?? {});
  if (entries.length === 0) return { results: [], worstCorner: null };

  const workerCount = Math.min(entries.length, Math.max(1, Math.min(4, navigator.hardwareConcurrency || 2)));
  const queue = entries.map(([name, spec]) => ({ name, spec }));
  const results = [];

  const runWorker = () => new Promise((resolve) => {
    const worker = new Worker(new URL("./unite-worker.js", import.meta.url), { type: "module" });
    let initialized = false;
    let current = null;

    const next = () => {
      if (queue.length === 0) {
        worker.postMessage({ type: "dispose" });
        resolve();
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
      const m = e.data;
      if (m.type === "ready" && !initialized) {
        initialized = true;
        next();
      } else if (m.type === "cornerResult") {
        results.push(m);
        onProgress?.(m, results.length, entries.length);
        next();
      } else if (m.type === "error") {
        if (current) {
          const fail = { cornerName: current.name, held: false, fellAtSec: 0, peakTorqueRatio: 0, error: m.text };
          results.push(fail);
          onProgress?.(fail, results.length, entries.length);
          next();
        } else {
          worker.terminate();
          resolve();
        }
      }
    };
    worker.onerror = () => { worker.terminate(); resolve(); };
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
  // Pick the earliest-falling corner (or highest peak torque ratio if all held)
  const failed = results.filter((r) => !r.held).sort((a, b) => (a.fellAtSec ?? 0) - (b.fellAtSec ?? 0));
  const worstCorner = failed[0]?.cornerName
    ?? results.slice().sort((a, b) => (b.peakTorqueRatio ?? 0) - (a.peakTorqueRatio ?? 0))[0]?.cornerName
    ?? null;
  return { results, worstCorner };
}
