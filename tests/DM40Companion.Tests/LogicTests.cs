using DM40Companion.Audio;
using DM40Companion.Meter;
using DM40Companion.Protocol;

namespace DM40Companion.Tests;

public class LogicTests
{
    private static Measurement M(byte mode, double si, bool ol = false, bool hold = false)
    {
        var mi = ModeInfo.From(mode);
        var r = ol ? new Reading(false, true, "", double.PositiveInfinity, mi.Units[0], 0)
                   : new Reading(false, false, si.ToString(System.Globalization.CultureInfo.InvariantCulture), si, mi.Units[0], 0.01);
        return new Measurement(mi, hold, false, 4, r);
    }

    [Fact]
    public void Beeps_only_in_continuity_below_threshold()
    {
        var s = new AppSettings { Threshold = 67, Freq = 1000 };
        Assert.Equal(1000, BeepEngine.BeepFrequency(M(ModeBytes.Cont, 12), s));
        Assert.Null(BeepEngine.BeepFrequency(M(ModeBytes.Cont, 80), s));
        Assert.Null(BeepEngine.BeepFrequency(M(ModeBytes.Cont, 0, ol: true), s));
        Assert.Null(BeepEngine.BeepFrequency(M(ModeBytes.DcV, 3.3), s));
        Assert.Null(BeepEngine.BeepFrequency(M(ModeBytes.Ohm, 10), s));
        Assert.Null(BeepEngine.BeepFrequency(M(ModeBytes.Diode, 0.01), s));
        Assert.Equal(1000, BeepEngine.BeepFrequency(M(ModeBytes.Diode, 0.01), s with { BeepIn = "cont+diode" }));
        Assert.Null(BeepEngine.BeepFrequency(M(ModeBytes.Cont, 12), s with { BeepIn = "never" }));
    }

    [Fact]
    public void Variable_pitch_rises_as_resistance_falls()
    {
        var s = new AppSettings { Threshold = 50, Freq = 1000, Variable = true };
        Assert.Equal(1600, BeepEngine.BeepFrequency(M(ModeBytes.Cont, 0), s)!.Value, 3);
        Assert.True(BeepEngine.BeepFrequency(M(ModeBytes.Cont, 5), s) > BeepEngine.BeepFrequency(M(ModeBytes.Cont, 40), s));
    }

    [Fact]
    public void Chart_moves_only_with_values()
    {
        var c = new ChartModel();
        var (p0, reset) = c.Add(M(ModeBytes.Cont, 1), 1000);
        Assert.True(reset);
        Assert.Equal(0, p0!.T);

        // OL for 3 s: no points, chart time stands still
        for (long t = 1100; t < 4000; t += 100) Assert.Null(c.Add(M(ModeBytes.Cont, 0, ol: true), t).point);
        Assert.Equal(0, c.Time);

        // next value: the line continues, the gap counts as at most 100 ms
        var (p1, _) = c.Add(M(ModeBytes.Cont, 2), 4000);
        Assert.Equal(100, p1!.T);

        // no data for 10 s (other page): counts as at most 500 ms
        var (p2, _) = c.Add(M(ModeBytes.Cont, 3), 14000);
        Assert.Equal(600, p2!.T);

        // HOLD: no points
        Assert.Null(c.Add(M(ModeBytes.Cont, 4, hold: true), 14100).point);
        Assert.Equal("3", c.Max!.Text);
        Assert.Equal("1", c.Min!.Text);
    }

    [Fact]
    public void Chart_resets_on_function_change()
    {
        var c = new ChartModel();
        c.Add(M(ModeBytes.Cont, 1), 0);
        var (_, reset) = c.Add(M(ModeBytes.DcV, 3.3), 100);
        Assert.True(reset);
        Assert.Equal("3.3", c.Min!.Text);
    }

    [Fact]
    public void Port_order_uses_device_name_and_skips_others()
    {
        var fake = new FakeMeter();
        var order = MeterConnection.PortOrder(fake.ListPorts(), new AppSettings { LastPort = "COM3" });
        Assert.Equal(["COM5", "COM3"], order.Take(2));          // named meter first; last port kept as a fallback
        Assert.DoesNotContain("COM6", order);                    // incoming port never
        Assert.Equal(["COM5"], MeterConnection.PortOrder(fake.ListPorts(), new AppSettings()));
        Assert.Equal(["COM8"], MeterConnection.PortOrder(fake.ListPorts(), new AppSettings { PortPick = "COM8" })); // a manual pick is the only port tried
    }

    [Fact]
    public void Demo_tour_starts_in_continuity_and_stops_on_a_command()
    {
        var fake = new FakeMeter { Tour = true, Mode = ModeBytes.DcV, Latency = 0 };
        fake.Open("COM5");
        fake.Write(Dm40.Request(Dm40.CmdMeasure));
        Assert.Equal(ModeBytes.Cont, fake.Mode);       // the tour begins with continuity (beeps)
        fake.Write(Dm40.Request(Dm40.CmdHold, 1));
        Assert.False(fake.Tour);                        // the user takes over
        fake.Write(Dm40.Request(Dm40.CmdMode, ModeBytes.Ohm));
        fake.Write(Dm40.Request(Dm40.CmdMeasure));
        Assert.Equal(ModeBytes.Ohm, fake.Mode);
    }

    [Fact]
    public void Window_bounds_from_the_file_must_be_usable()
    {
        var s = new AppSettings
        {
            WindowBounds = [10, 20, 800, 600],
            ChromelessBounds = [0, 0, double.NaN, 300],
        }.Normalized();
        Assert.Equal([10, 20, 800, 600], s.WindowBounds!);
        Assert.Null(s.ChromelessBounds);
        Assert.Null(new AppSettings { WindowBounds = [1, 2, 3] }.Normalized().WindowBounds);
        Assert.Null(new AppSettings { WindowBounds = [0, 0, 50, 600] }.Normalized().WindowBounds);
    }

    [Fact]
    public void Hand_edited_settings_are_brought_into_range()
    {
        var s = new AppSettings
        {
            BeepIn = "loud", Threshold = 0, Freq = double.NaN, Wave = null!, Vol = 250, Hold = -5,
            FlashColor = null!, CustomColors = null!, ChartDiv = 100, Poll = 99999, PortPick = null!, LastPort = null!,
        }.Normalized();
        Assert.Equal("cont", s.BeepIn);
        Assert.Equal(1, s.Threshold);
        Assert.Equal(1000, s.Freq);
        Assert.Equal("square", s.Wave);
        Assert.Equal(100, s.Vol);
        Assert.Equal(0, s.Hold);
        Assert.Equal("#2fd35a", s.FlashColor);
        Assert.Empty(s.CustomColors);
        Assert.Equal(640, s.ChartDiv);
        Assert.Equal(500, s.Poll);
        Assert.Equal("", s.PortPick);
        Assert.Equal("", s.LastPort);
        // defaults are valid (compared as JSON: a record compares arrays by reference)
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(new AppSettings()),
                     System.Text.Json.JsonSerializer.Serialize(new AppSettings().Normalized()));
    }
}
