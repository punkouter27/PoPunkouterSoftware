// UNITE Browser Clip & Keyframe Capture (MediaRecorder).
// Records 60 FPS WebM rollout clips directly from the Step 5 3D canvas and extracts compressed
// JPEG keyframe snapshots for the multimodal VLM reward critic.

export class CanvasRecorder {
  constructor(canvas) {
    this.canvas = canvas;
    this.stream = null;
    this.recorder = null;
    this.chunks = [];
    this.active = false;
  }

  _stopTracks() {
    if (this.stream) {
      for (const track of this.stream.getTracks()) {
        try { track.stop(); } catch { /* ignore */ }
      }
      this.stream = null;
    }
  }

  start(fps = 60) {
    if (this.active) return false;
    if (typeof this.canvas?.captureStream !== "function" || typeof MediaRecorder === "undefined") {
      throw new Error("MediaRecorder / captureStream is not supported in this browser.");
    }
    const stream = this.canvas.captureStream(fps);
    const mime = ["video/webm;codecs=vp9", "video/webm;codecs=vp8", "video/webm"]
      .find((m) => MediaRecorder.isTypeSupported(m)) ?? "";
    this.stream = stream;
    this.chunks = [];
    this.recorder = mime ? new MediaRecorder(stream, { mimeType: mime, videoBitsPerSecond: 4_000_000 })
      : new MediaRecorder(stream);
    this.recorder.ondataavailable = (e) => { if (e.data && e.data.size > 0) this.chunks.push(e.data); };
    this.recorder.onerror = () => {
      this.active = false;
      this.chunks = [];
      this._stopTracks();
    };
    this.recorder.start(250);
    this.active = true;
    return true;
  }

  stopAndDownload(filename = "unite-rollout.webm") {
    return new Promise((resolve) => {
      if (!this.active || !this.recorder) {
        this._stopTracks();
        resolve(false);
        return;
      }
      this.active = false;
      const rec = this.recorder;
      if (rec.state === "inactive") {
        this.chunks = [];
        this._stopTracks();
        resolve(false);
        return;
      }
      rec.onstop = () => {
        const blob = new Blob(this.chunks, { type: rec.mimeType || "video/webm" });
        triggerBlobDownload(blob, filename);
        this.chunks = [];
        this._stopTracks();
        resolve(true);
      };
      rec.onerror = () => {
        this.chunks = [];
        this._stopTracks();
        resolve(false);
      };
      try {
        rec.stop();
      } catch {
        this.chunks = [];
        this._stopTracks();
        resolve(false);
      }
    });
  }

  dispose() {
    this.active = false;
    if (this.recorder && this.recorder.state !== "inactive") {
      this.recorder.onstop = null;
      this.recorder.onerror = null;
      try { this.recorder.stop(); } catch { /* ignore */ }
    }
    this.recorder = null;
    this.chunks = [];
    this._stopTracks();
  }

  /** Capture a compact JPEG data URL of the current 3D frame for VLM rollout critique. */
  captureKeyframeDataUrl(maxWidth = 640) {
    if (!this.canvas || this.canvas.width === 0 || this.canvas.height === 0) return null;
    const scale = Math.min(1, maxWidth / Math.max(1, this.canvas.width));
    const tmp = document.createElement("canvas");
    tmp.width = Math.max(64, Math.round(this.canvas.width * scale));
    tmp.height = Math.max(64, Math.round(this.canvas.height * scale));
    tmp.getContext("2d")?.drawImage(this.canvas, 0, 0, tmp.width, tmp.height);
    return tmp.toDataURL("image/jpeg", 0.78);
  }
}

export function triggerBlobDownload(blob, filename) {
  const url = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = url;
  a.download = filename;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10_000);
}
