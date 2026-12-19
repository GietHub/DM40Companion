import { Cmd, FrameParser, decodeMeasurement, hex, request, type Measurement } from "./protocol";
import type { Transport } from "./transport";

export const MeasureTimeoutMs = 500;
export const MissesBeforeReconnect = 3;

export type StatusKind = "ok" | "search" | "warn" | "off";

const cmdName = (cmd: number) =>
  cmd === Cmd.Hold ? "HOLD" : cmd === Cmd.Rel ? "REL" : cmd === Cmd.Mode ? "function" : `cmd ${cmd}`;

/**
 * Keeps the connection and polls readings, like MeterConnection.cs, on one
 * port (the browser has no port list to search). The next request goes out
 * as soon as an answer arrives: no timers on the normal path, because the
 * browser throttles timers in a background tab. Timers are only used for
 * timeouts, the poll interval and the reconnect pause.
 */
export class MeterConnection {
  onStatus: (kind: StatusKind, text: string) => void = () => {};
  onLog: (text: string, error?: boolean) => void = () => {};
  onMeasure: (m: Measurement) => void = () => {};
  onConnected: (on: boolean) => void = () => {};

  connected = false;
  last: Measurement | null = null;
  private parser = new FrameParser();
  private pending: { cmd: number; resolve: (f: Uint8Array | null) => void } | null = null;
  private cmds: { cmd: number; data: number[] }[] = [];
  private verify: { cmd: number; want: boolean; n: number } | null = null;
  private stopped = false;
  private drop = false;
  private wake: (() => void) | null = null;
  private done: Promise<void> | null = null;

  constructor(private t: Transport, private poll: () => number) {
    t.onData = (bytes) => {
      for (const f of this.parser.feed(bytes)) {
        if (this.pending && f[3] === this.pending.cmd) this.pending.resolve(f);
      }
    };
    t.onLost = (why) => {
      this.drop = true;
      this.onLog("Link lost: " + why, true);
      this.pending?.resolve(null);
    };
  }

  start() {
    this.done = this.run();
  }

  async stop() {
    this.stopped = true;
    this.pending?.resolve(null);
    this.wake?.();
    await this.done;
  }

  /** Queue a command; it is sent before the next reading. */
  send(cmd: number, ...data: number[]) {
    if (!this.connected) {
      this.onLog("Not connected", true);
      return;
    }
    this.cmds.push({ cmd, data });
  }

  reconnect() {
    this.drop = true;
    this.pending?.resolve(null);
    this.wake?.();
    this.onLog("Reconnecting");
  }

  private setConnected(on: boolean) {
    if (this.connected === on) return;
    this.connected = on;
    if (!on) this.last = null;
    this.onConnected(on);
  }

  private async run() {
    let known = false; // a session worked before: retry fast (the meter left its multimeter page)
    while (!this.stopped) {
      this.drop = false;
      this.onStatus("search", `Connecting to ${this.t.label}…`);
      let model: string | null = null;
      try {
        await this.t.open();
        model = await this.discover();
      } catch (e) {
        this.onLog(`${this.t.label}: ${errText(e)}`, true);
      }
      if (model && !this.stopped) {
        known = true;
        await this.session(model);
      } else if (!this.stopped) {
        if (!model) this.onLog("No answer from a DM40");
        this.onStatus("search", known
          ? "Waiting for the meter… (is it on the multimeter page?)"
          : "No answer from a DM40 on this port. Is it the meter's outgoing port, and the meter on its multimeter page? Retrying…");
      }
      await this.t.close();
      if (!this.stopped) await this.sleep(known ? 300 : 2000);
    }
    this.setConnected(false);
  }

  private async discover(): Promise<string | null> {
    for (let i = 0; i < 2 && !this.stopped && !this.drop; i++) {
      const f = await this.request(Cmd.Discovery, [], 1500);
      if (f && f.length >= 9) return String.fromCharCode(f[7]);
    }
    return null;
  }

