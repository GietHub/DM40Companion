import type { Measurement, Reading } from "./protocol";

/** A chart point in chart time (ms), with the reading's resolution. */
export interface ChartPoint {
  t: number;
  v: number;
  res: number;
}

/**
 * Chart data and MIN/MAX, like the meter's own chart (port of ChartModel.cs):
 * it only moves when a reading arrives. Chart time is real time between
 * readings, but a gap (no data, reconnect) counts as at most GapMs. OL is no
 * value: it does not move the chart (at most 100 ms), and the line runs
 * straight from the last value to the next one. No points while HOLD is on.
 */
export class ChartModel {
  static readonly GapMs = 500;
  private mode: number | null = null;
  private lastAt = -1;
  private olSince = false;
  time = 0;
  min: Reading | null = null;
  max: Reading | null = null;

  /** Add a reading. Returns the new point (or null) and whether the chart must be cleared first. */
  add(m: Measurement, nowMs: number): { point: ChartPoint | null; reset: boolean } {
    let reset = false;
    if (this.mode !== m.mode.mode) {
      // A new function starts a new chart and statistics; a reconnect does not.
      this.mode = m.mode.mode;
      this.min = this.max = null;
      this.olSince = false;
      reset = true;
    }
    if (m.main.ol) {
      this.olSince = true;
      return { point: null, reset };
    }
    if (m.main.none || m.hold) return { point: null, reset };
    const dt = this.lastAt < 0 ? 0 : Math.min(nowMs - this.lastAt, ChartModel.GapMs);
    this.lastAt = nowMs;
    this.time += this.olSince ? Math.min(dt, 100) : dt;
    const point = { t: this.time, v: m.main.si, res: m.main.resolution };
    this.olSince = false;
    if (!this.min || m.main.si < this.min.si) this.min = m.main;
    if (!this.max || m.main.si > this.max.si) this.max = m.main;
    return { point, reset };
  }
}

/** Grid divisions across (time) and down, like the meter. */
export const Cols = 20, Rows = 6;
const KeepMs = 14_000; // longest window (640 mS/div x 20) plus margin

/**
 * The meter's chart on a canvas: a dotted 20 x 6 grid and the line of the
 * readings, newest at the right edge, as one unbroken line.
 */
export class ChartView {
  private hist: ChartPoint[] = [];
  time = 0;
  windowMs = 12_800;
  alarm = false;
  /** Device pixels per CSS pixel of the canvas (screen scale x devicePixelRatio). */
  pixelScale = 1;

  constructor(private canvas: HTMLCanvasElement, private w: number, private h: number) {}

  clear() {
    this.hist = [];
  }

  add(p: ChartPoint) {
    this.hist.push(p);
    let old = 0;
    while (old < this.hist.length && this.hist[old].t < p.t - KeepMs) old++;
    if (old > 0) this.hist.splice(0, old);
  }

  /** The vertical scale (with padding) for the axis labels, or null when there is nothing to show. */
  scale(): { min: number; max: number } | null {
    const from = this.time - this.windowMs;
    let mn = Infinity, mx = -Infinity;
    let last: ChartPoint | null = null;
    for (const p of this.hist) {
      if (p.t < from) continue;
      mn = Math.min(mn, p.v);
      mx = Math.max(mx, p.v);
      last = p;
    }
    if (!last) return null;
    // A steady value gets a few counts of height around it. The minimum span
    // follows the reading's resolution, so small units (nF, µA) are not flat.
    let res = last.res > 0 ? last.res : Math.abs(mx) * 1e-4;
    if (res <= 0) res = 1e-12;
    const minSpan = Math.max(res * 4, Math.abs(mx) * 0.002);
    if (mx - mn < minSpan) {
      const mid = (mx + mn) / 2;
      mx = mid + minSpan / 2;
      mn = mid - minSpan / 2;
    }
    const pad = (mx - mn) * 0.1;
    return { min: mn - pad, max: mx + pad };
  }

  draw(sc: { min: number; max: number } | null) {
    const { canvas, w, h } = this;
    const k = this.pixelScale;
    const pw = Math.round(w * k), ph = Math.round(h * k);
    if (canvas.width !== pw || canvas.height !== ph) {
      canvas.width = pw;
      canvas.height = ph;
    }
    const g = canvas.getContext("2d")!;
    g.setTransform(k, 0, 0, k, 0, 0);
    g.clearRect(0, 0, w, h);

    // Dotted grid: 20 divisions across, 6 down.
    g.strokeStyle = "#5c616a";
    g.lineWidth = 1 / k;
    g.setLineDash([1, 3]);
    g.beginPath();
    for (let i = 0; i <= Cols; i++) {
      const x = Math.round((w * i) / Cols * k) / k + 0.5 / k;
      g.moveTo(x, 0);
      g.lineTo(x, h);
    }
    for (let i = 0; i <= Rows; i++) {
      const y = Math.round((h * i) / Rows * k) / k + 0.5 / k;
      g.moveTo(0, y);
      g.lineTo(w, y);
    }
    g.stroke();
    g.setLineDash([]);

    if (!sc) return;
    const from = this.time - this.windowMs;
    const X = (t: number) => w - ((this.time - t) / this.windowMs) * w;
    const Y = (v: number) => h - 2 - ((v - sc.min) / (sc.max - sc.min)) * (h - 4);
    g.strokeStyle = this.alarm ? "#2fd35a" : "#ff8a00";
    g.lineWidth = 2;
    g.lineJoin = "round";
    g.beginPath();
    let pen = false;
    for (const p of this.hist) {
      if (p.t < from) continue;
      if (!pen) {
        g.moveTo(X(p.t), Y(p.v));
        pen = true;
      } else g.lineTo(X(p.t), Y(p.v));
    }
    g.stroke();
  }
}

/** A value with an SI prefix, for the axis labels. */
export function formatSi(v: number, unit: string): string {
  if (!Number.isFinite(v)) return "—";
  const pre: [number, string][] = [[1e6, "M"], [1e3, "k"], [1, ""], [1e-3, "m"], [1e-6, "µ"], [1e-9, "n"], [1e-12, "p"]];
  const a = Math.abs(v);
  const [m, prefix] = a === 0 ? [1, ""] : pre.find(([mul]) => a >= mul) ?? pre[pre.length - 1];
  const x = v / m;
  const dec = Math.abs(x) >= 100 ? 1 : Math.abs(x) >= 10 ? 2 : 3;
  return x.toFixed(dec) + prefix + unit;
}
