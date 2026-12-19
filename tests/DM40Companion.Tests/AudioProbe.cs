using DM40Companion.Audio;
using Xunit.Abstractions;

namespace DM40Companion.Tests;

public class AudioProbe(ITestOutputHelper output)
{
    [Fact]
    public void Engine_pulls_samples_and_plays_test_tone()
    {
        var store = new SettingsStore(new AppSettings(), persist: false);
        using var beep = new BeepEngine(store);
        string? err = null;
        beep.Error += e => err = e;
        beep.Start();
        beep.Test();
        float peak = 0;
        for (int i = 0; i < 40; i++) { Thread.Sleep(10); peak = Math.Max(peak, beep.LastPeak); }
        output.WriteLine($"device: {beep.DeviceInfo}; err: {err}; reads: {beep.ReadCalls}; peak: {peak}");
        Assert.Null(err);
        Assert.True(beep.ReadCalls > 5);
        Assert.True(peak > 0.05f);
    }
}
