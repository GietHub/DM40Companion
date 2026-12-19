using System.Collections.Concurrent;
using System.Diagnostics;
using DM40Companion.Protocol;

namespace DM40Companion.Meter;

/// <summary>
/// Finds the meter, keeps the connection and polls readings, on a thread of
/// its own: request and answer never wait on the UI.
/// Events are raised on that thread.
/// </summary>
public sealed class MeterConnection : IDisposable
{
    public const int MeasureTimeoutMs = 500;
    public const int MissesBeforeReconnect = 3;

    private readonly ITransport _t;
    private readonly SettingsStore _settings;
    private readonly bool _simulated;
    private readonly ConcurrentQueue<(byte cmd, byte[] data)> _cmds = new();
    private readonly FrameParser _parser = new();
    private readonly byte[] _rx = new byte[4096];
    private Thread? _thread;
    private volatile bool _stop, _drop;
    private (byte cmd, bool want, int n)? _verify;

    /// <param name="simulated">True for the demo: the simulated meter's port must not
    /// become the last working port, and a manually picked (real) port is ignored.</param>
    public MeterConnection(ITransport transport, SettingsStore settings, bool simulated = false)
    {
        _t = transport;
        _settings = settings;
        _simulated = simulated;
    }

    /// <summary>The settings for finding the port: in the demo always automatic.</summary>
    private AppSettings PortSettings => _simulated ? _settings.Current with { PortPick = "" } : _settings.Current;

    /// <summary>kind: ok | search | warn | off.</summary>
    public event Action<string, string>? Status;
    public event Action<string, bool>? Log;                 // text, is error
    public event Action<IReadOnlyList<PortInfo>>? Ports;
    public event Action<Measurement>? Measured;
    public event Action<bool>? ConnectedChanged;

    public bool Connected { get; private set; }
    public Measurement? Last { get; private set; }
    public IReadOnlyList<PortInfo> LastPorts { get; private set; } = [];
    public (string kind, string text) LastStatus { get; private set; } = ("search", "Starting…");

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "DM40 connection", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Queue a command; it is sent before the next reading.</summary>
    public void Send(byte cmd, params byte[] data)
    {
        if (!Connected) { Log?.Invoke("Not connected", true); return; }
        _cmds.Enqueue((cmd, data));
    }

    public void Reconnect() { _drop = true; Log?.Invoke("Reconnecting", false); }

    // ------------------------------------------------------------------

    private void SetStatus(string kind, string text) { LastStatus = (kind, text); Status?.Invoke(kind, text); }

    private void SetConnected(bool on)
    {
        if (Connected == on) return;
        Connected = on;
        if (!on) Last = null;
        ConnectedChanged?.Invoke(on);
    }

    /// <summary>
    /// Ports to try, best first: outgoing Bluetooth ports named like the
    /// meter (C-0-ATK-DM40-1A2B), the last working port, then outgoing ports
    /// whose name could not be read. Incoming ports and other devices are
    /// never tried.
    /// </summary>
    public static List<string> PortOrder(IReadOnlyList<PortInfo> ports, AppSettings s)
    {
        if (s.PortPick != "") return [s.PortPick];
        var outgoing = ports.Where(p => p.Bluetooth && !p.Incoming).ToList();
        var order = new List<string>();
        order.AddRange(outgoing.Where(p => p.Device.Contains("DM40", StringComparison.OrdinalIgnoreCase)).Select(p => p.Name));
        if (ports.Any(p => p.Name == s.LastPort)) order.Add(s.LastPort);
        order.AddRange(outgoing.Where(p => p.Device == "").Select(p => p.Name));
        return order.Distinct().ToList();
    }

    /// <summary>
    /// The connection thread. An exception escaping a background thread ends
    /// the whole app, so anything unexpected is logged and the search starts over.
    /// </summary>
    private void Run()
    {
        string known = "";   // the port of the last session: retried first and fast
        while (!_stop)
        {
            try { RunOnce(ref known); }
            catch (Exception ex)
            {
                Log?.Invoke("Connection error: " + ex.Message, true);
                SetConnected(false);
                try { _t.Close(); } catch (Exception) { /* already gone */ }
                Sleep(1000);
            }
        }
        _t.Close();
    }

    /// <summary>One round: list the ports, try them in order, run a session on the first DM40.</summary>
    private void RunOnce(ref string known)
    {
        _drop = false;
        IReadOnlyList<PortInfo> ports;
        try { ports = _t.ListPorts(); } catch (Exception ex) { Log?.Invoke("Reading ports: " + ex.Message, true); ports = []; }
        LastPorts = ports;
        Ports?.Invoke(ports);

        var s = PortSettings;
        var order = PortOrder(ports, s);
        if (known != "" && s.PortPick == "") { order.Remove(known); order.Insert(0, known); }
        if (order.Count == 0)
        {
            SetStatus("off", "No Bluetooth port for the DM40 found. Pair the meter (C-0-ATK-DM40-…) in Windows.");
            Sleep(3000);
            return;
        }

        bool hadSession = false;
        foreach (var p in order)
        {
            if (_stop || _drop) break;
            var dev = ports.FirstOrDefault(x => x.Name == p)?.Device;
            SetStatus("search", $"Connecting to {p}{(string.IsNullOrEmpty(dev) ? "" : $" ({dev})")}…");
            char? model;
            try
            {
                _t.Open(p);
                model = Discover();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                Log?.Invoke($"{p}: {ex.Message}", true);
                _t.Close();
                continue;
            }
            if (model != null)
            {
                known = p;
                if (!_simulated && _settings.Current.LastPort != p) _settings.Update(s => s with { LastPort = p });
                Session(p, model.Value);
                hadSession = true;
                break;
            }
            Log?.Invoke($"{p}: no answer from a DM40", false);
            _t.Close();
        }

        if (!hadSession)
        {
            SetStatus("search", known != ""
                ? $"Waiting for the meter on {known}… (is it on the multimeter page?)"
                : "Meter not found. Is Bluetooth on and the meter on the multimeter page? Retrying…");
            Sleep(known != "" ? 300 : 2000);
        }
    }

