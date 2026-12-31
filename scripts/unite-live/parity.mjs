// Browser-vs-trainer parity for the UNITE live player, run headless in Node.
//
// It loads the SAME sim core the /global/unite/live page runs (src/.../wwwroot/js/unite/unite-sim.js) with the
// same MuJoCo WASM build (@mujoco/mujoco 4.1.0, the version every UNITE v3 contract pins), replays each brain in
// App_Data/global/unite_gallery/gallery.json from the deterministic reset, and compares every qpos with the
// trainer-side reference unite/tools/render_brain.py wrote. Exit 1 when any brain drifts more than
// --tol degrees or falls at a different step.
//
//   cd scripts/unite-live && npm install && node parity.mjs [--creature unitree_r1_a5] [--tol 0.5] [--corners]
//
// --corners also plays one 10 s sample of each of the 10 envelope corners per brain (the live page's condition
// presets) and prints when it fell; a sanity view next to unite_eval.py, not a certification.
//
// Brains come from the local cache unite_gallery.py fills (%LOCALAPPDATA%/PoPunkouterSoftware/brains); a brain
// not cached there is skipped with a note. Measured 2026-11-30: 8 brains on 4 bodies, worst gap 2.2e-4 degrees,
// every fall on the same step (MuJoCo 4.0.0, UNITE v1 brains; not yet re-measured on 4.1.0, which has no v2 brains).

import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import loadMujoco from "@mujoco/mujoco";
import * as ort from "onnxruntime-web";

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, "../..");
const gallery = path.join(repo, "src/PoPunkouterSoftware.Api/App_Data/global/unite_gallery");
const creatures = path.join(repo, "unite/creatures");
const cache = path.join(process.env.LOCALAPPDATA ?? path.join(process.env.HOME ?? "", ".cache"), "PoPunkouterSoftware", "brains");
const arg = (name, dflt) => { const i = process.argv.indexOf(`--${name}`); return i > 0 ? process.argv[i + 1] : dflt; };
const only = arg("creature", null);
const singleOnnx = arg("onnx", null);
const tol = Number(arg("tol", "0.5"));
const onnxTol = Number(arg("onnx-tol", "1e-5"));
const corners = process.argv.includes("--corners");
const envelope = JSON.parse(fs.readFileSync(path.join(repo, "unite/training-envelope.json"), "utf8"));

/** Canonical UNITE fingerprint (matches pocontract_lib.fingerprint): sorted keys, compact JSON, '_' keys stripped. */
function canonicalStringify(obj) {
  if (obj === null || typeof obj !== "object") return JSON.stringify(obj);
  if (Array.isArray(obj)) return `[${obj.map(canonicalStringify).join(",")}]`;
  const keys = Object.keys(obj).filter((k) => !k.startsWith("_")).sort();
  return `{${keys.map((k) => `${JSON.stringify(k)}:${canonicalStringify(obj[k])}`).join(",")}}`;
}

function graphContractSha256(gc) {
  return crypto.createHash("sha256").update(canonicalStringify(gc), "utf8").digest("hex");
}

/** Verify sidecar graph_contract_sha256 and onnxruntime-web parity_probe max abs error < onnxTol. */
async function verifyOnnxSidecarParity(onnxPath, session, label) {
  const sidecarPath = onnxPath.replace(/\.onnx$/i, ".json");
  if (!fs.existsSync(sidecarPath)) return { checked: false, ok: true, maxErr: 0, note: "no sidecar" };
  const sc = JSON.parse(fs.readFileSync(sidecarPath, "utf8"));
  if (sc.graph_contract || sc.graph_contract_sha256) {
    if (!sc.graph_contract || !sc.graph_contract_sha256) {
      return { checked: true, ok: false, maxErr: Infinity, note: `${label}: incomplete graph_contract in sidecar` };
    }
    const want = graphContractSha256(sc.graph_contract);
    if (want !== sc.graph_contract_sha256) {
      return {
        checked: true,
        ok: false,
        maxErr: Infinity,
        note: `${label}: graph_contract_sha256 mismatch (sidecar ${sc.graph_contract_sha256.slice(0, 16)} != ${want.slice(0, 16)})`,
      };
    }
  }
  const probe = sc.parity_probe;
  if (!probe || !Array.isArray(probe.obs) || !Array.isArray(probe.actions) || probe.obs.length === 0) {
    return { checked: false, ok: true, maxErr: 0, note: "no parity_probe" };
  }
  const [inName] = session.inputNames, [outName] = session.outputNames;
  let maxErr = 0;
  for (let i = 0; i < probe.obs.length; i++) {
    const obsArr = Float32Array.from(probe.obs[i]);
    const wantArr = Float32Array.from(probe.actions[i]);
    const out = (await session.run({ [inName]: new ort.Tensor("float32", obsArr, [1, obsArr.length]) }))[outName].data;
    if (out.length !== wantArr.length) {
      return { checked: true, ok: false, maxErr: Infinity, note: `${label}: probe output length ${out.length} != ${wantArr.length}` };
    }
    for (let j = 0; j < out.length; j++) {
      const err = Math.abs(out[j] - wantArr[j]);
      if (!Number.isFinite(err)) return { checked: true, ok: false, maxErr: Infinity, note: `${label}: non-finite output` };
      if (err > maxErr) maxErr = err;
    }
  }
  return { checked: true, ok: maxErr < onnxTol, maxErr, note: `onnx-web maxErr=${maxErr.toExponential(2)}` };
}

