// The Alientek DM40 phone-app protocol over Bluetooth SPP (original firmware
// and opendm40). A port of src/DM40Companion/Protocol/Dm40Protocol.cs; keep
// the two in step.
//
//   request   AF 05 03 CMD LEN DATA.. CRC
//   response  DF <05 03 | FF FF> CMD LEN DATA.. CRC
//   CRC = (256 - sum of all bytes before it) mod 256

export const Cmd = {
  Discovery: 0x00, // -> 05 03 'A'|'B'|'C' (id FF FF)
  Version: 0x02, // -> boot, fw, hw (x10)
  Hold: 0x04,
  Rel: 0x05,
  Mode: 0x06,
  Measure: 0x09, // -> 11 bytes
} as const;

export function crc(bytes: ArrayLike<number>): number {
  let sum = 0;
  for (let i = 0; i < bytes.length; i++) sum += bytes[i];
  return (256 - (sum % 256)) % 256;
}

export function request(cmd: number, ...data: number[]): Uint8Array {
  const b = new Uint8Array(6 + data.length);
  b.set([0xaf, 0x05, 0x03, cmd, data.length]);
  b.set(data, 5);
  b[b.length - 1] = crc(b.subarray(0, b.length - 1));
  return b;
}

export const hex = (bytes: ArrayLike<number>) =>
  Array.from(bytes, (x) => x.toString(16).toUpperCase().padStart(2, "0")).join(" ");

/** Collects response frames (DF ...) from a byte stream; resyncs on garbage or a bad CRC. */
export class FrameParser {
  private buf: number[] = [];

  clear() {
    this.buf = [];
  }

  feed(data: ArrayLike<number>): Uint8Array[] {
    for (let i = 0; i < data.length; i++) this.buf.push(data[i]);
    const frames: Uint8Array[] = [];
    for (;;) {
      const s = this.buf.indexOf(0xdf);
      if (s < 0) {
        this.buf = [];
        break;
      }
      if (s > 0) this.buf.splice(0, s);
      if (this.buf.length < 5) break;
      const len = this.buf[4];
      if (len > 0xc2) {
        this.buf.shift();
        continue;
      }
      const total = 6 + len;
      if (this.buf.length < total) break;
      let sum = 0;
      for (let i = 0; i < total; i++) sum += this.buf[i];
      if (sum % 256 !== 0) {
        this.buf.shift(); // bad CRC: resync
        continue;
      }
      frames.push(Uint8Array.from(this.buf.splice(0, total)));
    }
    return frames;
  }
}

export type Fn = "V" | "A" | "R" | "Cont" | "Diode" | "C" | "Hz" | "Temp" | "Unknown";

export interface ModeInfo {
  mode: number;
  fn: Fn;
  /** Function key on the meter (0 V, 1 A, 2 Ω, 3 C, 4 diode/continuity, 5 Hz/°C), -1 unknown. */
  tab: number;
  /** Coupling for V and A: 0 DC, 1 AC, 2 AC+DC. */
  sub: number;
  /** Unit per prefix step (format byte bits 4-5). */
  units: string[];
  /** SI value of one unit of prefix step 0. */
  base: number;
  auto: boolean;
  /** SI unit of the chart axis. */
  baseUnit: string;
}

/** Mode byte: bits 0-2 group, bits 3-5 range, bits 6-7 sub-mode. Groups 3-5 are inferred by opendm40. */
export function modeInfo(m: number): ModeInfo {
  const g = m & 7,
    r = (m >> 3) & 7,
    sub = m >> 6;
  const mk = (fn: Fn, tab: number, s: number, units: string[], base: number, auto: boolean, baseUnit: string): ModeInfo => ({
    mode: m, fn, tab, sub: s, units, base, auto, baseUnit,
  });
  if (g === 0) return mk("V", 0, sub, ["mV", "V"], 1e-3, r >= 5, "V");
  if (g === 1) return mk("A", 1, sub, ["µA", "mA", "A"], 1e-6, r >= 6, "A");
  if (g === 2) return mk("R", 2, sub, ["Ω", "kΩ", "MΩ"], 1, r === 6, "Ω");
  switch (m) {
    case 0x03: return mk("C", 3, 0, ["nF", "µF", "mF"], 1e-9, true, "F");
    case 0x44: return mk("Cont", 4, 0, ["Ω", "kΩ"], 1, true, "Ω");
    case 0x04: return mk("Diode", 4, 0, ["V"], 1, true, "V");
    case 0x05: return mk("Hz", 5, 0, ["Hz", "kHz", "MHz"], 1, true, "Hz");
    case 0x45: return mk("Temp", 5, 0, ["°C"], 1, true, "°C");
    default: return mk("Unknown", -1, 0, [""], 1, true, "");
  }
}

export interface Reading {
  /** No value (value FFFF with format byte 0). */
  none: boolean;
  /** Overload: the meter shows 0L. */
  ol: boolean;
  /** The digits as the meter shows them, e.g. "3.3012". */
  text: string;
  /** The value in SI units. */
  si: number;
  unit: string;
  /** SI value of one count. */
  resolution: number;
}

