# Vendored browser libraries for the UNITE live player

Used only by `js/unite/unite-live.js` (three.js, page side) and `js/unite/unite-worker.js` (MuJoCo + onnxruntime, worker side).
They live here because the site CSP allows same-origin scripts only. Copied byte-for-byte from the npm packages below,
except the three.js addons (`three/OrbitControls.js`, `three/GLTFLoader.js`, `three/BufferGeometryUtils.js`), whose
`from 'three'` import was rewritten to `from './three.module.min.js'` (no import map), and GLTFLoader's
`'../utils/BufferGeometryUtils.js'` to `'./BufferGeometryUtils.js'`. GLTFLoader draws each creature's rigged
`skin.glb` (UNITE R47).

| Package | Version | License | Files |
| --- | --- | --- | --- |
| [three](https://www.npmjs.com/package/three) | 0.180.0 | MIT (`three/LICENSE`) | `build/three.module.min.js`, `build/three.core.min.js`, `examples/jsm/controls/OrbitControls.js`, `examples/jsm/loaders/GLTFLoader.js`, `examples/jsm/utils/BufferGeometryUtils.js` |
| [@mujoco/mujoco](https://www.npmjs.com/package/@mujoco/mujoco) | 4.1.0, single-threaded build | Apache-2.0 (google-deepmind/mujoco) | `mujoco.js`, `mujoco.wasm` |
| [onnxruntime-web](https://www.npmjs.com/package/onnxruntime-web) | 1.23.2, WASM-only build | MIT (microsoft/onnxruntime) | `dist/ort.wasm.min.mjs`, `dist/ort-wasm-simd-threaded.mjs`, `dist/ort-wasm-simd-threaded.wasm` |

MuJoCo must stay at **4.1.0**: every UNITE v2 contract pins it (`physics.mujoco`, RULES.md R46). The live player's parity
check (`scripts/unite-live/parity.mjs`) measured a worst joint gap of 2.2e-4 degrees against the trainer with the earlier
4.0.0 build (v1 brains, 2026-11-30); it has not been re-measured on 4.1.0 yet. Upgrading means a new contract emission,
not a file swap (RULES.md section 5 Part 4).

## SHA-256

```
34ac064deba9c3444404fe1d0515c5b03666a3465160faf4fe2169eb3caed4ce  mujoco/mujoco.js
b4b59d8129e7435b1f756cbdd58b8b20bb52f79026efbb84866a18dc6483d42b  mujoco/mujoco.wasm
90a557d15c02bac4504d95b67f431d8594635ed2a0a62a7f2cd83d090ff91d3e  ort/ort-wasm-simd-threaded.mjs
45eaee27761ad883742a8d4b8fce1538d60ce43b51adf1726fafccc59b8c1a15  ort/ort-wasm-simd-threaded.wasm
69751720f611e37d1ce2fa3c6ebaa80f949014752636c5f8887a63d40feadcc7  ort/ort.wasm.min.mjs
018b6ec0dcbbaea7d68b02d8d1162ab37783b9dbd4cc85fdbc35506690a993ea  three/BufferGeometryUtils.js
30531ae54b775554ef082d5e7621db4b04511c05b95b7aa5c539db5cbb7698ad  three/GLTFLoader.js
bfe119ea4fd413f5f7ca3fcd63adb0c4a073ed39daa2fe7d3e6b769e21272601  three/LICENSE
6c860c6b342200f8aef65493319c12bfb2d652107355b1d25eb2154371128391  three/OrbitControls.js
61ba0df005b05991361d040d8ff670e1aadfd0ce7aeebd1fdb0725957a8957de  three/three.core.min.js
e2b5ee6bccd38fd6d8a2428546b83c5f2426d84b152ef82be8055556e3b40eb6  three/three.module.min.js
```
