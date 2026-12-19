// Mirrors tests/DM40Companion.Tests/ProtocolTests.cs: the same frames must decode the same.
import { describe, expect, it } from "vitest";
import { beepFrequency } from "./beep";
import { defaults as defaultBeep } from "./settings";
import { Cmd, FrameParser, ModeBytes, aux1, aux2, crc, decodeMeasurement, modeInfo, modeForTab, request } from "./protocol";

function frame(cmd: number, ...data: number[]) {
  const b = [0xdf, 0x05, 0x03, cmd, data.length, ...data];
  b.push(crc(b));
  return Uint8Array.from(b);
}

const meas = (mode: number, fmt: number, raw: number, flags = 4) =>
  decodeMeasurement(frame(9, mode, flags, 0, 0, fmt, 0xff, 0xff, 0xff, 0xff, raw & 255, raw >> 8))!;

describe("requests", () => {
  it("match the documented frames", () => {
    expect([...request(Cmd.Measure)]).toEqual([0xaf, 0x05, 0x03, 0x09, 0x00, 0x40]);
    expect([...request(Cmd.Discovery)]).toEqual([0xaf, 0x05, 0x03, 0x00, 0x00, 0x49]);
    expect([...request(Cmd.Hold, 1)]).toEqual([0xaf, 0x05, 0x03, 0x04, 0x01, 0x01, 0x43]);
  });
});

describe("parser", () => {
  it("handles split frames, garbage and a bad CRC", () => {
    const p = new FrameParser();
    const good = frame(2, 10, 26, 10);
    const bad = frame(2, 1, 2, 3);
    bad[bad.length - 1] ^= 0xff;
    const stream = [0x00, 0x13, 0x37, ...bad, ...good];
    expect(p.feed(stream.slice(0, 7))).toEqual([]);
    expect(p.feed(stream.slice(7))).toEqual([good]);
  });
});

describe("measurement", () => {
  it("continuity", () => {
    const m = meas(0x44, 0x04, 1234);
    expect(m.mode.fn).toBe("Cont");
    expect(m.main.text).toBe("12.34");
    expect(m.main.unit).toBe("Ω");
    expect(m.main.si).toBeCloseTo(12.34, 6);
  });

  it("continuity above FFF0 uses bit 7", () => {
    expect(meas(0x44, 0x80 | 0x04, 5).main.si).toBeCloseTo((0xfff0 + 5) / 100, 6);
  });

  it("overload and no value", () => {
    expect(meas(0x44, 0x04, 0xffff).main.ol).toBe(true);
    expect(meas(0x44, 0x00, 0xffff).main.none).toBe(true);
  });

  it("DC volt in the mV group", () => {
    const m = meas(0x28, 0x18, 33012);
    expect(m.mode.fn).toBe("V");
    expect(m.mode.auto).toBe(true);
    expect(m.main.text).toBe("3.3012");
    expect(m.main.unit).toBe("V");
    expect(m.main.si).toBeCloseTo(3.3012, 6);
    expect(m.main.resolution).toBeCloseTo(1e-4, 9);
  });

  it("negative milliamps", () => {
    const m = meas(0x31, 0x16 | 1, 12345);
    expect(m.main.text).toBe("-12.345");
    expect(m.main.unit).toBe("mA");
    expect(m.main.si).toBeCloseTo(-0.012345, 9);
  });

  it("capacitance in nF", () => {
    const m = meas(0x03, 0x02, 1000);
    expect(m.main.text).toBe("100.0");
    expect(m.main.unit).toBe("nF");
    expect(m.main.si * 1e9).toBeCloseTo(100, 9);
  });

  it("diode value 3 is a resistance", () => {
    const m = decodeMeasurement(frame(9, 0x04, 4, 0, 0x12, 0x08, 0xff, 0xff, 0xd2, 0x04, 0x02, 0x16))!;
    expect(m.main.text).toBe("0.5634");
    expect(m.value3.text).toBe("123.4");
    expect(m.value3.unit).toBe("kΩ");
  });

  it("AC voltage: frequency and duty", () => {
    const m = decodeMeasurement(frame(9, 0x68, 4, 0x04, 0x02, 0x18, 0x88, 0x13, 0x6f, 0x01, 0x02, 0x16))!;
    expect(m.value2.text).toBe("50.00");
    expect(m.value2.unit).toBe("Hz");
    expect(m.value3.text).toBe("36.7");
    expect(m.value3.unit).toBe("%");
  });
});

