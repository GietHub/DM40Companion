using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Runtime.InteropServices;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using DM40Companion.Audio;
using DM40Companion.Meter;
using DM40Companion.Protocol;
using DM40Companion.Ui;

namespace DM40Companion;

/// <summary>
/// The window. All logic runs in C# outside the UI (connection thread,
/// audio engine); the window only shows what they report and passes clicks
/// back. On a reading the beep is switched first, on the connection thread;
/// the screen update is queued to the UI thread, at most one at a time, so
/// a fast meter cannot flood it.
/// </summary>
public partial class MainWindow : Window
{
    private static readonly Brush OrangeBrush = Frozen(0xff, 0x8a, 0x00);
    private static readonly Brush GreenBrush = Frozen(0x2f, 0xd3, 0x5a);
    private static readonly Brush GreyBrush = Frozen(0x9a, 0xa0, 0xa8);
    private static readonly Brush TileBrush = Frozen(0x2a, 0x2d, 0x33);
    private static readonly Brush AccentBrush = Frozen(0x16, 0x77, 0xd2);
    private static readonly Brush LinkOff = Frozen(0x55, 0x5b, 0x66);
    private static readonly Brush LinkOn = Frozen(0x4a, 0xa3, 0xff);
    private static readonly Brush BattOk = Frozen(0x39, 0xc2, 0x4a);
    private static readonly Brush BattLow = Frozen(0xe0, 0x40, 0x40);
    private static readonly Brush LogText = Frozen(0xa8, 0xb0, 0xbc);
    private static readonly Brush LogErr = Frozen(0xff, 0x6b, 0x6b);
    private static readonly Brush MutedBrush = Frozen(0xff, 0x5a, 0x5a);
    private static readonly Brush BezelBrush = Frozen(0x05, 0x05, 0x06);

    // Offered in the colour dialog's custom colours until the user stores their own.
    private static readonly string[] SuggestedColors = ["#2fd35a", "#ffd400", "#00d4ff", "#ff40c0", "#ff4040", "#ffffff"];

    private readonly SettingsStore _settings;
    private volatile MeterConnection _meter = null!;   // replaced when the demo is switched on or off
    private readonly BeepEngine _beep;
    private ChartModel _chart = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _secondTimer;
    private readonly DispatcherTimer _linkTimer;
    private long _lastReadingAt = -1;   // clock ms of the newest reading (connection thread writes)
    private readonly ObservableCollection<LogLine> _log = new();

    // Readings waiting for the UI thread (guarded by _pendingLock).
    private readonly object _pendingLock = new();
    private readonly List<ChartPoint> _pendingPoints = new();
    private bool _pendingReset;
    private Measurement? _pending;
    private string _pendingMin = "—", _pendingMax = "—", _pendingRel = "—";
    private double _pendingTime;
    private bool _uiQueued;

    // REL reference (connection thread). The readings carry only the REL flag,
    // so the reference is the main reading just before the flag came on.
    private Measurement? _prev;
    private Reading? _relRef;
    private string _rel = "—";   // UI copy of _pendingRel

    // UI state
    private Measurement? _m;
    private bool _connected;
    private bool _alarm;
    private long _connectedAt = -1;
    private bool _loading;   // true while settings are copied into the controls
    private bool _demo;
    private bool _everConnected;           // since the app (or the demo) started
    private long _disconnectedAt;          // clock ms; for the "looking for the meter" panel
    // After a drop the connection usually comes back within a second or two
    // (fast reconnect); wait that long before covering the screen. At start
    // the panel shows at once.
    private const int ReconnectPanelAfterMs = 2000;

