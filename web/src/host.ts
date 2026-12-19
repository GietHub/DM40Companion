import { BeepEngine } from "./beep";
import { MeterConnection, type StatusKind } from "./connection";
import { FakeMeter } from "./fakemeter";
import type { Measurement } from "./protocol";
import type { SettingsStore } from "./settings";
import { WebSerialTransport, type Transport } from "./transport";

/**
 * What the screen needs from "the meter side". The UI only shows what it is
 * told and passes clicks back, so the same UI can run on two hosts:
 *
 * - BrowserHost (here): Web Serial and Web Audio, in the page.
 * - A desktop host (planned): the Windows app shows this UI in WebView2 and
 *   keeps its C# connection thread and WASAPI beep (auto port by Bluetooth
 *   name, lowest latency); it forwards readings and status as messages.
 *
 * On a reading the host switches the beep first, then reports it.
 */
export interface MeterHost {
  readonly kind: "browser" | "desktop";
  /** The user picks the port (browser) instead of the host finding it. */
  readonly picksPort: boolean;
  readonly demo: boolean;
  readonly connected: boolean;
  readonly last: Measurement | null;
  muted: boolean;

  onMeasure: (m: Measurement) => void;
  onStatus: (kind: StatusKind, text: string) => void;
  onLog: (text: string, error?: boolean) => void;
  onConnected: (on: boolean) => void;
  onAlarm: (on: boolean) => void;
  /** Something about the host changed (demo, port, audio state): redraw what depends on it. */
  onChanged: () => void;

  /** Start: the meter if a port is known, else nothing (the screen asks). */
  start(): Promise<void>;
  /** Let the user choose the port (call from a click). True when one was chosen. */
  choosePort(): Promise<boolean>;
  setDemo(on: boolean): Promise<void>;
  send(cmd: number, ...data: number[]): void;
  reconnect(): void;
  testBeep(): void;
  /** Audio needs a user gesture in a browser: call from any click or key. */
  userGesture(): void;
  readonly audioReady: boolean;
  readonly hasPort: boolean;
  readonly audioInfo: string;
}

/** The meter over Web Serial, the beep on Web Audio. */
export class BrowserHost implements MeterHost {
  readonly kind = "browser";
  readonly picksPort = true;
  demo = false;
  onMeasure: (m: Measurement) => void = () => {};
  onStatus: (kind: StatusKind, text: string) => void = () => {};
  onLog: (text: string, error?: boolean) => void = () => {};
  onConnected: (on: boolean) => void = () => {};
  onAlarm: (on: boolean) => void = () => {};
  onChanged: () => void = () => {};

  private beep: BeepEngine;
  private conn: MeterConnection | null = null;
  private port: SerialPort | null = null;

  constructor(private settings: SettingsStore) {
    this.beep = new BeepEngine(() => settings.current);
    this.beep.onAlarm = (on) => this.onAlarm(on);
    this.beep.onAudioState = () => this.onChanged();
    if (BrowserHost.serialSupported)
      navigator.serial.addEventListener("disconnect", (e) => {
        if (e.target === this.port) this.onLog("The port was disconnected", true);
      });
  }

  static get serialSupported() {
    return "serial" in navigator;
  }

  get connected() {
    return this.conn?.connected ?? false;
  }

  get last() {
    return this.conn?.last ?? null;
  }

  get muted() {
    return this.beep.muted;
  }

  set muted(on: boolean) {
    this.beep.muted = on;
  }

  get audioReady() {
    return this.beep.running;
  }

  get audioInfo() {
    return this.beep.info;
  }

  get hasPort() {
    return this.port != null;
  }

  async start() {
    if (this.demo) return this.run(new FakeMeter(true));
    if (!BrowserHost.serialSupported) {
      this.onStatus("off", "This browser has no Web Serial: use Chrome or Edge on a computer, or try the demo.");
      return;
    }
    // A port chosen on an earlier visit can be opened without asking again.
    const ports = await navigator.serial.getPorts();
    this.port = ports[0] ?? null;
    if (this.port) {
      this.onLog("Using the port chosen before");
      await this.run(new WebSerialTransport(this.port));
    } else this.onStatus("off", "Choose the meter's port to connect.");
    this.onChanged();
  }

  async choosePort() {
    if (!BrowserHost.serialSupported) return false;
    let port: SerialPort;
    try {
      // Serial Port Profile: lets Chrome list a paired meter's RFCOMM service too.
      port = await navigator.serial.requestPort({ allowedBluetoothServiceClassIds: ["00001101-0000-1000-8000-00805f9b34fb"] });
    } catch {
      return false; // picker cancelled
    }
    // Keep only this port: next visit connects to it by itself.
    for (const p of await navigator.serial.getPorts()) if (p !== port) await p.forget?.().catch(() => {});
    this.port = port;
    this.demo = false;
    await this.run(new WebSerialTransport(port));
    this.onChanged();
    return true;
  }

  async setDemo(on: boolean) {
    this.demo = on;
    if (on) {
      this.onLog("Demo: simulated meter. It tours the functions until you press a key on the screen.");
      await this.run(new FakeMeter(true));
    } else if (this.port) {
      this.onLog("Demo stopped, connecting to the meter");
      await this.run(new WebSerialTransport(this.port));
    } else {
      await this.stopConn();
      this.onStatus("off", "Choose the meter's port to connect.");
    }
    this.onChanged();
  }

  send(cmd: number, ...data: number[]) {
    this.conn?.send(cmd, ...data);
  }

  reconnect() {
    this.conn?.reconnect();
  }

  testBeep() {
    void this.beep.resume().then(() => this.beep.test());
  }

  userGesture() {
    if (!this.beep.running) void this.beep.resume();
  }

  private async stopConn() {
    const c = this.conn;
    this.conn = null;
    this.beep.connected = false;
    this.beep.silence();
    if (c) {
      this.onConnected(false);
      await c.stop();
    }
  }

  /** (Re)start the connection; the old one's reports are ignored. */
  private async run(t: Transport) {
    await this.stopConn();
    const c = new MeterConnection(t, () => this.settings.current.poll);
    this.conn = c;
    c.onStatus = (k, text) => c === this.conn && this.onStatus(k, text);
    c.onLog = (text, err) => c === this.conn && this.onLog(text, err);
    c.onConnected = (on) => {
      if (c !== this.conn) return;
      this.beep.connected = on;
      if (!on) this.beep.silence();
      this.onConnected(on);
    };
    c.onMeasure = (m) => {
      if (c !== this.conn) return;
      this.beep.update(m); // the beep first, then the screen
      this.onMeasure(m);
    };
    // Try to get audio going; without a click so far the browser may refuse (the screen says so).
    void this.beep.resume();
    c.start();
  }
}
