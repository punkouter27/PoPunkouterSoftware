// UNITE Browser Parallel 10-Corner Evaluator Pool.
// Reuses the CSP-authorized /js/unite/unite-worker.js script across up to 4 concurrent Web Workers so all 10
// real-Earth envelope corners evaluate in parallel on the user's machine and pinpoint the worst failure automatically.

export async function runParallelCornerEval(opts, cornersMap, onProgress, signal = null) {
  const entries = Object.entries(cornersMap ?? {});
  if (entries.length === 0) return { results: [], worstCorner: null, cancelled: false };

  const workerCount = Math.min(entries.length, Math.max(1, Math.min(4, navigator.hardwareConcurrency || 2)));
  const queue = entries.map(([name, spec]) => ({ name, spec }));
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
        onProgress?.(m, results.length, entries.length);
        next();
      } else if (m.type === "error") {
        if (current) {
          const fail = { cornerName: current.name, held: false, fellAtSec: 0, peakTorqueRatio: 0, error: m.text };
          current = null;
          results.push(fail);
          onProgress?.(fail, results.length, entries.length);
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
        onProgress?.(fail, results.length, entries.length);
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
      onProgress?.(fail, results.length, entries.length);
    }
  }

  const failed = results.filter((r) => !r.held).sort((a, b) => (a.fellAtSec ?? 0) - (b.fellAtSec ?? 0));
  const worstCorner = failed[0]?.cornerName
    ?? results.slice().sort((a, b) => (b.peakTorqueRatio ?? 0) - (a.peakTorqueRatio ?? 0))[0]?.cornerName
    ?? null;
  return { results, worstCorner, cancelled: !!signal?.aborted };
}
