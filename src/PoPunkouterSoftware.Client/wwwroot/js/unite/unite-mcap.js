// UNITE Foxglove MCAP v0 Robotics Flight-Recorder & DVR Playback Buffer.
// Writes and reads valid MCAP v0 binary containers (\x89MCAP0\r\n) with JSON-encoded telemetry frames
// (creature, brain, time, qpos, peakTorqueRatio, fell) matching docs/unite/tools/unite_mcap.py.

const MAGIC = new Uint8Array([0x89, 0x4d, 0x43, 0x41, 0x50, 0x30, 0x0d, 0x0a]);
const OP = { HEADER: 0x01, FOOTER: 0x02, SCHEMA: 0x03, CHANNEL: 0x04, MESSAGE: 0x05, CHUNK: 0x06, DATA_END: 0x0f };
const R43_MIN_TICKS = 500;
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

  parts.push(makeRecord(OP.HEADER, [encodeString("unite-v3"), encodeString("PoPunkouterSoftware/unite-mcap")]));

  const schemaBody = encoder.encode(JSON.stringify({
    title: "UniteTelemetryFrame",
    type: "object",
    properties: {
      creature: { type: "string" },
      brain: { type: "string" },
      time: { type: "number" },
      qpos: { type: "array" },
      peakTorqueRatio: { type: "number" },
      fell: { type: "boolean" },
    },
  }));
  const schId = new Uint8Array(2);
  writeU16(new DataView(schId.buffer), 0, 1);
  const schDataLen = new Uint8Array(4);
  writeU32(new DataView(schDataLen.buffer), 0, schemaBody.length);
  parts.push(makeRecord(OP.SCHEMA, [schId, encodeString("unite.TelemetryFrame"), encodeString("jsonschema"), schDataLen, schemaBody]));

  const chHdr = new Uint8Array(4);
  const chView = new DataView(chHdr.buffer);
  writeU16(chView, 0, 1);
  writeU16(chView, 2, 1);
  const metaEmpty = new Uint8Array(4);
  parts.push(makeRecord(OP.CHANNEL, [chHdr, encodeString("/unite/state"), encodeString("json"), metaEmpty]));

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

  // Mandatory DataEnd (0x0F) + Footer (0x02) + trailing magic
  parts.push(makeRecord(OP.DATA_END, [new Uint8Array(4)]));
  parts.push(makeRecord(OP.FOOTER, [new Uint8Array(20)]));
  parts.push(MAGIC);

  const total = parts.reduce((s, p) => s + p.length, 0);
  const out = new Uint8Array(total);
  let off = 0;
  for (const p of parts) { out.set(p, off); off += p.length; }
  return out;
}

function readRecords(u8, view, startOff, endOff, frames) {
  let off = startOff;
  while (off < endOff) {
    if (off + 9 > endOff) throw new Error("Truncated MCAP record header.");
    const op = u8[off];
    const len = Number(view.getBigUint64(off + 1, true));
    const start = off + 9;
    const end = start + len;
    if (end > endOff) throw new Error(`Truncated MCAP record (op=0x${op.toString(16)}).`);
    if (op === OP.MESSAGE && len > 22) {
      const jsonStr = decoder.decode(u8.subarray(start + 22, end));
      try {
        const parsed = JSON.parse(jsonStr);
        if (parsed && typeof parsed === "object") frames.push(parsed);
      } catch { /* ignore non-JSON channels */ }
    } else if (op === OP.CHUNK) {
      if (len < 36) throw new Error("Malformed MCAP Chunk record.");
      const compLen = view.getUint32(start + 28, true);
      const compStart = start + 32;
      const compEnd = compStart + compLen;
      if (compEnd + 8 > end) throw new Error("Malformed MCAP Chunk compression header.");
      const compression = decoder.decode(u8.subarray(compStart, compEnd)).trim().toLowerCase();
      const recLen = Number(view.getBigUint64(compEnd, true));
      const recStart = compEnd + 8;
      const recEnd = recStart + recLen;
      if (recEnd > end) throw new Error("Malformed MCAP Chunk payload.");
      if (compression === "" || compression === "none") {
        readRecords(u8, view, recStart, recEnd, frames);
      } else {
        throw new Error(`Compressed MCAP chunk ('${compression}') is unsupported in-browser; decompress with 'mcap decompress' first.`);
      }
    } else if (op === OP.FOOTER) {
      break;
    }
    off = end;
  }
}