  private async session(model: string) {
    this.onLog(`DM40${model} found on ${this.t.label}`);
    const base = `Connected: DM40${model}`;
    let misses = 0, n = 0, rttSum = 0, since = performance.now();
    try {
      const ver = await this.request(Cmd.Version, [], 800);
      if (ver && ver.length >= 9) this.onLog(`Firmware V${(ver[6] / 10).toFixed(1)}`);
      this.onStatus("ok", base);
      this.setConnected(true);
      while (!this.stopped && !this.drop) {
        for (let c; (c = this.cmds.shift()); ) await this.runCommand(c.cmd, c.data);
        const t0 = performance.now();
        const f = await this.request(Cmd.Measure, [], MeasureTimeoutMs);
        const m = f ? decodeMeasurement(f) : null;
        if (m) {
          misses = 0;
          n++;
          rttSum += performance.now() - t0;
          this.last = m;
          this.verifyCommand(m);
          this.onMeasure(m);
          if (performance.now() - since >= 1000) {
            this.onStatus("ok", `${base} · ${n} readings/s · ${Math.round(rttSum / n)} ms`);
            n = 0; rttSum = 0; since = performance.now();
          }
        } else if (this.stopped || this.drop) break;
        else if (++misses >= MissesBeforeReconnect) {
          // The original firmware switches Bluetooth off outside the multimeter page.
          this.onLog("No more readings (other page on the meter?): reconnecting");
          break;
        }
        const poll = this.poll();
        if (poll > 0) await this.sleep(poll);
      }
    } catch (e) {
      this.onLog("Connection lost: " + errText(e), true);
    }
    // A command that was not sent any more must not fire on the next connection.
    this.cmds = [];
    this.verify = null;
    this.setConnected(false);
    if (!this.stopped) this.onStatus("search", "Connection lost, reconnecting…");
  }

  /**
   * Send a request and wait for the answer with the same command byte.
   * Unread input is dropped first: a late answer to the previous request
   * must not be taken for this one.
   */
  private request(cmd: number, data: number[], timeoutMs: number): Promise<Uint8Array | null> {
    this.parser.clear();
    this.pending?.resolve(null);
    return new Promise((resolve) => {
      const timer = setTimeout(() => done(null), timeoutMs);
      const done = (f: Uint8Array | null) => {
        clearTimeout(timer);
        if (this.pending?.resolve === done) this.pending = null;
        resolve(f);
      };
      this.pending = { cmd, resolve: done };
      this.t.write(request(cmd, ...data)).catch((e) => {
        this.onLog("Write: " + errText(e), true);
        this.drop = true;
        done(null);
      });
    });
  }

  private async runCommand(cmd: number, data: number[]) {
    this.onLog(`> ${cmdName(cmd)}: ${hex(request(cmd, ...data))}`);
    const r = await this.request(cmd, data, 800);
    if (!r) {
      this.onLog(`  ${cmdName(cmd)}: no answer`, true);
      return;
    }
    const status = r.length > 5 ? r[5] : 0xff;
    this.onLog(`< ${cmdName(cmd)}: ${hex(r)} ${status === 0 ? "(OK)" : `(status ${status})`}`, status !== 0);
    // Check a few readings later whether the meter really took it.
    if (cmd === Cmd.Hold || cmd === Cmd.Rel) this.verify = { cmd, want: data.length > 0 && data[0] !== 0, n: 0 };
  }

  private verifyCommand(m: Measurement) {
    const v = this.verify;
    if (!v) return;
    const got = v.cmd === Cmd.Hold ? m.hold : m.rel;
    if (got === v.want) {
      this.verify = null;
      return;
    }
    if (v.n + 1 < 4) {
      v.n++;
      return;
    }
    this.verify = null;
    let why = "";
    if (v.cmd === Cmd.Rel && m.hold) why = " The meter ignores REL while HOLD is on.";
    else if (v.cmd === Cmd.Rel && ["Cont", "Diode", "Hz", "Temp"].includes(m.mode.fn))
      why = " The meter may not have REL in this function; try V, A, Ω or capacitance.";
    this.onLog(`${cmdName(v.cmd)} was not taken by the meter.${why}`, true);
  }

  /** Sleep, cut short by stop() or reconnect(). */
  private sleep(ms: number) {
    return new Promise<void>((r) => {
      const timer = setTimeout(() => { this.wake = null; r(); }, ms);
      this.wake = () => { clearTimeout(timer); this.wake = null; r(); };
    });
  }
}

const errText = (e: unknown) => (e instanceof Error ? e.message : String(e));
