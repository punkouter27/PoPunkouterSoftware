// Verify a local UNITE training run (policy.onnx + policy.json + ref.json) in the exact browser 3D viewer
// engine: MuJoCo 4.1.0 WASM + onnxruntime-web + unite-sim.js + the generated <creature>.gen.js runtime.
//
// Usage:
//   node verify_run.mjs --creature unitree_r1_a5 --onnx path/to/policy.onnx --sidecar path/to/policy.json --ref path/to/ref.json [--tol 0.1]

import fs from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import loadMujoco from "@mujoco/mujoco";
import * as ort from "onnxruntime-web";

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, "../..");
const gallery = path.join(repo, "src/PoPunkouterSoftware.Api/App_Data/global/unite_gallery");
const creatures = path.join(repo, "docs/unite/creatures");

const arg = (name, dflt = null) => {
  const i = process.argv.indexOf(`--${name}`);
  return i > 0 ? process.argv[i + 1] : dflt;
};

const cid = arg("creature");
const onnxPath = arg("onnx");
const sidecarPath = arg("sidecar");
const refPath = arg("ref");
const tol = Number(arg("tol", "0.1"));

if (!cid || !onnxPath || !sidecarPath || !refPath) {
  console.error("Usage: node verify_run.mjs --creature <id> --onnx <policy.onnx> --sidecar <policy.json> --ref <ref.json> [--tol 0.1]");
  process.exit(2);
}

const { loadModel, UniteSim, parity } = await import(
  pathToFileURL(path.join(repo, "src/PoPunkouterSoftware.Client/wwwroot/js/unite/unite-sim.js")).href
);
const runtime = await import(pathToFileURL(path.join(gallery, "runtime", `${cid}.gen.js`)).href);
const contract = JSON.parse(fs.readFileSync(path.join(creatures, cid, "contract.json"), "utf8"));
const sidecar = JSON.parse(fs.readFileSync(sidecarPath, "utf8"));
const ref = JSON.parse(fs.readFileSync(refPath, "utf8"));

if (!runtime.verifySidecarHashes(sidecar)) {
  console.error(`FAIL ${cid}: runtime.verifySidecarHashes(sidecar) returned false`);
  process.exit(1);
}

const mujoco = await loadMujoco();
ort.env.wasm.numThreads = 1;
ort.env.logLevel = "error";

const files = {};
for (const rel of ["scene.xml", "creature.xml"]) {
  files[rel] = new Uint8Array(fs.readFileSync(path.join(creatures, cid, rel)));
}
const meshDir = path.join(creatures, cid, "meshes");
if (fs.existsSync(meshDir)) {
  for (const f of fs.readdirSync(meshDir)) {
    const full = path.join(meshDir, f);
    if (fs.statSync(full).isFile()) files[`meshes/${f}`] = new Uint8Array(fs.readFileSync(full));
  }
}

const session = await ort.InferenceSession.create(new Uint8Array(fs.readFileSync(onnxPath)));
const [inName] = session.inputNames;
const [outName] = session.outputNames;
const policy = async (obs) =>
  (await session.run({ [inName]: new ort.Tensor("float32", obs, [1, obs.length]) }))[outName].data;

const sim = new UniteSim({
  mujoco,
  model: loadModel(mujoco, cid, files),
  contract,
  runtime,
  policy,
  command: ref.command,
});

const r = await parity(sim, ref, ref.steps);
sim.dispose();

const ok = r.worstDeg <= tol && r.simFellAtStep === r.refFellAtStep;
console.log(
  `${ok ? "OK  " : "FAIL"} ${cid} WASM parity: worst=${r.worstDeg.toExponential(2)} deg at ${r.worstRole} ` +
    `(step ${r.worstStep}/${r.steps}); fell sim=${r.simFellAtStep ?? "-"} vs ref=${r.refFellAtStep ?? "-"}`
);
process.exit(ok ? 0 : 1);
