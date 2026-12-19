using DM40Companion.Protocol;

namespace DM40Companion.Tests;

public class ProtocolTests
{
    private static byte[] Frame(byte cmd, params byte[] data)
    {
        var b = new byte[6 + data.Length];
        b[0] = 0xDF; b[1] = 0x05; b[2] = 0x03; b[3] = cmd; b[4] = (byte)data.Length;
        data.CopyTo(b, 5);
        b[^1] = Dm40.Crc(b.AsSpan(0, b.Length - 1));
        return b;
    }

    private static Measurement Meas(byte mode, byte fmt, ushort raw, byte flags = 4) =>
        Measurement.Decode(Frame(9, mode, flags, 0, 0, fmt, 0xFF, 0xFF, 0xFF, 0xFF, (byte)(raw & 255), (byte)(raw >> 8)))!;

    [Fact]
    public void Diode_mode_shows_value3_as_resistance()
    {
        // diode 0.5634 V, value 3 = 123.4 kΩ (1 decimal, prefix step 1)
        var m = Measurement.Decode(Frame(9, 0x04, 4, 0, 0x12, 0x08, 0xFF, 0xFF, 0xD2, 0x04, 0x02, 0x16))!;
        Assert.Equal("0.5634", m.Main.Text);
        Assert.NotNull(m.Aux2);
        Assert.Equal("123.4", m.Aux2!.Text);
        Assert.Equal("kΩ", m.Aux2.Unit);
        Assert.Null(m.Aux1);
    }

    [Fact]
    public void Dc_voltage_has_no_aux_readouts()
    {
        var m = Measurement.Decode(Frame(9, 0x28, 4, 0x18, 0x18, 0x18, 0x10, 0x00, 0x10, 0x00, 0x02, 0x16))!;
        Assert.Null(m.Aux1);
        Assert.Null(m.Aux2);
    }

    [Fact]
    public void Ac_voltage_shows_frequency_and_duty()
    {
        // AC V; value 2 = 50.00 Hz (2 decimals), value 3 = 36.7 % (1 decimal)
        var m = Measurement.Decode(Frame(9, 0x68, 4, 0x04, 0x02, 0x18, 0x88, 0x13, 0x6F, 0x01, 0x02, 0x16))!;
        Assert.Equal("50.00", m.Aux1!.Text);
        Assert.Equal("Hz", m.Aux1.Unit);
        Assert.Equal("36.7", m.Aux2!.Text);
        Assert.Equal("%", m.Aux2.Unit);
    }

    [Fact]
    public void Temperature_shows_meter_temperature_and_fahrenheit()
    {
        var m = Measurement.Decode(Frame(9, 0x45, 4, 0x02, 0x02, 0x02, 0xD6, 0x00, 0x16, 0x03, 0x16, 0x01))!;
        Assert.Equal("21.4", m.Aux1!.Text);
        Assert.Equal("°C", m.Aux1.Unit);
        Assert.Equal("79.0", m.Aux2!.Text);
        Assert.Equal("°F", m.Aux2.Unit);
    }

    [Fact]
    public void Temperature_without_probe_shows_OL_in_fahrenheit_too()
    {
        var m = Meas(0x45, 0x02, 0xFFFF);
        Assert.True(m.Main.Ol);
        Assert.True(m.Aux2!.Ol);
        Assert.Equal("°F", m.Aux2.Unit);
    }

    [Fact]
    public void Missing_aux_values_are_not_shown() =>
        Assert.Null(Meas(0x68, 0x18, 23012).Aux1);

    [Theory]   // examples from opendm40 docs/bt-protocol.md
    [InlineData(new byte[] { 0xAF, 0x05, 0x03, 0x09, 0x00, 0x40 }, 0x09)]
    [InlineData(new byte[] { 0xAF, 0x05, 0x03, 0x00, 0x00, 0x49 }, 0x00)]
    public void Request_matches_documented_frames(byte[] expected, byte cmd) =>
        Assert.Equal(expected, Dm40.Request(cmd));