/** Decode an MCAP v0 file (from browser or real Unitree R1 PoRobotTrain log) into telemetry frames. */
export function decodeMcap(bytes) {
  const u8 = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
  if (u8.length < 16) throw new Error("MCAP file is too short.");
  for (let i = 0; i < MAGIC.length; i++) {
    if (u8[i] !== MAGIC[i] || u8[u8.length - MAGIC.length + i] !== MAGIC[i]) {
      throw new Error("Invalid MCAP v0 magic header or trailer.");
    }
  }
  const view = new DataView(u8.buffer, u8.byteOffset, u8.byteLength);
  const frames = [];
  readRecords(u8, view, MAGIC.length, u8.length - MAGIC.length, frames);
  return frames;
}

function alignJointOffsets(a, b) {
  if (a.length === b.length) {
    const s = a.length > 7 ? 7 : 0;
    return [s, s, a.length - s];
  }
  if (a.length === b.length + 7) return [7, 0, b.length];
  if (b.length === a.length + 7) return [0, 7, a.length];
  return null;
}

function pairFramesByTime(simFrames, realFrames, maxSkewSec = 0.05) {
  if (!simFrames.length || !realFrames.length) return [];
  const hasTimes = simFrames.every((f) => Number.isFinite(f?.time)) && realFrames.every((f) => Number.isFinite(f?.time));
  if (!hasTimes) {
    const n = Math.min(simFrames.length, realFrames.length);
    const out = [];
    for (let i = 0; i < n; i++) out.push([simFrames[i], realFrames[i]]);
    return out;
  }
  const pairs = [];
  let j = 0;
  for (let i = 0; i < simFrames.length; i++) {
    const st = simFrames[i].time;
    while (j + 1 < realFrames.length && Math.abs(realFrames[j + 1].time - st) <= Math.abs(realFrames[j].time - st)) {
      j += 1;
    }
    if (Math.abs(realFrames[j].time - st) <= maxSkewSec) {
      pairs.push([simFrames[i], realFrames[j]]);
    }
  }
  return pairs;
}

/** Compare simulated qpos frames against a real R1 MCAP log to compute R43 sim_real_diff (degrees). */
export function computeSimRealDiffDeg(simFrames, realFrames, minTicks = R43_MIN_TICKS) {
  const pairs = pairFramesByTime(simFrames ?? [], realFrames ?? []);
  if (pairs.length === 0) {
    return { steps: 0, maxDeg: 0, meanDeg: 0, passR43: false, reason: "no overlapping frames" };
  }
  let maxDeg = 0;
  let sumDeg = 0;
  let count = 0;
  for (let t = 0; t < pairs.length; t++) {
    const a = pairs[t][0]?.qpos, b = pairs[t][1]?.qpos;
    if (!a || !b || a.length === 0 || b.length === 0) continue;
    const aligned = alignJointOffsets(a, b);
    if (!aligned) {
      return { steps: pairs.length, maxDeg: 0, meanDeg: 0, passR43: false, reason: `mismatched qpos lengths (${a.length} vs ${b.length})` };
    }
    const [sa, sb, len] = aligned;
    for (let j = 0; j < len; j++) {
      const va = Number(a[sa + j]), vb = Number(b[sb + j]);
      if (!Number.isFinite(va) || !Number.isFinite(vb)) {
        return { steps: pairs.length, maxDeg: 0, meanDeg: 0, passR43: false, reason: "non-finite qpos value" };
      }
      const d = Math.abs(va - vb) * 180 / Math.PI;
      if (d > maxDeg) maxDeg = d;
      sumDeg += d;
      count += 1;
    }
  }
  if (count === 0) {
    return { steps: pairs.length, maxDeg: 0, meanDeg: 0, passR43: false, reason: "no joint angles compared" };
  }
  const meanDeg = sumDeg / count;
  const reasons = [];
  if (pairs.length < minTicks) reasons.push(`steps ${pairs.length} < ${minTicks}`);
  if (maxDeg >= 5.0) reasons.push(`maxDeg ${maxDeg.toFixed(2)} >= 5.0`);
  return {
    steps: pairs.length,
    maxDeg,
    meanDeg,
    passR43: reasons.length === 0,
    reason: reasons.length > 0 ? reasons.join("; ") : null,
  };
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
      step: frame.step ?? 0,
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
