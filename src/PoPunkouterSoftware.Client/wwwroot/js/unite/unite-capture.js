// UNITE Browser Clip & Keyframe Capture (WebCodecs / MediaRecorder).
// Records 60 FPS WebM rollout clips directly from the Step 5 3D canvas and extracts compressed
// JPEG/PNG keyframe snapshots for the multimodal VLM reward critic.

export class CanvasRecorder {
  constructor(canvas) {
    this.canvas = canvas;
    this.recorder = null;
    this.chunks = [];
    this.active = false;
  }

  start(fps = 60) {
    if (this.active) return false;
    if (typeof this.canvas?.captureStream !== "function" || typeof MediaRecorder === "undefined") {
      throw new Error("MediaRecorder / captureStream is not supported in this browser.");
    }
    const stream = this.canvas.captureStream(fps);
    const mime = ["video/webm;codecs=vp9", "video/webm;codecs=vp8", "video/webm"]
      .find((m) => MediaRecorder.isTypeSupported(m)) ?? "";
    this.chunks = [];
    this.recorder = mime ? new MediaRecorder(stream, { mimeType: mime, videoBitsPerSecond: 4_000_000 })
      : new MediaRecorder(stream);
    this.recorder.ondataavailable = (e) => { if (e.data && e.data.size > 0) this.chunks.push(e.data); };
    this.recorder.start(250);
    this.active = true;
    return true;
  }

  stopAndDownload(filename = "unite-rollout.webm") {
    return new Promise((resolve) => {
      if (!this.active || !this.recorder) { resolve(false); return; }
      this.active = false;
      this.recorder.onstop = () => {
        const blob = new Blob(this.chunks, { type: this.recorder.mimeType || "video/webm" });
        triggerBlobDownload(blob, filename);
        this.chunks = [];
        resolve(true);
      };
      this.recorder.stop();
    });
  }

  /** Capture a compact JPEG data URL of the current 3D frame for VLM rollout critique. */
  captureKeyframeDataUrl(maxWidth = 640) {
    if (!this.canvas) return null;
    const scale = Math.min(1, maxWidth / Math.max(1, this.canvas.width));
    const tmp = document.createElement("canvas");
    tmp.width = Math.max(64, Math.round(this.canvas.width * scale));
    tmp.height = Math.max(64, Math.round(this.canvas.height * scale));
    tmp.getContext("2d").drawImage(this.canvas, 0, 0, tmp.width, tmp.height);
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
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}
