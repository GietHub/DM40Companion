using System.Diagnostics;
using DM40Companion.Protocol;

namespace DM40Companion.Meter;

/// <summary>
/// A simulated DM40 on the original firmware, for development without the
/// meter (start the app with --demo) and for the unit tests. COM5 is the
/// meter, COM6 an incoming port that never answers, COM3 headphones.
/// It answers only binary frames, like the original firmware.
/// With <see cref="Tour"/> it walks through the functions by itself (the
/// in-app demo), until the app sends a command.
/// </summary>
public sealed class FakeMeter : ITransport
{
    private readonly object _lock = new();
    private readonly Queue<(long due, byte[] data)> _out = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private string? _open;
    private long _modeSince;

    public byte Mode { get; set; } = ModeBytes.Cont;
    public bool HoldOn { get; private set; }
    public bool RelOn { get; private set; }

    /// <summary>Off: the meter is on another page (Bluetooth off): nothing answers, opening fails.</summary>
    public bool Offline { get; set; }

    /// <summary>Reply delay in ms (Bluetooth round trip).</summary>
    public int Latency { get; set; } = 25;

    /// <summary>Fixed main value for tests (raw count and format byte), or null for the built-in patterns.</summary>
    public (ushort raw, byte fmt)? Fixed { get; set; }

    /// <summary>Tests: the main value counts up with every reading, so a test can tell which request an answer belongs to.</summary>
    public bool Counting { get; set; }
    private int _count;

    /// <summary>
    /// Demo: switch functions by itself, so the demo shows the whole screen
    /// (continuity with beeps first). Any command from the app (a function
    /// key, HOLD, REL) stops it: the user takes over.
    /// </summary>
    public bool Tour { get; set; }
    private long _tourStart;

    // The tour: mode and how long it stays (ms). Continuity first, with two short/sweep cycles.
    private static readonly (byte mode, int ms)[] TourSteps =
    [
        (ModeBytes.Cont, 12000), (ModeBytes.DcV, 6000), (ModeBytes.AcV, 6000), (ModeBytes.Cap, 10000),
        (ModeBytes.Diode, 6000), (ModeBytes.Ohm, 5000), (ModeBytes.Hz, 5000), (ModeBytes.Temp, 5000),
    ];

    /// <summary>The main value of the newest answer made (with <see cref="Counting"/>).</summary>
    public int LastMeasureRaw { get; private set; }

    public IReadOnlyList<PortInfo> ListPorts() =>
    [
        new("COM3", true, false, "Bluetooth Headphones"),
        new("COM6", true, true, ""),
        new("COM5", true, false, "C-0-ATK-DM40-1A2B"),
    ];

    public void Open(string port)
    {
        if (port == "COM5" && Offline) throw new IOException("The semaphore timeout period has expired (meter unreachable)");
        lock (_lock)
        {
            _open = port;
            _out.Clear();
            if (port == "COM5") _tourStart = _clock.ElapsedMilliseconds;
        }
    }

    public void Close() { lock (_lock) { _open = null; _out.Clear(); } }

    public void Write(byte[] u8)
    {
        lock (_lock)
        {
            if (_open == null) throw new IOException("Port is not open");
            if (_open != "COM5" || Offline || u8.Length < 6 || u8[0] != 0xAF) return;
            byte cmd = u8[3], arg = u8.Length > 6 ? u8[5] : (byte)0;
            byte[]? data = null;
            byte[] id = [0x05, 0x03];
            if (cmd is Dm40.CmdHold or Dm40.CmdRel or Dm40.CmdMode) Tour = false;
            switch (cmd)
            {
                case Dm40.CmdDiscovery: data = [0x05, 0x03, (byte)'A']; id = [0xFF, 0xFF]; break;
                case Dm40.CmdVersion: data = [10, 26, 10]; break;
                case Dm40.CmdHold: HoldOn = arg != 0; data = [0]; break;
                case Dm40.CmdRel: if (!HoldOn) RelOn = arg != 0; data = [0]; break;   // REL ignored during HOLD
                case Dm40.CmdMode: Mode = arg; HoldOn = RelOn = false; _modeSince = _clock.ElapsedMilliseconds; data = [0]; break;
                case Dm40.CmdMeasure: data = MeasurementData(); break;
            }
            if (data == null) return;
            var b = new byte[6 + data.Length];
            b[0] = 0xDF; b[1] = id[0]; b[2] = id[1]; b[3] = cmd; b[4] = (byte)data.Length;
            data.CopyTo(b, 5);
            b[^1] = Dm40.Crc(b.AsSpan(0, b.Length - 1));
            _out.Enqueue((_clock.ElapsedMilliseconds + Latency, b));
            Monitor.PulseAll(_lock);
        }
    }

    public void DiscardInput()
    {
        lock (_lock)
        {
            long now = _clock.ElapsedMilliseconds;
            while (_out.Count > 0 && _out.Peek().due <= now) _out.Dequeue();
        }
    }