ort.env.wasm.numThreads = 1;
ort.env.logLevel = "error";

if (singleOnnx) {
  const onnxPath = path.resolve(singleOnnx);
  const session = await ort.InferenceSession.create(new Uint8Array(fs.readFileSync(onnxPath)));
  const pr = await verifyOnnxSidecarParity(onnxPath, session, path.basename(onnxPath));
  if (!pr.checked) {
    console.error(`FAIL  ${onnxPath}: ${pr.note} (expected parity_probe in sidecar)`);
    process.exit(1);
  }
  console.log(`${pr.ok ? "ok   " : "FAIL "} ${onnxPath}: ${pr.note} (tol ${onnxTol.toExponential(1)})`);
  process.exit(pr.ok ? 0 : 1);
}

const { loadModel, UniteSim, parity, conditionsFromCorner, NOMINAL } = await import(pathToFileURL(path.join(repo, "src/PoPunkouterSoftware.Client/wwwroot/js/unite/unite-sim.js")).href);
const mujoco = await loadMujoco();

const index = JSON.parse(fs.readFileSync(path.join(gallery, "gallery.json"), "utf8"));
let failed = 0, checked = 0;
for (const c of index.creatures) {
  if (only && c.id !== only) continue;
  const files = {};
  for (const rel of c.files) if (rel !== "contract.json") files[rel] = new Uint8Array(fs.readFileSync(path.join(creatures, c.id, rel)));
  const contract = JSON.parse(fs.readFileSync(path.join(creatures, c.id, "contract.json"), "utf8"));
  const runtime = await import(pathToFileURL(path.join(gallery, c.runtime)).href);
  for (const b of c.brains) {
    if (!b.ref) continue;
    const dir = path.join(cache, c.id, b.policySha256);
    const onnx = fs.existsSync(dir) ? fs.readdirSync(dir, { recursive: true }).map(String).find(f => f.endsWith(".onnx")) : null;
    if (!onnx) { console.log(`skip  ${c.id}/${b.name}: not in the local brain cache (run unite_gallery.py)`); continue; }
    const onnxFullPath = path.join(dir, onnx);
    const session = await ort.InferenceSession.create(new Uint8Array(fs.readFileSync(onnxFullPath)));
    const probeRes = await verifyOnnxSidecarParity(onnxFullPath, session, `${c.id}/${b.name}`);
    const [inName] = session.inputNames, [outName] = session.outputNames;
    const policy = async (obs) => (await session.run({ [inName]: new ort.Tensor("float32", obs, [1, obs.length]) }))[outName].data;
    const ref = JSON.parse(fs.readFileSync(path.join(gallery, b.ref), "utf8"));
    const posture = ref.posture ?? "standing";
    const sim = new UniteSim({ mujoco, model: loadModel(mujoco, c.id, files, null, posture), contract, runtime, policy, command: ref.command, termination: c.termination, posture });
    const r = await parity(sim, ref, ref.steps);
    const ok = r.worstDeg <= tol && r.simFellAtStep === r.refFellAtStep && probeRes.ok;
    checked += 1;
    if (!ok) failed += 1;
    const probeTag = probeRes.checked ? `; ${probeRes.note}` : "";
    console.log(`${ok ? "ok   " : "FAIL "} ${c.id}/${b.name}: worst ${r.worstDeg.toExponential(1)} deg at ${r.worstRole} (step ${r.worstStep}); fell ${r.simFellAtStep ?? "-"} vs trainer ${r.refFellAtStep ?? "-"}${probeTag}`);
    if (corners) {
      // --corners: one 10 s sample of each envelope corner, as the page's condition presets play it
      const line = [];
      for (const [name, spec] of Object.entries(envelope.eval.corners)) {
        sim.setConditions(conditionsFromCorner(spec));
        sim.reset();
        for (let t = 0; t < Math.round(10 / sim.controlDt); t++) await sim.step();
        line.push(`${name}=${sim.fellAtStep === null ? "up" : (sim.fellAtStep * sim.controlDt).toFixed(1) + "s"}`);
      }
      sim.setConditions(NOMINAL);
      console.log(`      corners: ${line.join("  ")}`);
    }
    sim.dispose();
  }
}
console.log(`${checked} brain(s) checked, ${failed} drifted (tolerance ${tol} deg)`);
process.exit(failed ? 1 : 0);
