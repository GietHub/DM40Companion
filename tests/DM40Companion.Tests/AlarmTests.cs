using System.Collections.Concurrent;
using DM40Companion.Audio;
using DM40Companion.Meter;
using DM40Companion.Protocol;

namespace DM40Companion.Tests;

public class AlarmTests
{
    [Fact]
    public void Continuity_short_raises_alarm_end_to_end()
    {
        var store = new SettingsStore(new AppSettings(), persist: false);
        var meter = new FakeMeter();
        using var conn = new MeterConnection(meter, store);
        using var beep = new BeepEngine(store);
        var alarms = new ConcurrentQueue<bool>();
        var vals = new ConcurrentQueue<string>();
        beep.AlarmChanged += alarms.Enqueue;
        conn.ConnectedChanged += on => beep.Connected = on;
        conn.Measured += m => { beep.Update(m); vals.Enqueue($"{m.Mode.Fn} {m.Main.Text} ol={m.Main.Ol} si={m.Main.Si}"); };
        conn.Start();
        conn.Send(Dm40.CmdMode, ModeBytes.Cont);
        var end = DateTime.Now.AddSeconds(7);
        while (DateTime.Now < end && !alarms.Contains(true)) Thread.Sleep(20);
        Assert.True(alarms.Contains(true), string.Join("\n", vals.TakeLast(15)));
    }
}
