using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace DM40Companion.Ui;

/// <summary>
/// The meter's chart: a dotted 20 x 6 grid (like the meter) and the line of the readings,
/// newest at the right edge, as one unbroken line. It only draws; the
/// points come from <see cref="ChartModel"/> (chart time) via the window.
/// </summary>
public sealed class ChartView : FrameworkElement
{
    /// <summary>Grid divisions across (time) and down.</summary>
    public const int Cols = 20, Rows = 6;
    private const double KeepMs = 14_000;    // longest chart window (640 mS/div x 20) plus margin

    private static readonly Pen GridPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x5c, 0x61, 0x6a)), 1)
    {
        DashStyle = new DashStyle([1, 3], 0),
        DashCap = PenLineCap.Flat,
    });
    private static readonly Pen LinePen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0xff, 0x8a, 0x00)), 2) { LineJoin = PenLineJoin.Round });
    private static readonly Pen AlarmPen = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x2f, 0xd3, 0x5a)), 2) { LineJoin = PenLineJoin.Round });

    private readonly List<ChartPoint> _hist = new();
    private double _time;
    private double _windowMs = 12_800;
    private bool _alarm;
    private (double min, double max)? _scale;

    public void Clear() => _hist.Clear();

    public void Add(ChartPoint p)
    {
        _hist.Add(p);
        int old = 0;
        while (old < _hist.Count && _hist[old].T < p.T - KeepMs) old++;
        if (old > 0) _hist.RemoveRange(0, old);
    }

    /// <summary>Chart time of the newest reading (the right edge), in ms.</summary>
    public double Time { get => _time; set => _time = value; }

    public double WindowMs { get => _windowMs; set { _windowMs = value; InvalidateVisual(); } }

    public bool Alarm { get => _alarm; set { if (_alarm != value) { _alarm = value; InvalidateVisual(); } } }

    /// <summary>
    /// Recompute the vertical scale and redraw. Returns the scale (with
    /// padding) for the axis labels, or null when there is nothing to show.
    /// </summary>
    public (double min, double max)? Refresh()
    {
        _scale = ComputeScale();
        InvalidateVisual();
        return _scale;
    }

    private (double min, double max)? ComputeScale()
    {
        double from = _time - _windowMs;
        double mn = double.PositiveInfinity, mx = double.NegativeInfinity;
        ChartPoint? last = null;
        foreach (var p in _hist)
        {
            if (p.T < from) continue;
            mn = Math.Min(mn, p.V);
            mx = Math.Max(mx, p.V);
            last = p;
        }
        if (last == null) return null;
        // A steady value gets a few counts of height around it. The minimum
        // span follows the reading's resolution, so small units (nF, µA)
        // are not squashed flat.
        double res = last.Res > 0 ? last.Res : Math.Abs(mx) * 1e-4;
        if (res <= 0) res = 1e-12;
        double minSpan = Math.Max(res * 4, Math.Abs(mx) * 0.002);
        if (mx - mn < minSpan)
        {
            double mid = (mx + mn) / 2;
            mx = mid + minSpan / 2;
            mn = mid - minSpan / 2;
        }
        double pad = (mx - mn) * 0.1;
        return (mn - pad, mx + pad);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));

        // Dotted grid: 20 divisions across, 6 down, like the meter.
        for (int i = 0; i <= Cols; i++) { double x = Math.Round(w * i / Cols) + 0.5; dc.DrawLine(GridPen, new Point(x, 0), new Point(x, h)); }
        for (int i = 0; i <= Rows; i++) { double y = Math.Round(h * i / Rows) + 0.5; dc.DrawLine(GridPen, new Point(0, y), new Point(w, y)); }

        if (_scale is not var (mn, mx)) { dc.Pop(); return; }
        double from = _time - _windowMs;
        double X(double t) => w - (_time - t) / _windowMs * w;
        double Y(double v) => h - 2 - (v - mn) / (mx - mn) * (h - 4);

        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            bool pen = false;
            foreach (var p in _hist)
            {
                if (p.T < from) continue;
                var pt = new Point(X(p.T), Y(p.V));
                if (!pen) { g.BeginFigure(pt, false, false); pen = true; }
                else g.LineTo(pt, true, true);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, _alarm ? AlarmPen : LinePen, geo);
        dc.Pop();
    }

    /// <summary>A value with an SI prefix, for the axis labels.</summary>
    public static string FormatSi(double v, string unit)
    {
        if (!double.IsFinite(v)) return "—";
        (double mul, string p)[] pre = [(1e6, "M"), (1e3, "k"), (1, ""), (1e-3, "m"), (1e-6, "µ"), (1e-9, "n"), (1e-12, "p")];
        double a = Math.Abs(v);
        var (m, prefix) = a == 0 ? (1, "") : pre.FirstOrDefault(x => a >= x.mul, pre[^1]);
        double x = v / m;
        string fmt = Math.Abs(x) >= 100 ? "0.0" : Math.Abs(x) >= 10 ? "0.00" : "0.000";
        return x.ToString(fmt, CultureInfo.InvariantCulture) + prefix + unit;
    }

    private static Pen Frozen(Pen p) { p.Freeze(); return p; }
}
