using System.Windows;

namespace DM40Companion;

internal static class Program
{
    /// <summary>Start with --demo for a simulated meter (no Bluetooth needed).</summary>
    [STAThread]
    private static void Main(string[] args)
    {
        bool demo = args.Any(a => a.Equals("--demo", StringComparison.OrdinalIgnoreCase));
        // Fluent (Windows 11) styles for all standard controls, dark, with Mica.
        var app = new Application { ThemeMode = ThemeMode.Dark };
        app.Run(new MainWindow(demo));
    }
}
