import type { Measurement } from "./protocol";
import type { Settings } from "./settings";

/** Same decision as BeepEngine.BeepFrequency in the Windows app: only continuity (optionally a diode short). */
export function beepFrequency(m: Measurement, s: Settings): number | null {
  if (m.main.none || m.main.ol || s.beepIn === "never") return null;
  const v = m.main.si;
  if (m.mode.fn === "Cont" && v < s.threshold)
    // Optional: the pitch rises as the resistance falls (up to 1.6x at 0 Ω).
    return s.variable ? s.freq * (1.6 - 0.8 * Math.min(1, Math.max(0, v / s.threshold))) : s.freq;
  if (s.beepIn === "cont+diode" && m.mode.fn === "Diode" && v < 0.05) return s.freq;
  return null;
}

/**
 * The beep on Web Audio. The tone is switched with the audio clock, not
 * with timers: each beep reading sets the gain on now and schedules it off
 * after the hold time. Timers are throttled in a background tab, the audio
 * clock is not. The AudioContext only runs after a click or key press on
 * the page (autoplay rules): call resume() from one.
 */
export class BeepEngine {
  private ctx: AudioContext | null = null;
  private osc: OscillatorNode | null = null;
  private gain: GainNode | null = null;
  private untilMs = 0;
  private alarm = false;
  private offTimer = 0;
  private _muted = false;

  /** The alarm (tone + visual) went on or off. */
  onAlarm: (on: boolean) => void = () => {};
  /** The audio state changed (running / suspended). */
  onAudioState: () => void = () => {};
  connected = false;

  constructor(private settings: () => Settings) {}

  private ensure() {
    if (this.ctx) return;
    this.ctx = new AudioContext({ latencyHint: "interactive" });
    this.gain = new GainNode(this.ctx, { gain: 0 });
    this.osc = new OscillatorNode(this.ctx, { type: this.settings().wave, frequency: this.settings().freq });
    this.osc.connect(this.gain).connect(this.ctx.destination);
    this.osc.start();
    this.ctx.onstatechange = () => this.onAudioState();
  }

  /** Create or resume the audio; works only from a user gesture (or when the browser allows autoplay). */
  async resume() {
    this.ensure();
    if (this.ctx!.state !== "running") {
      try {
        await this.ctx!.resume();
      } catch {
        /* not allowed yet */
      }
    }
    this.onAudioState();
  }

  get running() {
    return this.ctx?.state === "running";
  }

  get info(): string {
    if (!this.ctx) return "Audio not started";
    const ms = Math.round((this.ctx.baseLatency + (this.ctx.outputLatency || 0)) * 1000);
    return `Audio: ${this.ctx.state}, ${this.ctx.sampleRate} Hz, output latency ≈ ${ms} ms`;
  }

  get muted() {
    return this._muted;
  }

  set muted(on: boolean) {
    this._muted = on;
    if (on && this.ctx && this.gain) {
      this.gain.gain.cancelScheduledValues(this.ctx.currentTime);
      this.gain.gain.setTargetAtTime(0, this.ctx.currentTime, 0.003);
    }
  }

  get active() {
    return this.alarm;
  }

  /** A new reading: called first, before anything goes to the screen. */
  update(m: Measurement) {
    const f = this.connected ? beepFrequency(m, this.settings()) : null;
    if (f != null) this.sound(f, Math.max(this.settings().hold, 30), true);
    // The off timer may be throttled (background tab): readings are not, so check here too.
    else if (this.alarm && performance.now() >= this.untilMs) this.setAlarm(false);
  }

  test() {
    this.ensure();
    this.sound(this.settings().freq, 600, false);
  }

  /** Silence now (disconnect, demo switched). */
  silence() {
    this.untilMs = 0;
    if (this.ctx && this.gain) {
      this.gain.gain.cancelScheduledValues(this.ctx.currentTime);
      this.gain.gain.setTargetAtTime(0, this.ctx.currentTime, 0.003);
    }
    this.setAlarm(false);
  }

  private sound(freq: number, ms: number, alarm: boolean) {
    const { ctx, osc, gain } = this;
    if (ctx && osc && gain && !this._muted) {
      const s = this.settings();
      const t = ctx.currentTime;
      // Square and sawtooth are much louder than sine at the same amplitude.
      const level = (s.vol / 100) * (s.wave === "sine" || s.wave === "triangle" ? 0.7 : 0.3);
      osc.type = s.wave;
      osc.frequency.setValueAtTime(freq, t);
      gain.gain.cancelScheduledValues(t);
      gain.gain.setTargetAtTime(level, t, 0.002); // ~2 ms ramps: no clicks
      gain.gain.setTargetAtTime(0, t + ms / 1000, 0.002);
    }
    if (!alarm) return;
    // The screen follows with a timer; that may lag in a background tab, the tone does not.
    this.untilMs = performance.now() + ms;
    this.setAlarm(true);
    clearTimeout(this.offTimer);
    this.offTimer = window.setTimeout(() => this.check(), ms + 5);
  }

  private check() {
    const left = this.untilMs - performance.now();
    if (left > 0) this.offTimer = window.setTimeout(() => this.check(), left + 5);
    else this.setAlarm(false);
  }

  private setAlarm(on: boolean) {
    if (on === this.alarm) return;
    this.alarm = on;
    this.onAlarm(on);
  }
}
