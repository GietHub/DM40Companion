using System.Collections.Concurrent;
using System.Diagnostics;
using DM40Companion.Meter;
using DM40Companion.Protocol;

namespace DM40Companion.Tests;

/// <summary>The connection thread against the simulated meter (real timing, a few seconds).</summary>
public class ConnectionTests
{
    private sealed class Harness : IDisposable
    {
        public readonly FakeMeter Meter = new();
        public readonly MeterConnection Conn;
        public readonly ConcurrentQueue<Measurement> Readings = new();
        public readonly ConcurrentQueue<string> Logs = new();

        public Harness()
        {
            Conn = new MeterConnection(Meter, new SettingsStore(new AppSettings(), persist: false));
            Conn.Measured += Readings.Enqueue;
            Conn.Log += (t, _) => Logs.Enqueue(t);
            Conn.Start();
        }

        public bool WaitFor(Func<bool> cond, int ms = 5000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(10); }
            return false;
        }

        public void Dispose() => Conn.Dispose();
    }

    [Fact]
    public void Connects_to_the_named_port_and_reads_fast()
    {
        using var h = new Harness();
        Assert.True(h.WaitFor(() => h.Conn.Connected));
        Assert.Contains(h.Logs, l => l.Contains("found on COM5"));
        Assert.DoesNotContain(h.Logs, l => l.StartsWith("COM3") || l.StartsWith("COM6"));

        h.Readings.Clear();
        Thread.Sleep(1000);
        // 25 ms simulated round trip: well over 20 readings a second
        Assert.True(h.Readings.Count > 20, $"{h.Readings.Count} readings/s");
    }

    [Fact]
    public void Reconnects_quickly_when_the_meter_comes_back()
    {
        using var h = new Harness();
        Assert.True(h.WaitFor(() => h.Conn.Connected));

        h.Meter.Offline = true;                       // meter goes to the generator page
        Assert.True(h.WaitFor(() => !h.Conn.Connected, 3000));
        Thread.Sleep(1000);

        h.Meter.Offline = false;                      // and back
        var sw = Stopwatch.StartNew();
        Assert.True(h.WaitFor(() => h.Conn.Connected, 3000));
        Assert.True(sw.ElapsedMilliseconds < 1000, $"reconnect took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Commands_reach_the_meter()
    {
        using var h = new Harness();
        Assert.True(h.WaitFor(() => h.Conn.Connected));

        h.Conn.Send(Dm40.CmdMode, ModeBytes.DcV);
        Assert.True(h.WaitFor(() => h.Conn.Last?.Mode.Fn == Fn.V));

        h.Conn.Send(Dm40.CmdRel, 1);
        Assert.True(h.WaitFor(() => h.Conn.Last?.Rel == true));

        h.Conn.Send(Dm40.CmdHold, 1);
        Assert.True(h.WaitFor(() => h.Conn.Last?.Hold == true));
    }

    /// <summary>A port that opens but then fails on every write, like a Bluetooth link that drops.</summary>
    private sealed class BrokenTransport : ITransport
    {
        public int Writes;
        public IReadOnlyList<PortInfo> ListPorts() => [new("COM5", true, false, "C-0-ATK-DM40-1A2B")];
        public void Open(string port) { }
        public void Close() { }
        public void DiscardInput() { }
        public void Write(byte[] data) { Interlocked.Increment(ref Writes); throw new System.IO.IOException("link gone"); }
        public int Read(byte[] buffer, int timeoutMs) => throw new System.IO.IOException("link gone");
        public void Dispose() { }
    }

    [Fact]
    public void A_port_that_fails_during_discovery_does_not_stop_the_connection_thread()
    {
        var t = new BrokenTransport();
        var logs = new ConcurrentQueue<string>();
        using var conn = new MeterConnection(t, new SettingsStore(new AppSettings(), persist: false));
        conn.Log += (l, _) => logs.Enqueue(l);
        conn.Start();
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 5000 && t.Writes < 3) Thread.Sleep(10);
        Assert.True(t.Writes >= 3, "the thread stopped retrying");   // still alive and retrying
        Assert.Contains(logs, l => l.Contains("link gone"));
    }

    [Fact]
    public void A_late_answer_is_not_taken_for_the_next_request()
    {
        using var h = new Harness();
        Assert.True(h.WaitFor(() => h.Conn.Connected));
        h.Meter.Mode = ModeBytes.DcV;
        h.Meter.Counting = true;
        // Is each reading the answer to its own request? (Measured runs right after the answer.)
        var inStep = new ConcurrentQueue<bool>();
        h.Conn.Measured += m => inStep.Enqueue(m.Main.Text == h.Meter.LastMeasureRaw.ToString());

        h.Meter.Latency = 700;                        // longer than the 500 ms timeout: answers come late
        Thread.Sleep(1600);
        h.Meter.Latency = 25;
        Thread.Sleep(1000);                           // late answers drain
        inStep.Clear();
        Thread.Sleep(1000);
        Assert.True(inStep.Count > 10, $"{inStep.Count} readings");
        Assert.All(inStep, Assert.True);
    }

    [Fact]
    public void The_demo_ignores_a_manually_picked_port()
    {
        var settings = new SettingsStore(new AppSettings { PortPick = "COM8", LastPort = "COM8" }, persist: false);
        using var conn = new MeterConnection(new FakeMeter(), settings, simulated: true);
        conn.Start();
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 5000 && !conn.Connected) Thread.Sleep(10);
        Assert.True(conn.Connected);
        Assert.Equal("COM8", settings.Current.LastPort);   // the simulated port is not remembered
    }

    [Fact]
    public void Rel_during_hold_is_reported()
    {
        using var h = new Harness();
        Assert.True(h.WaitFor(() => h.Conn.Connected));
        h.Conn.Send(Dm40.CmdMode, ModeBytes.DcV);
        h.Conn.Send(Dm40.CmdHold, 1);
        h.Conn.Send(Dm40.CmdRel, 1);
        Assert.True(h.WaitFor(() => h.Logs.Any(l => l.Contains("ignores REL while HOLD"))));
    }
}
