using System.Globalization;

namespace DM40Companion.Protocol;

/// <summary>
/// The Alientek DM40 phone-app protocol over Bluetooth SPP (original
/// firmware and opendm40). Source: opendm40 docs/bt-protocol.md,
/// firmware/src/bt.rs (prefix, encode), firmware/src/dmm.rs (mode_byte).
///
///   request   AF 05 03 CMD LEN DATA.. CRC
///   response  DF &lt;05 03 | FF FF&gt; CMD LEN DATA.. CRC
///   CRC = (256 - sum of all bytes before it) mod 256
/// </summary>
public static class Dm40
{
    public const byte CmdDiscovery = 0x00;   // -> 05 03 'A'|'B'|'C' (id FF FF)
    public const byte CmdVersion = 0x02;     // -> boot, fw, hw (x10)
    public const byte CmdHold = 0x04;        // 1 byte: 0 off, else on
    public const byte CmdRel = 0x05;         // 1 byte: 0 off, else on (ignored during HOLD)
    public const byte CmdMode = 0x06;        // 1 byte: mode byte
    public const byte CmdMeasure = 0x09;     // -> 11 bytes

    public static byte[] Request(byte cmd, params byte[] data)
    {
        var b = new byte[6 + data.Length];
        b[0] = 0xAF; b[1] = 0x05; b[2] = 0x03; b[3] = cmd; b[4] = (byte)data.Length;
        data.CopyTo(b, 5);
        b[^1] = Crc(b.AsSpan(0, b.Length - 1));
        return b;
    }

    public static byte Crc(ReadOnlySpan<byte> bytes)
    {
        int sum = 0;
        foreach (var x in bytes) sum += x;
        return (byte)((256 - sum % 256) % 256);
    }

    public static string Hex(IEnumerable<byte> bytes) => string.Join(' ', bytes.Select(b => b.ToString("X2")));
}

/// <summary>Collects response frames (DF ...) from a byte stream; resyncs on garbage or a bad CRC.</summary>
public sealed class FrameParser
{
    private readonly List<byte> _buf = new();

    public void Clear() => _buf.Clear();

    public List<byte[]> Feed(byte[] data, int count)
    {
        for (int i = 0; i < count; i++) _buf.Add(data[i]);
        var frames = new List<byte[]>();
        while (true)
        {
            int s = _buf.IndexOf(0xDF);
            if (s < 0) { _buf.Clear(); break; }
            if (s > 0) _buf.RemoveRange(0, s);
            if (_buf.Count < 5) break;
            int len = _buf[4];
            if (len > 0xC2) { _buf.RemoveAt(0); continue; }
            int total = 6 + len;
            if (_buf.Count < total) break;
            int sum = 0;
            for (int i = 0; i < total; i++) sum += _buf[i];
            if (sum % 256 != 0) { _buf.RemoveAt(0); continue; }   // bad CRC: resync
            frames.Add(_buf.GetRange(0, total).ToArray());
            _buf.RemoveRange(0, total);
        }
        return frames;
    }
}

public enum Fn { V, A, R, Cont, Diode, C, Hz, Temp, Unknown }

/// <param name="Mode">The mode byte.</param>
/// <param name="Tab">Function button on the meter (0 V, 1 A, 2 Ω, 3 C, 4 diode/continuity, 5 Hz/°C).</param>
/// <param name="Sub">Coupling for V and A: 0 DC, 1 AC, 2 AC+DC.</param>
/// <param name="Units">Unit per prefix step (format byte bits 4-5).</param>
/// <param name="Base">SI value of one unit of prefix step 0.</param>
public sealed record ModeInfo(byte Mode, Fn Fn, int Tab, int Sub, string[] Units, double Base, bool Auto, string BaseUnit)
{
    /// <summary>
    /// Mode byte: bits 0-2 group, bits 3-5 range, bits 6-7 sub-mode.
    /// Groups 3-5 (0x03 capacitance, 0x04 diode, 0x05 Hz, 0x44 continuity,
    /// 0x45 °C) are inferred by opendm40, not checked on a device.
    /// </summary>
    public static ModeInfo From(byte m)
    {
        int g = m & 7, r = (m >> 3) & 7, sub = m >> 6;
        return g switch
        {
            0 => new(m, Fn.V, 0, sub, ["mV", "V"], 1e-3, r >= 5, "V"),
            1 => new(m, Fn.A, 1, sub, ["µA", "mA", "A"], 1e-6, r >= 6, "A"),
            2 => new(m, Fn.R, 2, sub, ["Ω", "kΩ", "MΩ"], 1, r == 6, "Ω"),
            _ => m switch
            {
                0x03 => new(m, Fn.C, 3, 0, ["nF", "µF", "mF"], 1e-9, true, "F"),
                0x44 => new(m, Fn.Cont, 4, 0, ["Ω", "kΩ"], 1, true, "Ω"),
                0x04 => new(m, Fn.Diode, 4, 0, ["V"], 1, true, "V"),
                0x05 => new(m, Fn.Hz, 5, 0, ["Hz", "kHz", "MHz"], 1, true, "Hz"),
                0x45 => new(m, Fn.Temp, 5, 0, ["°C"], 1, true, "°C"),
                _ => new(m, Fn.Unknown, -1, 0, [""], 1, true, ""),
            },
        };
    }
}