    public int Read(byte[] buffer, int timeoutMs)
    {
        long end = _clock.ElapsedMilliseconds + timeoutMs;
        lock (_lock)
        {
            while (true)
            {
                if (_open == null) throw new IOException("Port is not open");
                long now = _clock.ElapsedMilliseconds;
                if (_out.Count > 0 && _out.Peek().due <= now)
                {
                    var d = _out.Dequeue().data;
                    d.CopyTo(buffer, 0);
                    return d.Length;
                }
                long wait = Math.Min(end, _out.Count > 0 ? _out.Peek().due : end) - now;
                if (now >= end) return 0;
                Monitor.Wait(_lock, (int)Math.Max(1, wait));
            }
        }
    }

    /// <summary>The tour's mode for now; a change starts the function afresh, like a key press.</summary>
    private void TourStep()
    {
        long now = _clock.ElapsedMilliseconds;
        long t = (now - _tourStart) % TourSteps.Sum(s => s.ms);
        byte mode = TourSteps[^1].mode;
        foreach (var (m, ms) in TourSteps)
        {
            if (t < ms) { mode = m; break; }
            t -= ms;
        }
        if (mode == Mode) return;
        Mode = mode;
        HoldOn = RelOn = false;
        _modeSince = now;
    }

    private byte[] MeasurementData()
    {
        if (Tour) TourStep();
        double t = _clock.ElapsedMilliseconds / 1000.0;
        var rnd = Random.Shared;
        int Jit(int k) => (int)Math.Round((rnd.NextDouble() - 0.5) * k);
        byte fmt; int raw;
        if (Counting) { raw = _count++ & 0x7FFF; fmt = 0; }
        else if (Fixed is { } f) { raw = f.raw; fmt = f.fmt; }
        else if (Mode == ModeBytes.Cont)
        {
            // Probes touch now and then: OL, a short (0.42 Ω), a sweep 5..65 Ω.
            // Counted from the mode change, so the tour starts with OL and then a beep.
            double ph = ((_clock.ElapsedMilliseconds - _modeSince) / 1000.0) % 6;
            fmt = 0x04;   // 2 decimals, Ω
            raw = ph < 1.5 || (ph > 2.5 && ph < 3.2) || ph >= 4.5 ? 0xFFFF
                : ph < 2.5 ? 42 + Jit(6)
                : 3500 + (int)(3000 * Math.Sin(t * 3)) + Jit(40);
        }
        else if (Mode == ModeBytes.Cap)
        {
            // A capacitor that charges: the reading climbs to 100.0 nF in 3 s, then OL for 2 s.
            double ph = ((_clock.ElapsedMilliseconds - _modeSince) / 1000.0) % 5;
            fmt = 0x02;   // 1 decimal, nF
            raw = ph < 3 ? (int)(1000 * (1 - Math.Exp(-ph * 1.5))) + Jit(2) : 0xFFFF;
        }
        else if ((Mode & 7) == 0) { fmt = (byte)(Mode >> 6 != 0 ? 0x14 : 0x18); raw = Mode >> 6 != 0 ? 23012 + (int)(40 * Math.Sin(t * 0.9)) + Jit(30) : 33012 + (int)(60 * Math.Sin(t * 1.3)) + Jit(6); }
        else if ((Mode & 7) == 1) { fmt = 0x16; raw = 12345 + Jit(20); }
        else if ((Mode & 7) == 2) { fmt = 0x18; raw = 47012 + Jit(8); }
        else if (Mode == ModeBytes.Diode) { fmt = 0x08; raw = 5634 + Jit(4); }
        else if (Mode == ModeBytes.Hz) { fmt = 0x04; raw = 5000 + Jit(4); }
        else { fmt = 0x02; raw = 234 + Jit(2); }
        if (raw == 0xFFFF && fmt == 0) fmt = 0x02;
        LastMeasureRaw = raw;
        byte flags = (byte)((HoldOn ? 0x80 : 0) | (RelOn ? 0x20 : 0) | 4);
        // Small readouts (manual 2.2.3): value 2 = Aux1, value 3 = Aux2.
        byte fmt2 = 0, fmt3 = 0; int v2 = 0xFFFF, v3 = 0xFFFF;
        bool ac = (Mode & 7) is 0 or 1 && Mode >> 6 == 1;
        if (Fixed != null) { }
        else if (Mode == ModeBytes.Diode) { fmt3 = 0x12; v3 = 1234 + Jit(6); }   // resistance, 1 decimal, kΩ
        else if (ac) { fmt2 = 0x04; v2 = 5000 + Jit(2); fmt3 = 0x02; v3 = 500 + Jit(2); }   // 50.00 Hz, 50.0 %
        else if (Mode == ModeBytes.Hz) { fmt3 = 0x02; v3 = 367 + Jit(2); }   // duty 36.7 %
        else if (Mode == ModeBytes.Temp) { fmt2 = 0x02; v2 = 214; fmt3 = 0x02; v3 = (int)Math.Round((raw / 10.0 * 1.8 + 32) * 10); }
        return [Mode, flags, fmt2, fmt3, fmt, (byte)(v2 & 255), (byte)(v2 >> 8), (byte)(v3 & 255), (byte)(v3 >> 8), (byte)(raw & 255), (byte)(raw >> 8)];
    }

    public void Dispose() => Close();
}