    [Fact]
    public void Request_with_data() =>
        Assert.Equal(new byte[] { 0xAF, 0x05, 0x03, 0x04, 0x01, 0x01, 0x43 }, Dm40.Request(Dm40.CmdHold, 1));

    [Fact]
    public void Parser_handles_split_frames_garbage_and_bad_crc()
    {
        var p = new FrameParser();
        var good = Frame(2, 10, 26, 10);
        var bad = Frame(2, 1, 2, 3); bad[^1] ^= 0xFF;
        var stream = new byte[] { 0x00, 0x13, 0x37 }.Concat(bad).Concat(good).ToArray();

        var first = p.Feed(stream, 7);
        var rest = p.Feed(stream[7..], stream.Length - 7);

        Assert.Empty(first);
        var f = Assert.Single(rest);
        Assert.Equal(good, f);
    }

    [Fact]
    public void Continuity_reading()
    {
        var m = Meas(0x44, 0x04, 1234);
        Assert.Equal(Fn.Cont, m.Mode.Fn);
        Assert.Equal("12.34", m.Main.Text);
        Assert.Equal("Ω", m.Main.Unit);
        Assert.Equal(12.34, m.Main.Si, 6);
    }

    [Fact]
    public void Continuity_above_FFF0_uses_bit7()
    {
        var m = Meas(0x44, 0x80 | 0x04, 5);     // sent as value - 0xFFF0
        Assert.Equal((0xFFF0 + 5) / 100.0, m.Main.Si, 6);
    }

    [Fact]
    public void Overload_and_no_value()
    {
        Assert.True(Meas(0x44, 0x04, 0xFFFF).Main.Ol);
        Assert.True(Meas(0x44, 0x00, 0xFFFF).Main.None);
    }

    [Fact]
    public void Dc_volt_in_mV_group()
    {
        var m = Meas(0x28, 0x18, 33012);        // prefix 1 (V), 4 decimals
        Assert.Equal(Fn.V, m.Mode.Fn);
        Assert.True(m.Mode.Auto);
        Assert.Equal("3.3012", m.Main.Text);
        Assert.Equal("V", m.Main.Unit);
        Assert.Equal(3.3012, m.Main.Si, 6);
        Assert.Equal(1e-4, m.Main.Resolution, 9);
    }

    [Fact]
    public void Negative_milliamps()
    {
        var m = Meas(0x31, 0x16 | 1, 12345);    // A group: prefix 1 = mA, 3 decimals, sign
        Assert.Equal("-12.345", m.Main.Text);
        Assert.Equal("mA", m.Main.Unit);
        Assert.Equal(-0.012345, m.Main.Si, 9);
    }

    [Fact]
    public void Capacitance_in_nF()
    {
        var m = Meas(0x03, 0x02, 1000);         // prefix 0 = nF, 1 decimal
        Assert.Equal("100.0", m.Main.Text);
        Assert.Equal("nF", m.Main.Unit);
        Assert.Equal(100.0, m.Main.Si * 1e9, 9);
        Assert.Equal(0.1, m.Main.Resolution * 1e9, 9);
    }

    [Fact]
    public void Flags()
    {
        var m = Meas(0x28, 0x18, 1, flags: 0x80 | 0x20 | 3);
        Assert.True(m.Hold);
        Assert.True(m.Rel);
        Assert.Equal(3, m.Battery);
    }

    [Fact]
    public void Function_buttons_toggle()
    {
        Assert.Equal(ModeBytes.DcV, ModeBytes.ForTab(0, null));
        Assert.Equal(ModeBytes.AcV, ModeBytes.ForTab(0, ModeInfo.From(ModeBytes.DcV)));
        Assert.Equal(ModeBytes.Diode, ModeBytes.ForTab(4, ModeInfo.From(ModeBytes.Cont)));
        Assert.Equal(ModeBytes.Cont, ModeBytes.ForTab(4, ModeInfo.From(ModeBytes.Diode)));
        Assert.Equal(ModeBytes.Temp, ModeBytes.ForTab(5, ModeInfo.From(ModeBytes.Hz)));
    }
}
