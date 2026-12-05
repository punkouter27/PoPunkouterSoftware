// Rough-ground parity for the UNITE live player: the browser sim core (unite-sim.js) with the rocky terrain from
// wwwroot/data/unite (unite_terrain.py --web) against unite_eval's own terrain model, on one fixed rocky drop.
//
//   cd scripts/unite-live && npm install && node terrain_check.mjs [--creature unitree_r1_a5]
//
// Prints the root position after 300 physics steps with zero control, the field risen fully at shift (0.37, 0.71), and
// checks the parked terrain is never touched. The same drop on unite_eval's model (docs/unite/tools, its .venv):
//   python -c "import mujoco,unite_eval as E,unite_terrain as TR; m,_=E._build_eval_model('kim'); d=mujoco.MjData(m);
//     mujoco.mj_resetDataKeyframe(m,d,0); d.mocap_pos[TR.mocap_id(m)]=TR.placement(.03,.03,(.37,.71)); d.qpos[2]+=.03;
//     [mujoco.mj_step(m,d) for _ in range(300)]; print(d.qpos[:3])"
// Measured 2026-12-02 (kim): browser -0.13322 0.00151 0.98035, eval -0.13309 0.00151 0.98037 (0.13 mm apart).

import fs from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import loadMujoco from "@mujoco/mujoco";

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, "../..");
const arg = (name, dflt) => { const i = process.argv.indexOf(`--${name}`); return i > 0 ? process.argv[i + 1] : dflt; };
const creature = arg("creature", "unitree_r1_a5");
const web = path.join(repo, "src/PoPunkouterSoftware.Client/wwwroot/data/unite");
const meta = JSON.parse(fs.readFileSync(path.join(web, "terrain.json"), "utf8"));
const raw = fs.readFileSync(path.join(web, meta.file));
const heights = new Uint16Array(raw.buffer.slice(raw.byteOffset, raw.byteOffset + raw.byteLength));
const { loadModel, applyContractPhysics, TERRAIN_NAME } = await import(pathToFileURL(path.join(repo, "src/PoPunkouterSoftware.Client/wwwroot/js/unite/unite-sim.js")).href);
const mujoco = await loadMujoco();

const dir = path.join(repo, "docs/unite/creatures", creature);
const files = {};
for (const f of fs.readdirSync(dir, { recursive: true }).map(String)) {
  const full = path.join(dir, f);
  if (fs.statSync(full).isFile() && /\.(xml|stl|obj|msh|png)$/i.test(f)) files[f.replaceAll("\\", "/")] = new Uint8Array(fs.readFileSync(full));
}
const contract = JSON.parse(fs.readFileSync(path.join(dir, "contract.json"), "utf8"));
const model = loadModel(mujoco, creature, files, { meta, heights });
applyContractPhysics(model, contract);
const data = new mujoco.MjData(model);
const tb = mujoco.mj_name2id(model, mujoco.mjtObj.mjOBJ_BODY.value, TERRAIN_NAME);
const tg = mujoco.mj_name2id(model, mujoco.mjtObj.mjOBJ_GEOM.value, TERRAIN_NAME);
const mid = model.body_mocapid[tb];
const contacts = () => { let k = 0; for (let i = 0; i < data.ncon; i++) { const c = data.contact.get(i); if (c.geom1 === tg || c.geom2 === tg) k++; } return k; };

mujoco.mj_resetDataKeyframe(model, data, 0);
let parked = 0;
for (let t = 0; t < 100; t++) { mujoco.mj_step(model, data); parked += contacts(); }

mujoco.mj_resetDataKeyframe(model, data, 0);
const top = meta.top_m, S = meta.shift_max_m;
data.mocap_pos[mid * 3] = (2 * 0.37 - 1) * S; data.mocap_pos[mid * 3 + 1] = (2 * 0.71 - 1) * S; data.mocap_pos[mid * 3 + 2] = 0;
data.qpos[2] += top;
let rocky = 0;
for (let t = 0; t < 300; t++) { mujoco.mj_step(model, data); rocky += contacts(); }
const q = Array.from(data.qpos.slice(0, 3)).map((v) => v.toFixed(5));
console.log(`${creature}: body ${tb} of ${model.nbody}, parked contacts=${parked}, rocky contacts=${rocky}, root after drop = ${q.join(" ")}`);