/**
 * Format byte: bit 0 sign, bits 1-3 decimals, bits 4-5 prefix step (x1000
 * from the group's base unit), bit 7 (continuity) the value was sent minus
 * 0xFFF0. Value 0xFFFF = OL, or no value if the format byte is 0.
 */
export function decodeReading(fmt: number, raw: number, units: string[], base: number): Reading {
  const dec = (fmt >> 1) & 7,
    pre = (fmt >> 4) & 3;
  const unit = units[Math.min(pre, units.length - 1)];
  if (raw === 0xffff)
    return fmt === 0
      ? { none: true, ol: false, text: "", si: NaN, unit, resolution: 0 }
      : { none: false, ol: true, text: "", si: Infinity, unit, resolution: 0 };
  const n = raw + (fmt & 0x80 ? 0xfff0 : 0);
  const neg = (fmt & 1) !== 0;
  const text = (neg ? "-" : "") + (n / 10 ** dec).toFixed(dec);
  const step = 10 ** (pre * 3 - dec) * base;
  return { none: false, ol: false, text, si: (neg ? -1 : 1) * n * step, unit, resolution: step };
}

export interface Measurement {
  mode: ModeInfo;
  hold: boolean;
  rel: boolean;
  battery: number;
  main: Reading;
  value2: Reading;
  value3: Reading;
}

const OhmUnits = ["Ω", "kΩ", "MΩ"];
const HzUnits = ["Hz", "kHz", "MHz"];

/** Response to cmd 09: DF 05 03 09 0B | mode flags fmt2 fmt3 fmtMain v2 v3 main | crc. */
export function decodeMeasurement(f: Uint8Array): Measurement | null {
  if (f.length < 17 || f[3] !== Cmd.Measure || f[4] !== 11) return null;
  const mi = modeInfo(f[5]);
  const flags = f[6];
  const v2 = f[10] | (f[11] << 8),
    v3 = f[12] | (f[13] << 8),
    main = f[14] | (f[15] << 8);
  const ac = (mi.fn === "V" || mi.fn === "A") && mi.sub === 1;
  const u2 = ac ? HzUnits : mi.units;
  const u3 = ac || mi.fn === "Hz" ? ["%"] : mi.fn === "Diode" ? OhmUnits : mi.fn === "Temp" ? ["°F"] : mi.units;
  const b2 = ac ? 1 : mi.base;
  const b3 = ac || mi.fn === "Hz" || mi.fn === "Diode" || mi.fn === "Temp" ? 1 : mi.base;
  return {
    mode: mi,
    hold: (flags & 0x80) !== 0,
    rel: (flags & 0x20) !== 0,
    battery: flags & 7,
    main: decodeReading(f[9], main, mi.units, mi.base),
    value2: decodeReading(f[7], v2, u2, b2),
    value3: decodeReading(f[8], v3, u3, b3),
  };
}

export const ModeBytes = {
  DcV: 0x28, AcV: 0x68, DcA: 0x31, AcA: 0x71, Ohm: 0x32,
  Cap: 0x03, Cont: 0x44, Diode: 0x04, Hz: 0x05, Temp: 0x45,
} as const;

const isAc = (m: Measurement) => (m.mode.fn === "V" || m.mode.fn === "A") && m.mode.sub === 1;
const isAcDc = (m: Measurement) => (m.mode.fn === "V" || m.mode.fn === "A") && m.mode.sub === 2;

/** Aux1, top left: AC frequency, AC+DC the AC part, °C the meter's temperature. Null when not shown. */
export function aux1(m: Measurement): Reading | null {
  return (isAc(m) || isAcDc(m) || m.mode.fn === "Temp") && !m.value2.none ? m.value2 : null;
}

/** Aux2, top right: duty cycle (AC, Hz), AC+DC the DC part, diode resistance, °F. Null when not shown. */
export function aux2(m: Measurement): Reading | null {
  const fn = m.mode.fn;
  if ((isAc(m) || isAcDc(m) || fn === "Hz" || fn === "Diode" || fn === "Temp") && !m.value3.none) return m.value3;
  // °C without a probe: the meter shows 0L in °F as well (user, from the meter).
  if (fn === "Temp") return { none: false, ol: true, text: "", si: Infinity, unit: "°F", resolution: 0 };
  return null;
}

/** The mode a function key selects; pressing it again toggles DC/AC, diode/continuity, Hz/°C. */
export function modeForTab(tab: number, cur: ModeInfo | null): number {
  switch (tab) {
    case 0: return cur?.fn === "V" && cur.sub === 0 ? ModeBytes.AcV : ModeBytes.DcV;
    case 1: return cur?.fn === "A" && cur.sub === 0 ? ModeBytes.AcA : ModeBytes.DcA;
    case 2: return ModeBytes.Ohm;
    case 3: return ModeBytes.Cap;
    case 4: return cur?.fn === "Cont" ? ModeBytes.Diode : ModeBytes.Cont;
    default: return cur?.fn === "Hz" ? ModeBytes.Temp : ModeBytes.Hz;
  }
}

export const fnName: Record<Fn, string> = {
  V: "Voltage", A: "Current", R: "Resistance", Cont: "Continuity", Diode: "Diode",
  C: "Capacitance", Hz: "Frequency", Temp: "Temperature", Unknown: "Unknown",
};