    public MainWindow(bool demo)
    {
        InitializeComponent();
        LogList.ItemsSource = _log;

        _settings = new SettingsStore(AppSettings.Load());
        _beep = new BeepEngine(_settings);
        _beep.AlarmChanged += on => OnUi(() => SetAlarm(on));
        _beep.Error += text => OnUi(() => AddLog(text, true));

        SettingsToUi();
        FillAbout();
        FillPorts([]);
        Topmost = _settings.Current.Topmost;
        if (_settings.Current.Chromeless) SetChromeless(true, saveBounds: false);
        else ApplyBounds(_settings.Current.WindowBounds, false);

        _secondTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => RenderClock(), Dispatcher);
        _linkTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => { RenderLink(); RenderNoMeter(); }, Dispatcher);

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            // Dark caption from the first frame, not only once the Fluent theme gets to it.
            int dark = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
            if (_chromeless) FrameChanged();
        };
        ContentRendered += (_, _) => SnapToRatio();
        Loaded += (_, _) =>
        {
            _beep.Start();
            if (_beep.DeviceInfo != null) AddLog("Audio: " + _beep.DeviceInfo, false);
            StartMeter(demo);
            _secondTimer.Start();
            _linkTimer.Start();
            Render();
        };
        Closing += (_, _) =>
        {
            SaveBounds();
            _secondTimer.Stop();
            _linkTimer.Stop();
            _meter.Dispose();
            _beep.Dispose();
            _settings.Dispose();
        };
        PreviewKeyDown += OnKey;
    }

    // ------------------------------------------------------------------
    // Meter or demo

    /// <summary>
    /// (Re)start the connection, to the real meter or to the simulated one.
    /// The old connection is closed in the background (a Bluetooth port can
    /// take seconds); anything it still reports is ignored.
    /// </summary>
    private void StartMeter(bool demo)
    {
        var old = _meter;
        _demo = demo;
        var conn = new MeterConnection(demo ? new FakeMeter { Tour = true } : new SerialTransport(), _settings, simulated: demo);
        _meter = conn;
        if (old != null)
        {
            Task.Run(old.Dispose);
            _beep.Connected = false;
            SetConnected(false);
            _chart = new ChartModel();
            lock (_pendingLock) { _pending = null; _pendingPoints.Clear(); _pendingReset = false; }
            Chart.Clear();
            _prev = null;
            _relRef = null;
            Interlocked.Exchange(ref _lastReadingAt, -1);
        }
        _everConnected = false;
        _disconnectedAt = _clock.ElapsedMilliseconds;

        conn.Status += (kind, text) => OnUi(() => { if (conn == _meter) SetStatus(kind, text); });
        conn.Log += (text, err) => OnUi(() => { if (conn == _meter) AddLog(text, err); });
        conn.Ports += ports => OnUi(() => { if (conn == _meter) FillPorts(ports); });
        conn.ConnectedChanged += on =>
        {
            if (conn != _meter) return;
            _beep.Connected = on;
            OnUi(() => { if (conn == _meter) SetConnected(on); });
        };
        conn.Measured += m => { if (conn == _meter) OnMeasured(m); };

        Title = demo ? "DM40 Companion (demo)" : "DM40 Companion";
        DemoBadge.Visibility = demo ? Visibility.Visible : Visibility.Collapsed;
        DemoBtn.Content = demo ? "Stop the demo" : "Try the demo (simulated meter)";
        PortPick.IsEnabled = !demo;   // the demo's ports are not real
        if (demo) AddLog("Demo: simulated meter. It tours the functions until you press a key on the screen.", false);
        else if (old != null) AddLog("Demo stopped, looking for the meter", false);
        RenderNoMeter();
        conn.Start();
    }

    private void Demo_Click(object sender, RoutedEventArgs e) => StartMeter(!_demo);

    /// <summary>
    /// The "looking for the meter" panel: from the start until the meter
    /// answers, and after a drop once it lasts a moment (not in the demo).
    /// </summary>
    private void RenderNoMeter()
    {
        bool show = !_demo && !_connected
            && (!_everConnected || _clock.ElapsedMilliseconds - _disconnectedAt >= ReconnectPanelAfterMs);
        if (show)
        {
            NoMeterTitle.Text = _everConnected ? "Reconnecting to the meter…" : "Looking for the meter…";
            NoMeterStatus.Text = ConnText.Text;
        }
        var v = show ? Visibility.Visible : Visibility.Collapsed;
        if (NoMeter.Visibility != v) NoMeter.Visibility = v;
    }

    /// <summary>Run on the UI thread (from any thread).</summary>
    private void OnUi(Action a)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(a);
    }

    // ------------------------------------------------------------------
    // Readings

    /// <summary>A reading (connection thread): beep first, then the screen.</summary>
    private void OnMeasured(Measurement m)
    {
        _beep.Update(m);
        Interlocked.Exchange(ref _lastReadingAt, _clock.ElapsedMilliseconds);
        var (point, reset) = _chart.Add(m, _clock.ElapsedMilliseconds);
        static string Fmt(Reading? r) => r == null ? "—" : r.Text + r.Unit;
        string rel = RelText(m);
        lock (_pendingLock)
        {
            if (reset) { _pendingPoints.Clear(); _pendingReset = true; }
            if (point != null) _pendingPoints.Add(point);
            _pending = m;
            _pendingMin = Fmt(_chart.Min);
            _pendingMax = Fmt(_chart.Max);
            _pendingTime = _chart.Time;
            _pendingRel = rel;
            if (_uiQueued) return;
            _uiQueued = true;
        }
        OnUi(FlushReadings);
    }

    /// <summary>
    /// What the meter shows after "REL:": the reference value while REL is on,
    /// else the function's fixed zero (<see cref="RelZero"/>). Connection thread.
    /// </summary>
    private string RelText(Measurement m)
    {
        var prev = _prev;
        _prev = m;
        bool sameMode = prev != null && prev.Mode.Mode == m.Mode.Mode;
        if (!m.Rel || !sameMode) _relRef = null;
        if (m.Rel && sameMode && !prev!.Rel && !prev.Main.None && !prev.Main.Ol) _relRef = prev.Main;
        if (m.Rel) return _relRef is { } r ? r.Text + r.Unit : "on";   // switched on before we connected: value unknown
        return RelZero(m.Mode.Fn);
    }

    /// <summary>
    /// What the meter shows after "REL:" while REL is off: a fixed zero per
    /// function, not in the reading's own format (user, from the meter: Hz
    /// "0.0000Hz" while the reading has 3 decimals). Continuity and °C are a guess.
    /// </summary>
    internal static string RelZero(Fn fn) => fn switch
    {
        Fn.V or Fn.Diode => "0.0000V",
        Fn.A => "0.00mA",
        Fn.R or Fn.Cont => "0.000MΩ",
        Fn.C => "0.000nF",
        Fn.Hz => "0.0000Hz",
        Fn.Temp => "0.0°C",
        _ => "0",
    };

    private void FlushReadings()
    {
        string min, max;
        lock (_pendingLock)
        {
            _uiQueued = false;
            if (_pending == null) return;
            if (_pendingReset) Chart.Clear();
            foreach (var p in _pendingPoints) Chart.Add(p);
            _pendingPoints.Clear();
            _pendingReset = false;
            _m = _pending;
            Chart.Time = _pendingTime;
            min = _pendingMin;
            max = _pendingMax;
            _rel = _pendingRel;
        }
        if (!_connected) return;   // a late reading after the connection dropped
        StMin.Text = min;
        StMax.Text = max;
        Render();
    }

    // ------------------------------------------------------------------
    // Drawing the meter screen

    private void Render()
    {
        var m = _m;

        // status bar
        SbAuto.Text = m == null ? "" : m.Mode.Auto ? "AUTO" : "MAN";
        SbRun.Text = m == null ? "" : m.Hold ? "HOLD" : "RUN";
        int bars = m?.Battery ?? 0;
        var battBrush = bars <= 1 ? BattLow : BattOk;
        for (int i = 0; i < SbBatt.Children.Count; i++)
            ((Rectangle)SbBatt.Children[i]).Fill = i < bars ? battBrush : Brushes.Transparent;
        RenderClock();

        // reading
        // "-----" only without readings. A reading without a value (value FFFF,
        // format 0, e.g. °C without a probe) is 0L on the meter, orange like a value.
        if (m == null) { Digits.Text = "-----"; Digits.Foreground = GreyBrush; }
        else { Digits.Text = m.Main.None || m.Main.Ol ? "0L" : m.Main.Text; Digits.Foreground = _alarm ? GreenBrush : OrangeBrush; }
        var unitBrush = _alarm ? GreenBrush : OrangeBrush;
        Unit.Text = m?.Main.Unit ?? "";
        Unit.Foreground = unitBrush;
        Coupling.Stroke = unitBrush;
        // Symbol above the unit: DC/AC for V and A, the beep or diode symbol next to Ω / V.
        string? geo = m?.Mode.Fn switch
        {
            Fn.V or Fn.A => m.Mode.Sub switch { 1 => "AcGeo", 2 => "AcDcGeo", _ => "DcGeo" },
            Fn.Cont => "BeepGeo",
            Fn.Diode => "DiodeGeo",
            _ => null,
        };
        Coupling.Data = geo == null ? null : (Geometry)FindResource(geo);
        // The V / A key shows the coupling it was last in, like the meter.
        if (geo != null && m!.Mode.Fn == Fn.V) TabVSym.Data = (Geometry)FindResource(geo);
        if (geo != null && m!.Mode.Fn == Fn.A) TabASym.Data = (Geometry)FindResource(geo);
        Coupling.Fill = m?.Mode.Fn == Fn.Diode ? unitBrush : null;

        // Aux1 / Aux2 at the top (AC+DC: the AC part ~ left, the DC part ⎓ right, like the meter).
        bool acdc = m?.Mode.Fn is Fn.V or Fn.A && m.Mode.Sub == 2;
        SetAux(Aux1, m?.Aux1, acdc ? "~" : "");
        SetAux(Aux2, m?.Aux2, acdc ? "⎓" : "");
        Aux1.Foreground = Aux2.Foreground = unitBrush;

        // keys
        foreach (Button b in Tabs.Children)
            b.Background = m != null && int.Parse((string)b.Tag) == m.Mode.Tab ? AccentBrush : TileBrush;
        // REL: always a value, like the meter (zero while off, the reference while on).
        StRel.Text = m == null ? "—" : _rel;
        if (m == null) { StMin.Text = StMax.Text = "—"; }

        RenderChart();
    }

    /// <summary>
    /// A small readout: value, a gap, unit. Like the meter, the unit sits a
    /// little away from the value, and far away after 0L (the 0L stands where
    /// the digits would be).
    /// </summary>
    private static void SetAux(TextBlock t, Reading? r, string mark)
    {
        t.Inlines.Clear();
        if (r == null) return;
        t.Inlines.Add(new Run(r.Ol ? "0L" : r.Text));
        t.Inlines.Add(new InlineUIContainer(new FrameworkElement { Width = r.Ol ? 40 : 4 }));
        t.Inlines.Add(new Run(r.Unit + mark));
    }

    // ------------------------------------------------------------------
    // Data record (manual 2.2.5): click the reading to put it in the next of
    // 5 slots (the oldest is overwritten), the newest is orange; hold 1 s to
    // clear. Kept in the app, the meter's own records are not sent.

    private readonly string[] _records = ["", "", "", "", ""];
    private int _recordLast = -1;
    private DispatcherTimer? _pressTimer;

    private Point _pressPoint;
    private (int Slot, string Old, int Last)? _undoRecord;   // the last click's record, undone by a double-click

    private void Digits_Down(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            // Double-click switches screen only, like elsewhere on the screen:
            // take back the value the first click stored.
            _pressTimer?.Stop();
            if (_undoRecord is { } u)
            {
                _records[u.Slot] = u.Old;
                _recordLast = u.Last;
                _undoRecord = null;
                RenderRecords();
            }
            SetChromeless(!_chromeless);
            e.Handled = true;
            return;
        }
        _undoRecord = null;
        _pressPoint = e.GetPosition(this);
        DigitsBox.CaptureMouse();
        _pressTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) =>
        {
            _pressTimer!.Stop();
            Array.Fill(_records, "");
            _recordLast = -1;
            RenderRecords();
        }, Dispatcher);
        _pressTimer.Stop();
        _pressTimer.Start();
        e.Handled = true;
    }

    private void Digits_Up(object sender, MouseButtonEventArgs e)
    {
        bool shortPress = _pressTimer?.IsEnabled == true;   // else a long press: already cleared
        _pressTimer?.Stop();
        DigitsBox.ReleaseMouseCapture();   // (raises LostMouseCapture: the timer is already stopped)
        if (!shortPress) return;
        var m = _m;
        if (m == null || m.Main.None || m.Main.Ol || !DigitsBox.IsMouseOver) return;   // like the meter: not in OL
        int slot = (_recordLast + 1) % _records.Length;
        _undoRecord = (slot, _records[slot], _recordLast);
        _recordLast = slot;
        _records[slot] = m.Main.Text + m.Main.Unit;
        RenderRecords();
        e.Handled = true;
    }

    // Screen only: dragging from the reading moves the window (no record, no clear).
    private void Digits_Move(object sender, MouseEventArgs e)
    {
        if (!_chromeless || !DigitsBox.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(this) - _pressPoint;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _pressTimer?.Stop();
        DigitsBox.ReleaseMouseCapture();
        try { DragMove(); } catch (InvalidOperationException) { /* button already up */ }
    }

    // Capture lost (Alt+Tab, a dialog) before the button came up: no long press.
    private void Digits_LostCapture(object sender, MouseEventArgs e) => _pressTimer?.Stop();

    private void RenderRecords()
    {
        for (int i = 0; i < _records.Length; i++)
        {
            var t = (TextBlock)((Border)Blocks.Children[i]).Child;
            t.Text = _records[i];
            t.Foreground = i == _recordLast ? OrangeBrush : Brushes.White;
        }
    }

    private void RenderChart()
    {
        var s = _settings.Current;
        int perDiv = ChartDivs.Contains(s.ChartDiv) ? s.ChartDiv : 640;
        double win = perDiv * (double)ChartView.Cols;
        AxRate.Text = perDiv.ToString(CultureInfo.InvariantCulture) + "mS/div";
        Chart.WindowMs = win;
        Chart.Alarm = _alarm;
        var scale = Chart.Refresh();
        string unit = _m?.Mode.BaseUnit ?? "";
        if (scale is var (mn, mx))
        {
            AxMax.Text = ChartView.FormatSi(mx, unit);
            AxMid.Text = ChartView.FormatSi((mx + mn) / 2, unit);
            AxMin.Text = ChartView.FormatSi(mn, unit);
        }
        else AxMax.Text = AxMid.Text = AxMin.Text = "—";
    }

    private void RenderClock()
    {
        long s = _connectedAt < 0 ? 0 : (_clock.ElapsedMilliseconds - _connectedAt) / 1000;
        SbTime.Text = $"{s / 3600:00}:{s / 60 % 60:00}:{s % 60:00}";
    }

    private void SetAlarm(bool on)
    {
        _alarm = on;
        ShortBand.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        Blocks.Visibility = on ? Visibility.Hidden : Visibility.Visible;
        // The window background flashes; in screen-only mode there is hardly any
        // background left, so the bezel flashes too, and stronger.
        bool flash = on && _settings.Current.Flash;
        byte alpha = _chromeless ? (byte)0xB0 : (byte)0x60;
        Stage.Background = flash ? FlashBrush(alpha) : Brushes.Transparent;
        Bezel.Background = flash && _chromeless ? FlashBrush(alpha) : BezelBrush;
        Render();
    }

    /// <summary>The flash colour, partly see-through, over the window background.</summary>
    private Brush FlashBrush(byte alpha)
    {
        var c = ParseColor(_settings.Current.FlashColor) ?? DefaultFlash;
        var b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        b.Freeze();
        return b;
    }

    private void SetStatus(string kind, string text)
    {
        ConnText.Text = text;
        ConnDot.Fill = kind switch
        {
            "ok" => GreenBrush,
            "search" or "warn" => Frozen(0xff, 0xb5, 0x47),
            "off" => Frozen(0xff, 0x5a, 0x5a),
            _ => GreyBrush,
        };
    }

    /// <summary>
    /// The Bluetooth icon is blue only while readings arrive (newest under
    /// 1.5 s old), so it goes grey as soon as the meter is off or on another
    /// page, also before the connection thread has given up on the port.
    /// </summary>
    private void RenderLink()
    {
        long last = Interlocked.Read(ref _lastReadingAt);
        bool live = _connected && last >= 0 && _clock.ElapsedMilliseconds - last < 1500;
        var brush = live ? LinkOn : LinkOff;
        if (SbLink.Stroke != brush) SbLink.Stroke = brush;
    }

    private void SetConnected(bool on)
    {
        if (_connected && !on) _disconnectedAt = _clock.ElapsedMilliseconds;
        _connected = on;
        _everConnected |= on;
        _connectedAt = on ? _clock.ElapsedMilliseconds : -1;
        ReconnectBtn.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        RenderNoMeter();
        if (!on) { _m = null; SetAlarm(false); }
        RenderLink();
        Render();
    }

    // ------------------------------------------------------------------
    // Log

    public sealed record LogLine(string Text, Brush Brush);

    private void AddLog(string text, bool err)
    {
        _log.Add(new LogLine(DateTime.Now.ToString("HH:mm:ss") + "  " + text, err ? LogErr : LogText));
        while (_log.Count > 300) _log.RemoveAt(0);
        LogList.ScrollIntoView(_log[^1]);
    }

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        // The clipboard can be locked by another program; that must not crash the app.
        try { Clipboard.SetText(string.Join(Environment.NewLine, _log.Select(l => l.Text))); }
        catch (System.Runtime.InteropServices.ExternalException ex) { AddLog("Copy failed: " + ex.Message, true); }
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e) => _log.Clear();

    // ------------------------------------------------------------------
    // Settings

    private void SettingsToUi()
    {
        _loading = true;
        var s = _settings.Current;
        Select(BeepIn, s.BeepIn);
        Threshold.Value = s.Threshold;
        Freq.Value = s.Freq;
        Variable.IsChecked = s.Variable;
        Select(Wave, s.Wave);
        Vol.Value = s.Vol;
        HoldMs.Value = s.Hold;
        Flash.IsChecked = s.Flash;
        Poll.Value = s.Poll;
        _loading = false;
        Labels();
    }

    private void Labels()
    {
        var s = _settings.Current;
        ThresholdV.Text = $"< {s.Threshold:0} Ω";
        FreqV.Text = $"{s.Freq:0} Hz";
        VolV.Text = $"{s.Vol} %";
        HoldV.Text = $"{s.Hold} ms";
        PollV.Text = s.Poll > 0 ? $"{s.Poll} ms" : "as fast as possible";
        FlashSwatch.Background = new SolidColorBrush(ParseColor(s.FlashColor) ?? DefaultFlash);
        FlashColorBtn.ToolTip = "Choose a colour (now " + s.FlashColor + ")";
        // The colour only matters when the window flashes.
        FlashColorPanel.IsEnabled = s.Flash;
        FlashColorPanel.Opacity = s.Flash ? 1 : 0.45;
    }

    /// <summary>Any settings control changed: copy all controls into a new settings object.</summary>
    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsInitialized || _settings == null) return;
        var before = _settings.Current;
        _settings.Update(s => s with
        {
            BeepIn = TagOf(BeepIn) ?? s.BeepIn,
            Threshold = Threshold.Value,
            Freq = Freq.Value,
            Variable = Variable.IsChecked == true,
            Wave = TagOf(Wave) ?? s.Wave,
            Vol = (int)Vol.Value,
            Hold = (int)HoldMs.Value,
            Flash = Flash.IsChecked == true,
            Poll = (int)Poll.Value,
            PortPick = TagOf(PortPick) ?? s.PortPick,
        });
        Labels();
        if (_settings.Current.PortPick != before.PortPick) _meter.Reconnect();
    }

    private static readonly Color DefaultFlash = Color.FromRgb(0x2f, 0xd3, 0x5a);

    /// <summary>
    /// The Windows colour dialog for the flash colour. Its 16 custom colours
    /// are saved too, so colours the user made stay available.
    /// </summary>
    private void FlashColor_Click(object sender, RoutedEventArgs e)
    {
        var s = _settings.Current;
        var saved = s.CustomColors.Length > 0 ? s.CustomColors : SuggestedColors;
        var custom = Enumerable.Range(0, 16)
            .Select(i => i < saved.Length ? ParseColor(saved[i]) ?? Colors.White : Colors.White)
            .ToArray();
        var picked = ColorPicker.Show(this, ParseColor(s.FlashColor) ?? DefaultFlash, custom);
        _settings.Update(x => x with
        {
            FlashColor = picked is { } c ? ColorPicker.ToHex(c) : x.FlashColor,
            CustomColors = custom.Select(ColorPicker.ToHex).ToArray(),
        });
        Labels();
    }

    private void FillPorts(IReadOnlyList<PortInfo> ports)
    {
        _loading = true;
        string cur = _settings.Current.PortPick;
        PortPick.Items.Clear();
        PortPick.Items.Add(new ComboBoxItem { Tag = "", Content = "Automatic (finds the DM40 by name)" });
        var names = ports.Select(p => p.Name).ToList();
        if (cur != "" && !names.Contains(cur)) names.Add(cur);
        foreach (var n in names)
        {
            var p = ports.FirstOrDefault(x => x.Name == n);
            string label = p == null ? "" : p.Device != "" ? " – " + p.Device : p.Incoming ? " – Bluetooth incoming" : p.Bluetooth ? " – Bluetooth" : "";
            PortPick.Items.Add(new ComboBoxItem { Tag = n, Content = n + label });
        }
        Select(PortPick, cur);
        _loading = false;
    }

    private static void Select(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag) ?? box.Items[0];

    private static string? TagOf(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    // ------------------------------------------------------------------
    // Buttons and keys

    private void Tab_Click(object sender, RoutedEventArgs e) =>
        _meter.Send(Dm40.CmdMode, ModeBytes.ForTab(int.Parse((string)((Button)sender).Tag), _meter.Last?.Mode));

    // RUN/HOLD and REL on the screen: the meter's flag in the readings
    // decides what is shown, not the click.
    private void Hold_Click(object sender, RoutedEventArgs e) =>
        _meter.Send(Dm40.CmdHold, (byte)(_meter.Last?.Hold == true ? 0 : 1));

    private void Rel_Click(object sender, RoutedEventArgs e) =>
        _meter.Send(Dm40.CmdRel, (byte)(_meter.Last?.Rel == true ? 0 : 1));

    // The time scale next to the chart: 160 → 320 → 640 mS/div, like the meter.
    private static readonly int[] ChartDivs = [160, 320, 640];

    private void ChartDiv_Click(object sender, RoutedEventArgs e)
    {
        int i = Array.IndexOf(ChartDivs, _settings.Current.ChartDiv);
        _settings.Update(s => s with { ChartDiv = ChartDivs[(i + 1) % ChartDivs.Length] });
        RenderChart();
    }

    private void Mute_Click(object sender, RoutedEventArgs e) => SetMuted(!_beep.Muted);

    private void SetMuted(bool on)
    {
        _beep.Muted = on;
        MuteIcon.Text = on ? "\uE74F" : "\uE767";
        MuteIcon.Foreground = on ? MutedBrush : Brushes.White;
        BtnMute.ToolTip = (on ? "App sound is OFF" : "App sound is on") + " (click or M)";
    }

    private bool PaneOpen => SettingsPane.Visibility == Visibility.Visible;
    private bool HelpShown => HelpContent.Visibility == Visibility.Visible;

    /// <summary>Settings and help share the side pane; the icon of the one already shown closes it.</summary>
    private void Settings_Click(object sender, RoutedEventArgs e) => TogglePane(help: false);

    private void Help_Click(object sender, RoutedEventArgs e) => TogglePane(help: true);

    private void TogglePane(bool help)
    {
        if (PaneOpen && HelpShown == help) { ShowSettings(false); return; }
        ShowPaneContent(help);
        ShowSettings(true);
    }

    private void ShowPaneContent(bool help)
    {
        HelpContent.Visibility = help ? Visibility.Visible : Visibility.Collapsed;
        SettingsContent.Visibility = help ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The Bluetooth icon opens the connection tab (status and log).</summary>
    private void Link_Click(object sender, RoutedEventArgs e)
    {
        ShowPaneContent(help: false);
        SettingsTabs.SelectedItem = ConnTab;
        ShowSettings(true);
    }

    private void CloseSettings_Click(object sender, RoutedEventArgs e) => ShowSettings(false);

    /// <summary>About tab: version and copyright from the assembly, runtime and OS.</summary>
    private void FillAbout()
    {
        var asm = typeof(MainWindow).Assembly;
        string version = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
            ?? asm.GetName().Version?.ToString() ?? "?";
        int plus = version.IndexOf('+'); // drop the source revision the SDK appends
        if (plus >= 0) version = version[..plus];
        AboutVersion.Text = "Version " + version;
        AboutCopyright.Text = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyCopyrightAttribute), false)
            .OfType<System.Reflection.AssemblyCopyrightAttribute>().FirstOrDefault()?.Copyright ?? "";
        AboutRuntime.Text = $"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})";
    }

    private void Link_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        OpenShell(e.Uri.AbsoluteUri);
        e.Handled = true;
    }

    private void SettingsFolder_Click(object sender, RoutedEventArgs e)
    {
        string dir = System.IO.Path.GetDirectoryName(AppSettings.FilePath)!;
        Directory.CreateDirectory(dir);
        OpenShell(dir);
    }

    private void OpenShell(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { AddLog($"Could not open {target}: {ex.Message}", true); }
    }

    private void ShowSettings(bool on)
    {
        if (on == (SettingsPane.Visibility == Visibility.Visible)) return;
        // Screen only: the window grows by the pane, so the screen keeps its size.
        if (_chromeless && WindowState == WindowState.Normal)
        {
            if (on) { Width += PaneWidth; _paneGrew = true; }
            else if (_paneGrew) { Width -= PaneWidth; _paneGrew = false; }
        }
        SettingsPane.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Test_Click(object sender, RoutedEventArgs e) => _beep.Test();

    private void Reconnect_Click(object sender, RoutedEventArgs e) => _meter.Reconnect();

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11) { SetChromeless(!_chromeless); e.Handled = true; return; }
        if (e.Key == Key.F1) { TogglePane(help: true); e.Handled = true; return; }
        if (e.Key == Key.Escape && PaneOpen && Keyboard.FocusedElement is not ComboBoxItem) { ShowSettings(false); e.Handled = true; return; }
        // M toggles the sound, except while typing in or choosing from a control.
        if (e.Key == Key.M && Keyboard.FocusedElement is not (TextBoxBase or ComboBox or ComboBoxItem))
        {
            SetMuted(!_beep.Muted);
            e.Handled = true;
        }
    }

    // ------------------------------------------------------------------
    // Window: screen only (no title bar, no backdrop), always on top, position

    private bool _chromeless;
    private bool _paneGrew;   // screen only: the window was widened for the settings pane
    private System.Windows.Media.Effects.Effect? _bezelShadow;
    private int _frameX;                // width of the side resize border in pixels (from WM_NCCALCSIZE)
    private double PaneWidth => SettingsPane.Width;

    private void Chromeless_Click(object sender, RoutedEventArgs e) => SetChromeless(!_chromeless);

    private void Topmost_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        _settings.Update(s => s with { Topmost = Topmost });
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void StageMenu_Opened(object sender, RoutedEventArgs e)
    {
        MenuChromeless.IsChecked = _chromeless;
        MenuTopmost.IsChecked = Topmost;
        MenuDemo.IsChecked = _demo;
    }

    /// <summary>
    /// Screen only: no title bar and no Mica, just the meter, with a thin
    /// resize border; the screen itself drags the window. Each mode keeps its
    /// own position and size.
    /// </summary>
    private void SetChromeless(bool on, bool saveBounds = true)
    {
        if (saveBounds) SaveBounds();
        bool paneOpen = SettingsPane.Visibility == Visibility.Visible;
        if (paneOpen) ShowSettings(false);
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
        _chromeless = on;
        _bezelShadow ??= Bezel.Effect;
        if (on)
        {
            Background = BezelBrush;   // covers the Mica backdrop
            StageBox.Margin = new Thickness(0);
            Bezel.Effect = null;
            // Windows rounds the window's corners already: no second rounded edge inside.
            Bezel.CornerRadius = new CornerRadius(0);
            Bezel.BorderThickness = new Thickness(0);
            MinWidth = 260;
            MinHeight = 100;   // the aspect ratio (WM_SIZING) sets the real minimum height
        }
        else
        {
            ClearValue(BackgroundProperty);   // the Fluent theme's: transparent, for Mica
            StageBox.Margin = new Thickness(40);
            Bezel.Effect = _bezelShadow;
            // As in the XAML (ClearValue would drop them to 0: they are local values there).
            Bezel.CornerRadius = new CornerRadius(10);
            Bezel.BorderThickness = new Thickness(1);
            MinWidth = 640;
            MinHeight = 480;
        }
        FrameChanged();
        ApplyBounds(on ? _settings.Current.ChromelessBounds : _settings.Current.WindowBounds, saveBounds);
        ChromelessIcon.Text = on ? "\uE740" : "\uE73F";
        BtnChromeless.ToolTip = on
            ? "Show the title bar again (F11, or double-click the screen). Right-click the screen for more."
            : "Screen only: hide the title bar (F11, or double-click the screen). Right-click the screen for more.";
        if (_settings.Current.Chromeless != on) _settings.Update(s => s with { Chromeless = on });
        SetAlarm(_alarm);
        if (paneOpen) ShowSettings(true);
        // After the new frame and size have reached the window.
        Dispatcher.BeginInvoke(SnapToRatio, DispatcherPriority.Loaded);
    }

    /// <summary>Screen only: the screen's proportions (bezel included), so resizing leaves no bars.</summary>
    private const double ScreenRatio = 502 / 342.0;

    /// <summary>
    /// Screen only: change one side of the window rectangle <paramref name="r"/>
    /// (screen pixels) so the screen part keeps <see cref="ScreenRatio"/>.
    /// <paramref name="edge"/> is the WMSZ_* edge being dragged: from the top or
    /// bottom edge the width follows, otherwise the height (the bottom moves,
    /// or the top when that edge is dragged).
    /// </summary>
    private void FitRatio(IntPtr hwnd, ref Win32Rect r, int edge)
    {
        GetWindowRect(hwnd, out var w);
        GetClientRect(hwnd, out var c);
        double sx = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int ncW = w.Right - w.Left - c.Right, ncH = w.Bottom - w.Top - c.Bottom;
        if (SettingsPane.Visibility == Visibility.Visible) ncW += (int)Math.Round(PaneWidth * sx);
        int minW = Math.Max((int)(MinWidth * sx) - ncW, (int)(160 * sx));
        if (edge is WMSZ_TOP or WMSZ_BOTTOM)
        {
            int h = Math.Max(r.Bottom - r.Top - ncH, (int)Math.Round(minW / ScreenRatio));
            r.Right = r.Left + ncW + (int)Math.Round(h * ScreenRatio);
            if (edge == WMSZ_TOP) r.Top = r.Bottom - ncH - h; else r.Bottom = r.Top + ncH + h;
        }
        else
        {
            int cw = Math.Max(r.Right - r.Left - ncW, minW);
            if (edge is WMSZ_LEFT or WMSZ_TOPLEFT or WMSZ_BOTTOMLEFT) r.Left = r.Right - ncW - cw;
            else r.Right = r.Left + ncW + cw;
            int h = ncH + (int)Math.Round(cw / ScreenRatio);
            if (edge is WMSZ_TOPLEFT or WMSZ_TOPRIGHT) r.Top = r.Bottom - h; else r.Bottom = r.Top + h;
        }
    }

    /// <summary>Screen only: give the window the screen's proportions (e.g. older saved bounds), keeping the width.</summary>
    private void SnapToRatio()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!_chromeless || hwnd == IntPtr.Zero || WindowState != WindowState.Normal) return;
        GetWindowRect(hwnd, out var r);
        var fit = r;
        FitRatio(hwnd, ref fit, WMSZ_RIGHT);
        if (fit.Right - fit.Left == r.Right - r.Left && fit.Bottom - fit.Top == r.Bottom - r.Top) return;
        // SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, fit.Right - fit.Left, fit.Bottom - fit.Top, 0x0002 | 0x0004 | 0x0010);
    }

    /// <summary>
    /// Put the window at saved bounds when they are still on a screen; else
    /// the default size for the mode, around the current centre (or centred
    /// on the screen at startup).
    /// </summary>
    private void ApplyBounds(double[]? b, bool shown)
    {
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (b != null && new Rect(b[0], b[1], b[2], b[3]) is var r
            && Rect.Intersect(r, screen) is { IsEmpty: false } i && i.Width >= 100 && i.Height >= 100)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = r.X; Top = r.Y; Width = r.Width; Height = r.Height;
            return;
        }
        // Screen only: the meter's own proportions (502 x 342), not too big.
        double w = _chromeless ? 560 : 1100, h = _chromeless ? 560 * 342 / 502.0 : 720;
        if (!shown) { Width = w; Height = h; return; }   // CenterScreen does the rest
        double cx = Left + ActualWidth / 2, cy = Top + ActualHeight / 2;
        Width = w; Height = h;
        Left = cx - w / 2; Top = cy - h / 2;
    }

    /// <summary>Remember position and size of the current mode (without the settings pane it grew for).</summary>
    private void SaveBounds()
    {
        if (!IsLoaded) return;
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (r.IsEmpty) return;
        if (_paneGrew) r.Width -= PaneWidth;
        double[] b = [r.X, r.Y, r.Width, r.Height];
        _settings.Update(s => _chromeless ? s with { ChromelessBounds = b } : s with { WindowBounds = b });
    }

    /// <summary>Drag the window by the screen (screen only); double-click switches the mode.</summary>
    private void Stage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { SetChromeless(!_chromeless); e.Handled = true; return; }
        if (!_chromeless || e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); } catch (InvalidOperationException) { /* button already up */ }
    }

    // Screen only works on the normal window frame, not on WindowChrome
    // (taking WindowChrome away again leaves the window without the Fluent
    // frame and backdrop): WM_NCCALCSIZE gives the caption to the client area,
    // and WM_NCHITTEST makes the top edge a resize border again. The side and
    // bottom borders, the shadow and the rounded corners stay Windows' own.

    private const int WM_NCCALCSIZE = 0x0083, WM_NCHITTEST = 0x0084;
    private const int HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14;
    private const int WM_SIZING = 0x0214;
    private const int WMSZ_LEFT = 1, WMSZ_RIGHT = 2, WMSZ_TOP = 3, WMSZ_TOPLEFT = 4, WMSZ_TOPRIGHT = 5,
        WMSZ_BOTTOM = 6, WMSZ_BOTTOMLEFT = 7;

    /// <summary>Let Windows ask for the frame again (after switching the mode).</summary>
    private void FrameChanged()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        // SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Until WPF has drawn its first frame Windows shows the bare window,
        // which is white: paint it dark instead (the bezel colour in screen
        // only, else about the colour of dark Mica).
        if (msg == WM_ERASEBKGND)
        {
            GetClientRect(hwnd, out var rc);
            FillRect(wParam, ref rc, _chromeless ? BezelGdiBrush : BackdropGdiBrush);
            handled = true;
            return 1;
        }
        if (!_chromeless) return IntPtr.Zero;
        if (msg == WM_NCCALCSIZE && wParam != IntPtr.Zero)
        {
            // The default frame first (side and bottom borders), then the top back to the window's top: no caption.
            int top = Marshal.PtrToStructure<NcCalcSizeParams>(lParam).Rect0.Top;
            int left = Marshal.PtrToStructure<NcCalcSizeParams>(lParam).Rect0.Left;
            DefWindowProc(hwnd, msg, wParam, lParam);
            var p = Marshal.PtrToStructure<NcCalcSizeParams>(lParam);
            _frameX = p.Rect0.Left - left;
            // Maximized, the window hangs over the screen edge by the border: keep that part out.
            p.Rect0.Top = top + (WindowState == WindowState.Maximized ? _frameX : 0);
            Marshal.StructureToPtr(p, lParam, false);
            handled = true;
            return IntPtr.Zero;
        }
        if (msg == WM_SIZING)
        {
            // Keep the screen's proportions while the user drags an edge: no black bars.
            var r = Marshal.PtrToStructure<Win32Rect>(lParam);
            FitRatio(hwnd, ref r, (int)wParam);
            Marshal.StructureToPtr(r, lParam, false);
            handled = true;
            return 1;
        }
        if (msg == WM_NCHITTEST && WindowState == WindowState.Normal)
        {
            // The top edge resizes, like the other edges.
            int x = (short)((long)lParam & 0xFFFF), y = (short)(((long)lParam >> 16) & 0xFFFF);
            GetWindowRect(hwnd, out var r);
            int edge = Math.Max(_frameX, 4);
            if (y >= r.Top && y < r.Top + edge)
            {
                handled = true;
                return x < r.Left + edge * 2 ? HTTOPLEFT : x >= r.Right - edge * 2 ? HTTOPRIGHT : HTTOP;
            }
        }
        return IntPtr.Zero;
    }

    private const int WM_ERASEBKGND = 0x0014;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    // GDI brushes (COLORREF is 0x00BBGGRR) for WM_ERASEBKGND; they live as long as the app.
    private static readonly IntPtr BackdropGdiBrush = CreateSolidBrush(0x00202020);
    private static readonly IntPtr BezelGdiBrush = CreateSolidBrush(0x00060505);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(int color);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref Win32Rect rect, IntPtr brush);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NcCalcSizeParams { public Win32Rect Rect0, Rect1, Rect2; public IntPtr Pos; }

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Win32Rect rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out Win32Rect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    // ------------------------------------------------------------------

    /// <summary>A colour like "#2fd35a", or null when the text (e.g. hand-edited in settings.json) is not one.</summary>
    private static Color? ParseColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        try { return ColorConverter.ConvertFromString(hex) as Color?; }
        catch (Exception ex) when (ex is FormatException or NotSupportedException) { return null; }
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
