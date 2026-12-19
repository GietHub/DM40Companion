// Mirrors parts of tests/DM40Companion.Tests/LogicTests.cs and ConnectionTests.cs.
import { describe, expect, it } from "vitest";
import { ChartModel, formatSi } from "./chart";
import { MeterConnection } from "./connection";
import { FakeMeter } from "./fakemeter";
import { Cmd, ModeBytes, crc, decodeMeasurement, type Measurement } from "./protocol";
import { normalized } from "./settings";

function meas(mode: number, fmt: number, raw: number, flags = 4): Measurement {
  const b = [0xdf, 0x05, 0x03, 9, 11, mode, flags, 0, 0, fmt, 0xff, 0xff, 0xff, 0xff, raw & 255, raw >> 8];
  b.push(crc(b));
  return decodeMeasurement(Uint8Array.from(b))!;
}

describe("chart model", () => {
  it("a gap counts as at most 500 ms", () => {
    const c = new ChartModel();
    c.add(meas(0x28, 0x18, 1000), 0);
    c.add(meas(0x28, 0x18, 1000), 100);
    expect(c.time).toBe(100);
    c.add(meas(0x28, 0x18, 1000), 10_000);
    expect(c.time).toBe(600);
  });

  it("OL gives no point and moves the chart at most 100 ms", () => {
    const c = new ChartModel();
    c.add(meas(0x44, 0x04, 100), 0);
    expect(c.add(meas(0x44, 0x04, 0xffff), 200).point).toBeNull();
    const r = c.add(meas(0x44, 0x04, 100), 400);
    expect(r.point!.t).toBe(100);
  });

  it("no points while HOLD is on; a new function resets", () => {
    const c = new ChartModel();
    c.add(meas(0x28, 0x18, 1000), 0);
    expect(c.add(meas(0x28, 0x18, 1000, 0x84), 100).point).toBeNull();
    expect(c.add(meas(0x03, 0x02, 1000), 200).reset).toBe(true);
    expect(c.min!.unit).toBe("nF");
  });

  it("tracks min and max", () => {
    const c = new ChartModel();
    for (const [i, v] of [5, 1, 9, 3].entries()) c.add(meas(0x28, 0x18, v), i * 100);
    expect(c.min!.text).toBe("0.0001");
    expect(c.max!.text).toBe("0.0009");
  });
});

describe("formatSi", () => {
  it("uses SI prefixes", () => {
    expect(formatSi(3.3012, "V")).toBe("3.301V");
    expect(formatSi(0.012345, "A")).toBe("12.35mA");
    expect(formatSi(2.2e-7, "F")).toBe("220.0nF");
    expect(formatSi(Infinity, "V")).toBe("—");
  });
});

describe("settings", () => {
  it("clamps hand-edited values", () => {
    const s = normalized({ threshold: 0, freq: 99999, wave: "bogus", vol: -5, chartDiv: 100, flashColor: "red" });
    expect(s.threshold).toBe(1);
    expect(s.freq).toBe(1250);
    expect(s.wave).toBe("square");
    expect(s.vol).toBe(0);
    expect(s.chartDiv).toBe(640);
    expect(s.flashColor).toBe("#2fd35a");
  });
});

describe("connection against the simulated meter", () => {
  const until = async (ok: () => boolean, ms = 3000) => {
    const end = Date.now() + ms;
    while (!ok()) {
      if (Date.now() > end) throw new Error("timeout");
      await new Promise((r) => setTimeout(r, 10));
    }
  };

  it("connects, polls, and sends HOLD and a function", async () => {
    const fake = new FakeMeter(false);
    fake.latency = 1;
    const c = new MeterConnection(fake, () => 0);
    const got: Measurement[] = [];
    c.onMeasure = (m) => got.push(m);
    c.start();
    await until(() => got.length >= 3);
    expect(c.connected).toBe(true);
    expect(got[0].mode.fn).toBe("Cont");

    c.send(Cmd.Hold, 1);
    await until(() => got[got.length - 1].hold);
    c.send(Cmd.Mode, ModeBytes.DcV);
    await until(() => got[got.length - 1].mode.fn === "V");
    expect(got[got.length - 1].hold).toBe(false);
    await c.stop();
    expect(c.connected).toBe(false);
  });

  it("reconnects after the meter stops answering", async () => {
    const fake = new FakeMeter(false);
    fake.latency = 1;
    const c = new MeterConnection(fake, () => 0);
    let n = 0, drops = 0;
    c.onMeasure = () => n++;
    c.onConnected = (on) => { if (!on) drops++; };
    c.start();
    await until(() => n > 0);
    fake.latency = 5000; // no answers within the timeout
    await until(() => drops === 1, 4000);
    fake.latency = 1;
    const before = n;
    await until(() => n > before, 4000);
    await c.stop();
  }, 10_000);
});
