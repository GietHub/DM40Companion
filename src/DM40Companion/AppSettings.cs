using System.Text.Json;

namespace DM40Companion;

/// <summary>
/// User settings, stored as JSON in %LOCALAPPDATA%\DM40Companion\settings.json.
/// The object is immutable once published: a change makes a new one
/// (<c>with</c>), so the connection and audio threads always see a
/// consistent set.
/// </summary>
public sealed record AppSettings
{
    // Beep
    public string BeepIn { get; init; } = "cont";        // cont | cont+diode | never
    public double Threshold { get; init; } = 67;         // Ω, continuity
    public double Freq { get; init; } = 1000;            // Hz
    public bool Variable { get; init; }                  // pitch rises as R falls
    public string Wave { get; init; } = "square";        // square | sawtooth | triangle | sine
    public int Vol { get; init; } = 60;                  // %
    public int Hold { get; init; } = 150;                // ms the beep lasts after the last short

    // Visual
    public bool Flash { get; init; } = true;
    public string FlashColor { get; init; } = "#2fd35a";
    public string[] CustomColors { get; init; } = [];   // the colour dialog's 16 custom colours
    public int ChartDiv { get; init; } = 640;            // chart ms per division (160 | 320 | 640), like the meter

    // Window
    public bool Chromeless { get; init; }                // screen only: no title bar, no backdrop
    public bool Topmost { get; init; }                   // always on top
    public double[]? WindowBounds { get; init; }         // left, top, width, height of the normal window
    public double[]? ChromelessBounds { get; init; }     // the same, in screen-only mode

    // Connection
    public int Poll { get; init; }                       // ms between readings (0 = as fast as possible)
    public string PortPick { get; init; } = "";          // "" = automatic
    public string LastPort { get; init; } = "";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DM40Companion", "settings.json");

    // Settings file of the app's previous name (DM40 Desk), read once if the new file does not exist yet.
    private static string OldFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DM40Desk", "settings.json");

    /// <summary>
    /// The settings with every value in the range the settings pane allows.
    /// settings.json can be edited by hand: a threshold of 0 would silence
    /// the beep, a null string would crash the window.
    /// </summary>
    public AppSettings Normalized() => this with
    {
        BeepIn = BeepIn is "cont" or "cont+diode" or "never" ? BeepIn : "cont",
        Threshold = Math.Clamp(double.IsFinite(Threshold) ? Threshold : 67, 1, 200),
        Freq = Math.Clamp(double.IsFinite(Freq) ? Freq : 1000, 150, 1250),
        Wave = Wave is "square" or "sawtooth" or "triangle" or "sine" ? Wave : "square",
        Vol = Math.Clamp(Vol, 0, 100),
        Hold = Math.Clamp(Hold, 0, 1000),
        FlashColor = string.IsNullOrWhiteSpace(FlashColor) ? "#2fd35a" : FlashColor,
        CustomColors = CustomColors is null ? [] : CustomColors.Where(c => !string.IsNullOrWhiteSpace(c)).Take(16).ToArray(),
        ChartDiv = ChartDiv is 160 or 320 or 640 ? ChartDiv : 640,
        WindowBounds = ValidBounds(WindowBounds),
        ChromelessBounds = ValidBounds(ChromelessBounds),
        Poll = Math.Clamp(Poll, 0, 500),
        PortPick = PortPick ?? "",
        LastPort = LastPort ?? "",
    };

    /// <summary>Left, top, width, height with a usable size, or null. Whether it is on a screen is up to the window.</summary>
    private static double[]? ValidBounds(double[]? b) =>
        b is { Length: 4 } && b.All(double.IsFinite) && b[2] >= 100 && b[3] >= 100 ? b : null;

    public static AppSettings Load()
    {
        try
        {
            string path = File.Exists(FilePath) ? FilePath : OldFilePath;
            if (File.Exists(path))
                return (JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json) ?? new()).Normalized();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return new();
    }

    /// <summary>Write the file; via a temporary file, so a crash halfway never leaves a broken settings.json.</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Holds the current settings; any thread may read <see cref="Current"/>.
/// Changes are written to disk 0.5 s after the last one (dragging a slider
/// changes the settings many times a second), and at the latest on <see cref="Flush"/>.
/// </summary>
public sealed class SettingsStore : IDisposable
{
    private const int SaveDelayMs = 500;

    private volatile AppSettings _current;
    private readonly bool _persist;
    private readonly object _lock = new();
    private readonly Timer _saveTimer;
    private bool _dirty;

    public SettingsStore(AppSettings initial, bool persist = true)
    {
        _current = initial;
        _persist = persist;
        _saveTimer = new Timer(_ => Flush());
    }

    public AppSettings Current => _current;

    /// <summary>
    /// Change the settings. The UI and the connection thread (LastPort) both
    /// update, so this is locked: otherwise one of two changes at the same moment is lost.
    /// </summary>
    public void Update(Func<AppSettings, AppSettings> change)
    {
        lock (_lock)
        {
            _current = change(_current);
            if (!_persist) return;
            _dirty = true;
            _saveTimer.Change(SaveDelayMs, Timeout.Infinite);
        }
    }

    /// <summary>Write pending changes now (on exit, or from the save timer).</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (!_dirty) return;
            _dirty = false;
            _current.Save();
        }
    }

    public void Dispose()
    {
        _saveTimer.Dispose();
        Flush();
    }
}
