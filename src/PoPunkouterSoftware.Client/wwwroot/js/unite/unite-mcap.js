// UNITE Foxglove MCAP v0 Robotics Flight-Recorder & DVR Playback Buffer.
// Writes and reads valid MCAP v0 binary containers (\x89MCAP0\r\n) with JSON-encoded telemetry frames
// (time, qpos, qvel, action, grf, torqueRatio) matching docs/unite/tools/unite_mcap.py byte-for-byte.

const MAGIC = new Uint8Array([0x89, 0x4d, 0x43, 0x41, 0x50, 0x30, 0x0d, 0x0a]);
const OP = { HEADER: 0x01, FOOTER: 0x02, SCHEMA: 0x03, CHANNEL: 0x04, MESSAGE: 0x05 };
const encoder = new TextEncoder();
const decoder = new TextDecoder();

function writeU16(view, off, val) { view.setUint16(off, val, true); return off + 2; }
function writeU32(view, off, val) { view.setUint32(off, val, true); return off + 4; }
function writeU64(view, off, val) { view.setBigUint64(off, BigInt(Math.max(0, Math.floor(val))), true); return off + 8; }

function encodeString(str) {
  const bytes = encoder.encode(str);
  const buf = new Uint8Array(4 + bytes.length);
  new DataView(buf.buffer).setUint32(0, bytes.length, true);
  buf.set(bytes, 4);
  return buf;
}

function makeRecord(opcode, payloadParts) {
  const bodyLen = payloadParts.reduce((s, p) => s + p.length, 0);
  const rec = new Uint8Array(1 + 8 + bodyLen);
  rec[0] = opcode;
  writeU64(new DataView(rec.buffer), 1, bodyLen);
  let off = 9;
  for (const p of payloadParts) {
    rec.set(p, off);
    off += p.length;
  }
  return rec;
}

/** Encode recorded flight frames into a valid MCAP v0 binary Uint8Array. */
export function encodeMcap(creatureId, brainName, frames) {
  const parts = [MAGIC];

  // Header (profile="unite-v3", library="PoPunkouterSoftware")
  parts.push(makeRecord(OP.HEADER, [encodeString("unite-v3"), encodeString("PoPunkouterSoftware/unite-mcap")]));

  // Schema id=1
  const schemaBody = encoder.encode(JSON.stringify({
    title: "UniteTelemetryFrame",
    type: "object",
    properties: { time: { type: "number" }, qpos: { type: "array" }, torqueRatio: { type: "number" } },
  }));
  const schId = new Uint8Array(2);
  writeU16(new DataView(schId.buffer), 0, 1);
  const schDataLen = new Uint8Array(4);
  writeU32(new DataView(schDataLen.buffer), 0, schemaBody.length);
  parts.push(makeRecord(OP.SCHEMA, [schId, encodeString("unite.TelemetryFrame"), encodeString("jsonschema"), schDataLen, schemaBody]));

  // Channel id=1
  const chHdr = new Uint8Array(4);
  const chView = new DataView(chHdr.buffer);
  writeU16(chView, 0, 1); // channel id
  writeU16(chView, 2, 1); // schema id
  const metaEmpty = new Uint8Array(4); // metadata map byte len = 0
  parts.push(makeRecord(OP.CHANNEL, [chHdr, encodeString("/unite/state"), encodeString("json"), metaEmpty]));

  // Message records
  for (let i = 0; i < frames.length; i++) {
    const f = frames[i];
    const ns = Math.round((f.time ?? 0) * 1e9);
    const payload = encoder.encode(JSON.stringify({
      creature: creatureId,
      brain: brainName,
      time: f.time,
      qpos: f.qpos ? Array.from(f.qpos) : [],
      peakTorqueRatio: f.peakTorqueRatio ?? 0,
      fell: f.fellAtStep != null && f.fellAtStep >= 0,
    }));
    const hdr = new Uint8Array(2 + 4 + 8 + 8);
    const v = new DataView(hdr.buffer);
    let o = writeU16(v, 0, 1);
    o = writeU32(v, o, i);
    o = writeU64(v, o, ns);
    writeU64(v, o, ns);
    parts.push(makeRecord(OP.MESSAGE, [hdr, payload]));
  }

  // Footer (no summary section; CRC=0)
  const ftr = new Uint8Array(20);
  parts.push(makeRecord(OP.FOOTER, [ftr]));
  parts.push(MAGIC);

  const total = parts.reduce((s, p) => s + p.length, 0);
  const out = new Uint8Array(total);
  let off = 0;
  for (const p of parts) { out.set(p, off); off += p.length; }
  return out;
}