describe("beep decision", () => {
  it("beeps only in continuity below the threshold", () => {
    expect(beepFrequency(meas(0x44, 0x04, 1234), defaultBeep)).toBe(1000); // 12.34 Ω
    expect(beepFrequency(meas(0x44, 0x04, 9000), defaultBeep)).toBeNull(); // 90 Ω
    expect(beepFrequency(meas(0x44, 0x04, 0xffff), defaultBeep)).toBeNull(); // OL
    expect(beepFrequency(meas(0x32, 0x02, 5), defaultBeep)).toBeNull(); // 0.5 Ω in Ω mode
  });

  it("diode short only when enabled", () => {
    const short = meas(0x04, 0x08, 120); // 0.0120 V
    expect(beepFrequency(short, defaultBeep)).toBeNull();
    expect(beepFrequency(short, { ...defaultBeep, beepIn: "cont+diode" })).toBe(1000);
  });

  it("never beeps when switched off", () => {
    expect(beepFrequency(meas(0x44, 0x04, 1234), { ...defaultBeep, beepIn: "never" })).toBeNull();
  });

  it("variable pitch rises as the resistance falls", () => {
    const s = { ...defaultBeep, variable: true };
    expect(beepFrequency(meas(0x44, 0x04, 0), s)).toBeCloseTo(1600, 6);
    expect(beepFrequency(meas(0x44, 0x04, 6600), s)).toBeCloseTo(1000 * (1.6 - 0.8 * (66 / 67)), 6);
  });
});

describe("aux readouts", () => {
  it("diode shows value 3 as Aux2 only", () => {
    const m = decodeMeasurement(frame(9, 0x04, 4, 0, 0x12, 0x08, 0xff, 0xff, 0xd2, 0x04, 0x02, 0x16))!;
    expect(aux1(m)).toBeNull();
    expect(aux2(m)!.text).toBe("123.4");
  });

  it("DC voltage has none", () => {
    const m = decodeMeasurement(frame(9, 0x28, 4, 0x18, 0x18, 0x18, 0x10, 0x00, 0x10, 0x00, 0x02, 0x16))!;
    expect(aux1(m)).toBeNull();
    expect(aux2(m)).toBeNull();
  });

  it("temperature without a probe shows 0L in °F", () => {
    const m = meas(0x45, 0x02, 0xffff);
    expect(m.main.ol).toBe(true);
    expect(aux2(m)!.ol).toBe(true);
    expect(aux2(m)!.unit).toBe("°F");
  });

  it("missing values are not shown", () => {
    expect(aux1(meas(0x68, 0x18, 23012))).toBeNull();
  });
});

describe("function keys", () => {
  it("toggle DC/AC, continuity/diode and Hz/°C", () => {
    expect(modeForTab(0, null)).toBe(ModeBytes.DcV);
    expect(modeForTab(0, modeInfo(ModeBytes.DcV))).toBe(ModeBytes.AcV);
    expect(modeForTab(0, modeInfo(ModeBytes.AcV))).toBe(ModeBytes.DcV);
    expect(modeForTab(4, modeInfo(ModeBytes.Cont))).toBe(ModeBytes.Diode);
    expect(modeForTab(4, modeInfo(ModeBytes.Diode))).toBe(ModeBytes.Cont);
    expect(modeForTab(5, modeInfo(ModeBytes.Hz))).toBe(ModeBytes.Temp);
    expect(modeInfo(ModeBytes.Temp).tab).toBe(5);
  });
});
