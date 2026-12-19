// User settings, kept in localStorage. Same names and ranges as AppSettings.cs
// in the Windows app, so a desktop host can pass its settings through as is.

export type BeepIn = "cont" | "cont+diode" | "never";
export type Wave = "square" | "sawtooth" | "triangle" | "sine";

export interface Settings {
  // Beep
  beepIn: BeepIn;
  /** Ω, continuity. */
  threshold: number;
  /** Hz. */
  freq: number;
  /** Pitch rises as the resistance falls. */
  variable: boolean;
  wave: Wave;
  /** %. */
  vol: number;
  /** ms the beep lasts after the last short. */
  hold: number;
  // Visual
  flash: boolean;
  flashColor: string;
  /** Chart ms per division (160 | 320 | 640), like the meter. */
  chartDiv: number;
  // Connection
  /** ms between readings (0 = as fast as possible). */
  poll: number;
}

export const defaults: Settings = {
  beepIn: "cont", threshold: 67, freq: 1000, variable: false, wave: "square", vol: 60, hold: 150,
  flash: true, flashColor: "#2fd35a", chartDiv: 640, poll: 0,
};

const clamp = (v: unknown, lo: number, hi: number, d: number) =>
  typeof v === "number" && Number.isFinite(v) ? Math.min(hi, Math.max(lo, v)) : d;

/** Every value in the range the settings pane allows (localStorage can hold anything). */
export function normalized(s: Partial<Record<keyof Settings, unknown>>): Settings {
  const d = defaults;
  return {
    beepIn: s.beepIn === "cont" || s.beepIn === "cont+diode" || s.beepIn === "never" ? s.beepIn : d.beepIn,
    threshold: clamp(s.threshold, 1, 200, d.threshold),
    freq: clamp(s.freq, 150, 1250, d.freq),
    variable: typeof s.variable === "boolean" ? s.variable : d.variable,
    wave: s.wave === "square" || s.wave === "sawtooth" || s.wave === "triangle" || s.wave === "sine" ? s.wave : d.wave,
    vol: Math.round(clamp(s.vol, 0, 100, d.vol)),
    hold: Math.round(clamp(s.hold, 0, 1000, d.hold)),
    flash: typeof s.flash === "boolean" ? s.flash : d.flash,
    flashColor: typeof s.flashColor === "string" && /^#[0-9a-f]{6}$/i.test(s.flashColor) ? s.flashColor : d.flashColor,
    chartDiv: s.chartDiv === 160 || s.chartDiv === 320 || s.chartDiv === 640 ? s.chartDiv : d.chartDiv,
    poll: Math.round(clamp(s.poll, 0, 500, d.poll)),
  };
}

const KEY = "dm40-companion.settings";

/** Holds the current settings; changes are saved 0.5 s after the last one (sliders change many times a second). */
export class SettingsStore {
  private cur: Settings;
  private timer = 0;
  private listeners: ((s: Settings) => void)[] = [];

  constructor() {
    let raw: unknown = {};
    try {
      raw = JSON.parse(localStorage.getItem(KEY) ?? "{}");
    } catch {
      /* broken: defaults */
    }
    this.cur = normalized(typeof raw === "object" && raw ? raw : {});
    addEventListener("pagehide", () => this.flush());
  }

  get current() {
    return this.cur;
  }

  update(change: Partial<Settings>) {
    this.cur = normalized({ ...this.cur, ...change });
    clearTimeout(this.timer);
    this.timer = window.setTimeout(() => this.flush(), 500);
    for (const l of this.listeners) l(this.cur);
  }

  onChange(l: (s: Settings) => void) {
    this.listeners.push(l);
  }

  flush() {
    clearTimeout(this.timer);
    try {
      localStorage.setItem(KEY, JSON.stringify(this.cur));
    } catch {
      /* storage full or blocked */
    }
  }
}
