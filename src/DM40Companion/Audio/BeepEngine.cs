using System.Diagnostics;
using DM40Companion.Protocol;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace DM40Companion.Audio;

/// <summary>
/// The beep: decides from each reading whether to sound (only in continuity,
/// optionally a short in diode mode), and makes the tone itself on the
/// Windows audio engine (WASAPI, ~20 ms buffer). Because the tone is
/// generated sample by sample here, it starts within one audio buffer of a
/// reading, independent of the UI.
/// </summary>
public sealed class BeepEngine : ISampleProvider, IDisposable
{
    private int _sampleRate = 48000, _channels = 1;
    private readonly SettingsStore _settings;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly System.Threading.Timer _timer;
    private WasapiPlayer? _out;

    private long _untilMs = -1;        // the alarm sounds until this time (clock ms)
    private long _testUntilMs = -1;
    private volatile float _freq = 1000;
    private bool _active;
    private double _phase, _gain;

    public BeepEngine(SettingsStore settings)
    {
        _settings = settings;
        _timer = new System.Threading.Timer(_ => CheckActive(), null, 10, 10);
    }

    public WaveFormat WaveFormat { get; private set; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);

    /// <summary>The alarm (tone + visual) went on or off. Raised on a timer or the connection thread.</summary>
    public event Action<bool>? AlarmChanged;
    public event Action<string>? Error;

    public bool Muted { get; set; }
    public bool Connected { get; set; }

    public void Start()
    {
        try
        {
            // Automatic stream routing (follow a change of default device)
            // only works with BuildAsync, which needs an MTA thread: build there.
            _out = Task.Run(() => new WasapiPlayerBuilder()
                .WithSharedMode()
                .WithEventSync()
                .WithLatency(20)
                .WithDefaultDeviceStreamRouting()   // follows a change of the default speaker/headset
                .BuildAsync()).GetAwaiter().GetResult();
            // Generate in the device's own format: no resampling step.
            var mix = _out.DeviceMixFormat;
            _sampleRate = mix.SampleRate;
            _channels = mix.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(_sampleRate, _channels);
            DeviceInfo = $"{_out.DeviceFriendlyName}, {mix.SampleRate} Hz, {mix.Channels} channels, {mix.Encoding} {mix.BitsPerSample} bit";
            _out.Init(new SampleToWaveProvider(this));
            _out.Play();
        }
        catch (Exception ex)
        {
            _out = null;
            Error?.Invoke("Could not start audio: " + ex.Message);
        }
    }

    /// <summary>The beep frequency for this reading, or null when it should be silent.</summary>
    public static double? BeepFrequency(Measurement m, AppSettings s)
    {
        if (m.Main.None || m.Main.Ol || s.BeepIn == "never") return null;
        double v = m.Main.Si;
        if (m.Mode.Fn == Fn.Cont && v < s.Threshold)
            // Optional: the pitch rises as the resistance falls (up to 1.6x at 0 Ω).
            return s.Variable ? s.Freq * (1.6 - 0.8 * Math.Clamp(v / s.Threshold, 0, 1)) : s.Freq;
        if (s.BeepIn == "cont+diode" && m.Mode.Fn == Fn.Diode && v < 0.05) return s.Freq;
        return null;
    }

    /// <summary>A new reading (connection thread).</summary>
    public void Update(Measurement m)
    {
        var s = _settings.Current;
        if (BeepFrequency(m, s) is double f)
        {
            _freq = (float)f;
            Interlocked.Exchange(ref _untilMs, _clock.ElapsedMilliseconds + Math.Max(s.Hold, 30));
        }
        CheckActive();
    }

    public void Test() => Interlocked.Exchange(ref _testUntilMs, _clock.ElapsedMilliseconds + 600);

    private readonly object _activeLock = new();
    /// <summary>
    /// Raises AlarmChanged when the alarm state changes. Called from the timer
    /// and the connection thread: the state is read, changed and reported
    /// inside the lock, so the two can never report on/off in the wrong order
    /// (which would leave the window showing the alarm after the tone stopped).
    /// The handler must be quick (the window only queues an update).
    /// </summary>
    private void CheckActive()
    {
        lock (_activeLock)
        {
            bool a = Connected && _clock.ElapsedMilliseconds < Interlocked.Read(ref _untilMs);
            if (a == _active) return;
            _active = a;
            AlarmChanged?.Invoke(a);
        }
    }

    public bool Active => _active;

    /// <summary>Diagnostics: how often the audio engine asked for samples, and the last level written.</summary>
    public long ReadCalls => Interlocked.Read(ref _readCalls);
    public float LastPeak { get; private set; }
    public string? DeviceInfo { get; private set; }
    private long _readCalls;

    // ---- audio thread ----
    public int Read(Span<float> buffer)
    {
        Interlocked.Increment(ref _readCalls);
        int ch = _channels, frames = buffer.Length / ch;
        float peak = 0;
        var s = _settings.Current;
        long now = _clock.ElapsedMilliseconds;
        bool test = now < Interlocked.Read(ref _testUntilMs);
        bool alarm = Connected && now < Interlocked.Read(ref _untilMs);
        double freq = test ? s.Freq : _freq;
        // Square and sawtooth are much louder than sine at the same amplitude.
        double level = s.Vol / 100.0 * (s.Wave is "sine" or "triangle" ? 0.7 : 0.3);
        double step = freq / _sampleRate;
        const double smooth = 0.02;   // ~1 ms ramp: no clicks

        for (int i = 0; i < frames; i++)
        {
            bool on = test || alarm;   // always a continuous tone
            double target = on && !Muted ? level : 0;
            _gain += (target - _gain) * smooth;
            _phase += step;
            if (_phase >= 1) _phase -= 1;
            double w = s.Wave switch
            {
                "sine" => Math.Sin(2 * Math.PI * _phase),
                "triangle" => 1 - 4 * Math.Abs(_phase - 0.5),
                "sawtooth" => 2 * _phase - 1,
                _ => _phase < 0.5 ? 1 : -1,
            };
            float v = (float)(w * _gain);
            if (Math.Abs(v) > peak) peak = Math.Abs(v);
            for (int c = 0; c < ch; c++) buffer[i * ch + c] = v;
        }
        buffer[(frames * ch)..].Clear();
        LastPeak = peak;
        return buffer.Length;
    }

    public void Dispose()
    {
        _timer.Dispose();
        _out?.Stop();
        _out?.Dispose();
    }
}