/// <param name="None">No value (value FFFF with format byte 0).</param>
/// <param name="Ol">Overload: the meter shows 0L.</param>
/// <param name="Text">The digits as the meter shows them, e.g. "3.3012".</param>
/// <param name="Si">The value in SI units (V, A, Ω, F, Hz, °C).</param>
/// <param name="Resolution">SI value of one count (the last digit).</param>
public sealed record Reading(bool None, bool Ol, string Text, double Si, string Unit, double Resolution)
{
    /// <summary>
    /// Format byte: bit 0 sign, bits 1-3 decimals, bits 4-5 prefix step
    /// (x1000 from the group's base unit), bit 7 (continuity) the value was
    /// sent minus 0xFFF0. Value 0xFFFF = OL, or no value if the format byte is 0.
    /// </summary>
    public static Reading Decode(byte fmt, ushort raw, ModeInfo mi) => Decode(fmt, raw, mi.Units, mi.Base);

    public static Reading Decode(byte fmt, ushort raw, string[] units, double unitBase)
    {
        int dec = (fmt >> 1) & 7, pre = (fmt >> 4) & 3;
        string unit = units[Math.Min(pre, units.Length - 1)];
        if (raw == 0xFFFF)
            return fmt == 0 ? new(true, false, "", double.NaN, unit, 0) : new(false, true, "", double.PositiveInfinity, unit, 0);
        int n = raw + ((fmt & 0x80) != 0 ? 0xFFF0 : 0);
        bool neg = (fmt & 1) != 0;
        string text = (neg ? "-" : "") + (n / Math.Pow(10, dec)).ToString("F" + dec, CultureInfo.InvariantCulture);
        double step = Math.Pow(10, pre * 3 - dec) * unitBase;
        return new(false, false, text, (neg ? -1 : 1) * n * step, unit, step);
    }
}

/// <param name="Value2">Value 2: the meter's Aux1 (top left, under RUN).</param>
/// <param name="Value3">Value 3: the meter's Aux2 (top right). In diode mode the
/// resistance (opendm40: value 3; unverified on the original firmware).</param>
public sealed record Measurement(ModeInfo Mode, bool Hold, bool Rel, int Battery, Reading Main, Reading? Value2 = null, Reading? Value3 = null)
{
    private static readonly string[] OhmUnits = ["Ω", "kΩ", "MΩ"];
    private static readonly string[] HzUnits = ["Hz", "kHz", "MHz"];

    /// <summary>Response to cmd 09: DF 05 03 09 0B | mode flags fmt2 fmt3 fmtMain v2 v3 main | crc.</summary>
    public static Measurement? Decode(byte[] f)
    {
        if (f.Length < 17 || f[3] != Dm40.CmdMeasure || f[4] != 11) return null;
        var mi = ModeInfo.From(f[5]);
        byte flags = f[6];
        ushort v2 = (ushort)(f[10] | (f[11] << 8)), v3 = (ushort)(f[12] | (f[13] << 8));
        ushort main = (ushort)(f[14] | (f[15] << 8));
        bool ac = mi.Fn is Fn.V or Fn.A && mi.Sub == 1;
        // Units of the two small readouts, per the manual (2.2.3):
        // Aux1: AC frequency, AC+DC the AC part, °C the meter's own temperature.
        // Aux2: AC and Hz duty cycle, AC+DC the DC part, diode resistance, °C in °F.
        string[] u2 = ac ? HzUnits : mi.Units;
        string[] u3 = ac || mi.Fn == Fn.Hz ? ["%"] : mi.Fn == Fn.Diode ? OhmUnits : mi.Fn == Fn.Temp ? ["°F"] : mi.Units;
        double b2 = ac ? 1 : mi.Base, b3 = ac || mi.Fn is Fn.Hz or Fn.Diode or Fn.Temp ? 1 : mi.Base;
        return new(mi, (flags & 0x80) != 0, (flags & 0x20) != 0, flags & 7, Reading.Decode(f[9], main, mi),
            Reading.Decode(f[7], v2, u2, b2), Reading.Decode(f[8], v3, u3, b3));
    }

    private bool Ac => Mode.Fn is Fn.V or Fn.A && Mode.Sub == 1;
    private bool AcDc => Mode.Fn is Fn.V or Fn.A && Mode.Sub == 2;

    /// <summary>Aux1, top left: AC frequency, AC+DC the AC part, °C the meter's temperature. Null when not shown.</summary>
    public Reading? Aux1 => (Ac || AcDc || Mode.Fn == Fn.Temp) && Value2 is { None: false } ? Value2 : null;

    /// <summary>Aux2, top right: duty cycle (AC, Hz), AC+DC the DC part, diode resistance, °F. Null when not shown.</summary>
    public Reading? Aux2 =>
        (Ac || AcDc || Mode.Fn is Fn.Hz or Fn.Diode or Fn.Temp) && Value3 is { None: false } ? Value3
        // °C without a probe: the meter shows 0L in °F as well (user, from the meter)
        : Mode.Fn == Fn.Temp ? new Reading(false, true, "", double.PositiveInfinity, "°F", 0)
        : null;
}

/// <summary>Mode bytes for cmd 06 (from opendm40's model of the stock protocol).</summary>
public static class ModeBytes
{
    public const byte DcV = 0x28, AcV = 0x68, DcA = 0x31, AcA = 0x71, Ohm = 0x32,
        Cap = 0x03, Cont = 0x44, Diode = 0x04, Hz = 0x05, Temp = 0x45;

    /// <summary>The mode a function button selects; pressing it again toggles DC/AC, diode/continuity, Hz/°C.</summary>
    public static byte ForTab(int tab, ModeInfo? cur) => tab switch
    {
        0 => cur?.Fn == Fn.V && cur.Sub == 0 ? AcV : DcV,
        1 => cur?.Fn == Fn.A && cur.Sub == 0 ? AcA : DcA,
        2 => Ohm,
        3 => Cap,
        4 => cur?.Fn == Fn.Cont ? Diode : Cont,
        _ => cur?.Fn == Fn.Hz ? Temp : Hz,
    };
}
