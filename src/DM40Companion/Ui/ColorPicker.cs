using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DM40Companion.Ui;

/// <summary>
/// The Windows common colour dialog (comdlg32 ChooseColor), so WPF needs no
/// WinForms for it. Its 16 "custom colours" are passed in and out, so the
/// app can remember them.
/// </summary>
internal static class ColorPicker
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ChooseColorStruct
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public int rgbResult;
        public IntPtr lpCustColors;
        public int Flags;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public IntPtr lpTemplateName;
    }

    private const int CC_RGBINIT = 0x1, CC_FULLOPEN = 0x2, CC_ANYCOLOR = 0x100;

    // DllImport, not LibraryImport: that one needs unsafe code, for this single call.
#pragma warning disable SYSLIB1054
    [DllImport("comdlg32.dll", EntryPoint = "ChooseColorW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChooseColor(ref ChooseColorStruct cc);
#pragma warning restore SYSLIB1054

    /// <summary>
    /// Show the dialog. Returns the chosen colour, or null when cancelled.
    /// <paramref name="custom"/> (up to 16) is shown as the custom colours and
    /// updated with what the user stored there.
    /// </summary>
    public static Color? Show(Window owner, Color initial, Color[] custom)
    {
        IntPtr buf = Marshal.AllocHGlobal(16 * sizeof(int));
        try
        {
            for (int i = 0; i < 16; i++)
                Marshal.WriteInt32(buf, i * sizeof(int), i < custom.Length ? ToColorRef(custom[i]) : 0xFFFFFF);
            var cc = new ChooseColorStruct
            {
                lStructSize = Marshal.SizeOf<ChooseColorStruct>(),
                hwndOwner = new WindowInteropHelper(owner).Handle,
                rgbResult = ToColorRef(initial),
                lpCustColors = buf,
                Flags = CC_RGBINIT | CC_FULLOPEN | CC_ANYCOLOR,
            };
            bool ok = ChooseColor(ref cc);
            for (int i = 0; i < custom.Length && i < 16; i++)
                custom[i] = FromColorRef(Marshal.ReadInt32(buf, i * sizeof(int)));
            return ok ? FromColorRef(cc.rgbResult) : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    // COLORREF is 0x00BBGGRR.
    private static int ToColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);
    private static Color FromColorRef(int v) => Color.FromRgb((byte)v, (byte)(v >> 8), (byte)(v >> 16));

    public static string ToHex(Color c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";
}