    private char? Discover()
    {
        for (int i = 0; i < 2; i++)
        {
            var f = Request(Dm40.CmdDiscovery, [], 1500);
            if (f is { Length: >= 9 }) return (char)f[7];
        }
        return null;
    }

    private void Session(string port, char model)
    {
        Log?.Invoke($"DM40{model} found on {port}", false);
        string baseText = $"Connected: DM40{model} on {port}";
        int misses = 0, n = 0;
        double rttSum = 0;
        var rate = Stopwatch.StartNew();
        try
        {
            var ver = Request(Dm40.CmdVersion, [], 800);
            if (ver is { Length: >= 9 }) Log?.Invoke("Firmware V" + (ver[6] / 10.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture), false);
            SetStatus("ok", baseText);
            SetConnected(true);

            while (!_stop && !_drop)
            {
                while (_cmds.TryDequeue(out var c)) RunCommand(c.cmd, c.data);

                var t0 = Stopwatch.GetTimestamp();
                var f = Request(Dm40.CmdMeasure, [], MeasureTimeoutMs);
                var m = f != null ? Measurement.Decode(f) : null;
                if (m != null)
                {
                    misses = 0;
                    n++;
                    rttSum += Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Last = m;
                    VerifyCommand(m);
                    Measured?.Invoke(m);
                    if (rate.ElapsedMilliseconds >= 1000)
                    {
                        SetStatus("ok", $"{baseText} · {n} readings/s · {rttSum / n:0} ms");
                        n = 0; rttSum = 0; rate.Restart();
                    }
                }
                else if (++misses >= MissesBeforeReconnect)
                {
                    // The original firmware switches Bluetooth off outside the
                    // multimeter page: the link is gone. Reopen right away (Run).
                    Log?.Invoke("No more readings (other page on the meter?): reconnecting", false);
                    break;
                }
                int poll = _settings.Current.Poll;
                if (poll > 0) Sleep(poll);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log?.Invoke("Connection lost: " + ex.Message, true);
        }
        // A HOLD/REL/mode click that was not sent any more must not fire on the next connection.
        _cmds.Clear();
        _verify = null;
        SetConnected(false);
        _t.Close();
        SetStatus("search", "Connection lost, reconnecting…");
    }

    /// <summary>
    /// Send a request and wait for the answer with the same command byte.
    /// An answer that came too late for the previous request is dropped first;
    /// else every later reading would be taken one request behind (and the
    /// round-trip time in the status line would be wrong).
    /// </summary>
    private byte[]? Request(byte cmd, byte[] data, int timeoutMs)
    {
        _parser.Clear();
        _t.DiscardInput();
        _t.Write(Dm40.Request(cmd, data));
        long end = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            long left = end - Environment.TickCount64;
            if (left <= 0) return null;
            int got = _t.Read(_rx, (int)Math.Min(left, 100));
            if (got <= 0) continue;
            foreach (var f in _parser.Feed(_rx, got))
                if (f[3] == cmd) return f;
        }
    }

    private static string CmdName(byte cmd) => cmd switch { Dm40.CmdHold => "HOLD", Dm40.CmdRel => "REL", Dm40.CmdMode => "function", _ => $"cmd {cmd}" };

    private void RunCommand(byte cmd, byte[] data)
    {
        var req = Dm40.Request(cmd, data);
        Log?.Invoke($"> {CmdName(cmd)}: {Dm40.Hex(req)}", false);
        var r = Request(cmd, data, 800);
        if (r == null) { Log?.Invoke($"  {CmdName(cmd)}: no answer", true); return; }
        byte status = r.Length > 5 ? r[5] : (byte)0xFF;
        Log?.Invoke($"< {CmdName(cmd)}: {Dm40.Hex(r)} {(status == 0 ? "(OK)" : $"(status {status})")}", status != 0);
        // Check a few readings later whether the meter really took it.
        if (cmd is Dm40.CmdHold or Dm40.CmdRel) _verify = (cmd, data.Length > 0 && data[0] != 0, 0);
    }

    private void VerifyCommand(Measurement m)
    {
        if (_verify is not { } v) return;
        bool got = v.cmd == Dm40.CmdHold ? m.Hold : m.Rel;
        if (got == v.want) { _verify = null; return; }
        if (v.n + 1 < 4) { _verify = v with { n = v.n + 1 }; return; }
        _verify = null;
        string why = "";
        if (v.cmd == Dm40.CmdRel && m.Hold) why = " The meter ignores REL while HOLD is on.";
        else if (v.cmd == Dm40.CmdRel && m.Mode.Fn is Fn.Cont or Fn.Diode or Fn.Hz or Fn.Temp)
            why = " The meter may not have REL in this function; try V, A, Ω or capacitance.";
        Log?.Invoke($"{CmdName(v.cmd)} was not taken by the meter.{why}", true);
    }

    private void Sleep(int ms)
    {
        long end = Environment.TickCount64 + ms;
        while (!_stop && !_drop && Environment.TickCount64 < end) Thread.Sleep(Math.Min(50, ms));
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(2000);
        _t.Dispose();
    }
}