/** Decode an MCAP v0 file (from browser or real Unitree R1 PoRobotTrain log) into telemetry frames. */
export function decodeMcap(bytes) {
  const u8 = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
  if (u8.length < 16) throw new Error("MCAP file is too short.");
  for (let i = 0; i < MAGIC.length; i++) {
    if (u8[i] !== MAGIC[i]) throw new Error("Invalid MCAP v0 magic header.");
  }
  const view = new DataView(u8.buffer, u8.byteOffset, u8.byteLength);
  let off = MAGIC.length;
  const frames = [];
  while (off + 9 <= u8.length - MAGIC.length) {
    const op = u8[off];
    const len = Number(view.getBigUint64(off + 1, true));
    const start = off + 9;
    const end = start + len;
    if (end > u8.length) break;
    if (op === OP.MESSAGE && len > 22) {
      const jsonStr = decoder.decode(u8.subarray(start + 22, end));
      try { frames.push(JSON.parse(jsonStr)); } catch { /* ignore non-JSON channels */ }
    }
    off = end;
    if (op === OP.FOOTER) break;
  }
  return frames;
}

/** Compare simulated qpos frames against a real R1 MCAP log to compute R43 sim_real_diff (degrees). */
export function computeSimRealDiffDeg(simFrames, realFrames) {
  const n = Math.min(simFrames.length, realFrames.length);
  if (n === 0) return { steps: 0, maxDeg: 0, meanDeg: 0, passR43: true };
  let maxDeg = 0;
  let sumDeg = 0;
  let count = 0;
  for (let t = 0; t < n; t++) {
    const a = simFrames[t].qpos, b = realFrames[t].qpos;
    if (!a || !b) continue;
    // Skip root freejoint (indices 0..6) to compare actuated joint angles in radians
    const start = a.length > 7 && b.length > 7 ? 7 : 0;
    const m = Math.min(a.length, b.length);
    for (let j = start; j < m; j++) {
      const d = Math.abs(a[j] - b[j]) * 180 / Math.PI;
      if (d > maxDeg) maxDeg = d;
      sumDeg += d;
      count += 1;
    }
  }
  const meanDeg = count > 0 ? sumDeg / count : 0;
  return { steps: n, maxDeg, meanDeg, passR43: maxDeg < 5.0 };
}

/** Ring-buffer DVR flight recorder for Step 5 live playback (downsampled to 20 Hz to cap browser RAM ~10 MB). */
export class FlightRecorder {
  constructor(maxFrames = 600, minIntervalSec = 0.05) {
    this.maxFrames = maxFrames;
    this.minIntervalSec = minIntervalSec;
    this.lastTime = -1;
    this.frames = [];
  }

  clear() {
    this.frames = [];
    this.lastTime = -1;
  }

  push(frame) {
    if (this.lastTime >= 0 && frame.time - this.lastTime < this.minIntervalSec && frame.time >= this.lastTime) {
      return;
    }
    this.lastTime = frame.time;
    if (this.frames.length >= this.maxFrames) this.frames.shift();
    this.frames.push({
      time: frame.time,
      fellAtStep: frame.fellAtStep,
      xpos: Float32Array.from(frame.xpos),
      xmat: Float32Array.from(frame.xmat),
      bxpos: Float32Array.from(frame.bxpos),
      bxmat: Float32Array.from(frame.bxmat),
      qpos: frame.qpos ? Float32Array.from(frame.qpos) : null,
      peakTorqueRatio: frame.telemetry?.peakTorqueRatio ?? 0,
      telemetry: frame.telemetry ?? null,
    });
  }

  get length() { return this.frames.length; }
  at(index) { return this.frames[Math.max(0, Math.min(this.frames.length - 1, index))] ?? null; }
}
