/** A byte pipe to the meter. Received bytes go to onData. */
export interface Transport {
  readonly label: string;
  onData: (bytes: Uint8Array) => void;
  /** Called when the link is gone for good (port unplugged / closed under us). */
  onLost: (why: string) => void;
  open(): Promise<void>;
  close(): Promise<void>;
  write(bytes: Uint8Array): Promise<void>;
}

/** The DM40 over Web Serial: on Windows the paired meter's outgoing Bluetooth COM port. */
export class WebSerialTransport implements Transport {
  onData: (bytes: Uint8Array) => void = () => {};
  onLost: (why: string) => void = () => {};
  private reader: ReadableStreamDefaultReader<Uint8Array> | null = null;
  private reading: Promise<void> | null = null;
  private isOpen = false;

  constructor(readonly port: SerialPort) {}

  get label() {
    const i = this.port.getInfo();
    if (i.bluetoothServiceClassId) return "Bluetooth serial port";
    if (i.usbVendorId != null) return `USB serial port ${i.usbVendorId.toString(16)}:${i.usbProductId?.toString(16)}`;
    return "the serial port";
  }

  async open() {
    await this.port.open({ baudRate: 115200, bufferSize: 4096 });
    this.isOpen = true;
    this.reading = this.readLoop();
  }

  private async readLoop() {
    while (this.isOpen && this.port.readable) {
      this.reader = this.port.readable.getReader();
      try {
        for (;;) {
          const { value, done } = await this.reader.read();
          if (done) break;
          if (value?.length) this.onData(value);
        }
      } catch (e) {
        // A read error (e.g. framing) leaves readable usable; a lost link does not.
        if (this.isOpen && !this.port.readable) this.onLost(String(e));
      } finally {
        this.reader.releaseLock();
        this.reader = null;
      }
    }
  }

  async write(bytes: Uint8Array) {
    const w = this.port.writable?.getWriter();
    if (!w) throw new Error("Port is not writable");
    try {
      await w.write(bytes);
    } finally {
      w.releaseLock();
    }
  }

  async close() {
    if (!this.isOpen) return;
    this.isOpen = false;
    try {
      await this.reader?.cancel();
      await this.reading;
    } catch {
      /* already gone */
    }
    try {
      await this.port.close();
    } catch {
      /* already closed */
    }
  }
}
