import { Cmd, ModeBytes, crc } from "./protocol";
import type { Transport } from "./transport";

// The tour: mode and how long it stays (ms). Continuity first, with two short/sweep cycles.
const TourSteps: [number, number][] = [
  [ModeBytes.Cont, 12000], [ModeBytes.DcV, 6000], [ModeBytes.AcV, 6000], [ModeBytes.Cap, 10000],
  [ModeBytes.Diode, 6000], [ModeBytes.Ohm, 5000], [ModeBytes.Hz, 5000], [ModeBytes.Temp, 5000],
];
const TourMs = TourSteps.reduce((a, [, ms]) => a + ms, 0);

/**
 * A simulated DM40 on the original firmware (port of FakeMeter.cs), for the
 * demo. It answers only binary frames, like the original firmware. With
 * `tour` it walks through the functions by itself until the app sends a
 * command (a function key, HOLD, REL): then the user takes over.
 * Its reply delay uses setTimeout, so in a background tab the demo is
 * throttled by the browser where a real meter would not be.
 */
export class FakeMeter implements Transport {
  readonly label = "Simulated meter";
  onData: (bytes: Uint8Array) => void = () => {};
  onLost: (why: string) => void = () => {};
  mode: number = ModeBytes.Cont;
  holdOn = false;
  relOn = false;
  latency = 25;
  private isOpen = false;
  private modeSince = performance.now();
  private tourStart = performance.now();

  constructor(public tour = true) {}

  async open() {
    this.isOpen = true;
    this.tourStart = performance.now();
  }

  async close() {
    this.isOpen = false;
  }

  async write(u8: Uint8Array) {
    if (!this.isOpen || u8.length < 6 || u8[0] !== 0xaf) return;
    const cmd = u8[3], arg = u8.length > 6 ? u8[5] : 0;
    let id = [0x05, 0x03];
    let data: number[] | null = null;
    if (cmd === Cmd.Hold || cmd === Cmd.Rel || cmd === Cmd.Mode) this.tour = false;
    switch (cmd) {
      case Cmd.Discovery: data = [0x05, 0x03, "A".charCodeAt(0)]; id = [0xff, 0xff]; break;
      case Cmd.Version: data = [10, 26, 10]; break;
      case Cmd.Hold: this.holdOn = arg !== 0; data = [0]; break;
      case Cmd.Rel: if (!this.holdOn) this.relOn = arg !== 0; data = [0]; break; // REL ignored during HOLD
      case Cmd.Mode: this.setMode(arg); data = [0]; break;
      case Cmd.Measure: data = this.measurement(); break;
    }
    if (!data) return;
    const f = [0xdf, ...id, cmd, data.length, ...data];
    f.push(crc(f));
    setTimeout(() => this.isOpen && this.onData(Uint8Array.from(f)), this.latency);
  }

  private setMode(m: number) {
    this.mode = m;
    this.holdOn = this.relOn = false;
    this.modeSince = performance.now();
  }

  private tourStep() {
    let t = (performance.now() - this.tourStart) % TourMs;
    let mode = TourSteps[TourSteps.length - 1][0];
    for (const [m, ms] of TourSteps) {
      if (t < ms) {
        mode = m;
        break;
      }
      t -= ms;
    }
    if (mode !== this.mode) this.setMode(mode);
  }

  private measurement(): number[] {
    if (this.tour) this.tourStep();
    const now = performance.now();
    const t = now / 1000;
    const jit = (k: number) => Math.round((Math.random() - 0.5) * k);
    const M = this.mode;
    let fmt: number, raw: number;
    if (M === ModeBytes.Cont) {
      // Probes touch now and then: OL, a short (0.42 Ω), a sweep 5..65 Ω.
      const ph = ((now - this.modeSince) / 1000) % 6;
      fmt = 0x04; // 2 decimals, Ω
      raw = ph < 1.5 || (ph > 2.5 && ph < 3.2) || ph >= 4.5 ? 0xffff
        : ph < 2.5 ? 42 + jit(6)
        : 3500 + Math.trunc(3000 * Math.sin(t * 3)) + jit(40);
    } else if (M === ModeBytes.Cap) {
      // A capacitor that charges: climbs to 100.0 nF in 3 s, then OL for 2 s.
      const ph = ((now - this.modeSince) / 1000) % 5;
      fmt = 0x02;
      raw = ph < 3 ? Math.trunc(1000 * (1 - Math.exp(-ph * 1.5))) + jit(2) : 0xffff;
    } else if ((M & 7) === 0) {
      const ac = M >> 6 !== 0;
      fmt = ac ? 0x14 : 0x18;
      raw = ac ? 23012 + Math.trunc(40 * Math.sin(t * 0.9)) + jit(30) : 33012 + Math.trunc(60 * Math.sin(t * 1.3)) + jit(6);
    } else if ((M & 7) === 1) [fmt, raw] = [0x16, 12345 + jit(20)];
    else if ((M & 7) === 2) [fmt, raw] = [0x18, 47012 + jit(8)];
    else if (M === ModeBytes.Diode) [fmt, raw] = [0x08, 5634 + jit(4)];
    else if (M === ModeBytes.Hz) [fmt, raw] = [0x04, 5000 + jit(4)];
    else [fmt, raw] = [0x02, 234 + jit(2)];
    const flags = (this.holdOn ? 0x80 : 0) | (this.relOn ? 0x20 : 0) | 4;
    // Small readouts (manual 2.2.3): value 2 = Aux1, value 3 = Aux2.
    let fmt2 = 0, fmt3 = 0, v2 = 0xffff, v3 = 0xffff;
    const ac = ((M & 7) === 0 || (M & 7) === 1) && M >> 6 === 1;
    if (M === ModeBytes.Diode) [fmt3, v3] = [0x12, 1234 + jit(6)]; // resistance, 1 decimal, kΩ
    else if (ac) [fmt2, v2, fmt3, v3] = [0x04, 5000 + jit(2), 0x02, 500 + jit(2)]; // 50.00 Hz, 50.0 %
    else if (M === ModeBytes.Hz) [fmt3, v3] = [0x02, 367 + jit(2)]; // duty 36.7 %
    else if (M === ModeBytes.Temp) [fmt2, v2, fmt3, v3] = [0x02, 214, 0x02, Math.round((raw / 10 * 1.8 + 32) * 10)];
    return [M, flags, fmt2, fmt3, fmt, v2 & 255, v2 >> 8, v3 & 255, v3 >> 8, raw & 255, raw >> 8];
  }
}
