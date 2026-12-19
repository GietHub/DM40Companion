using DM40Companion.Protocol;

namespace DM40Companion;

/// <summary>A chart point in chart time (ms), with the reading's resolution.</summary>
public sealed record ChartPoint(double T, double V, double Res);

/// <summary>
/// Chart data and MIN/MAX, like the meter's own chart: it only moves when a
/// reading arrives. Chart time is real time between readings, but a gap
/// (no data, reconnect) counts as at most <see cref="GapMs"/>. OL is no
/// value: it does not move the chart (at most 100 ms), and the line runs
/// straight from the last value to the next one, like on the meter. No
/// points while HOLD is on (the meter's display is frozen).
/// </summary>
public sealed class ChartModel
{
    public const double GapMs = 500;

    private byte? _mode;
    private double _time;
    private long _lastAt = -1;
    private bool _olSince;

    public Reading? Min { get; private set; }
    public Reading? Max { get; private set; }
    public double Time => _time;

    /// <summary>Add a reading. Returns the new point (or null) and whether the chart must be cleared first.</summary>
    public (ChartPoint? point, bool reset) Add(Measurement m, long nowMs)
    {
        bool reset = false;
        if (_mode != m.Mode.Mode)
        {
            // A new function starts a new chart and statistics; a reconnect does not.
            _mode = m.Mode.Mode;
            Min = Max = null;
            _olSince = false;
            reset = true;
        }
        if (m.Main.Ol) { _olSince = true; return (null, reset); }
        if (m.Main.None || m.Hold) return (null, reset);

        double dt = _lastAt < 0 ? 0 : Math.Min(nowMs - _lastAt, GapMs);
        _lastAt = nowMs;
        _time += _olSince ? Math.Min(dt, 100) : dt;
        var p = new ChartPoint(_time, m.Main.Si, m.Main.Resolution);
        _olSince = false;
        if (Min == null || m.Main.Si < Min.Si) Min = m.Main;
        if (Max == null || m.Main.Si > Max.Si) Max = m.Main;
        return (p, reset);
    }
}
