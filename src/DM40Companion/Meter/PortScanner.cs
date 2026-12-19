using System.IO.Ports;
using Microsoft.Win32;

namespace DM40Companion.Meter;

/// <param name="Name">COM port, e.g. "COM5".</param>
/// <param name="Bluetooth">A Bluetooth SPP port.</param>
/// <param name="Incoming">A Bluetooth port that waits for a remote device to connect (useless here).</param>
/// <param name="Device">The paired device's Bluetooth name, e.g. "C-0-ATK-DM40-1A2B" ("" if unknown).</param>
public sealed record PortInfo(string Name, bool Bluetooth, bool Incoming, string Device);

/// <summary>Finds the COM ports and the Bluetooth device behind each one.</summary>
public static class PortScanner
{

    /// <summary>
    /// The COM ports, with the Bluetooth device behind each one, so the
    /// meter's port is known without probing:
    ///  - HKLM\HARDWARE\DEVICEMAP\SERIALCOMM: present ports (\Device\BthModemN = Bluetooth).
    ///  - HKLM\SYSTEM\CurrentControlSet\Enum\BTHENUM\{SPP}...\&lt;instance&gt;\Device Parameters\PortName:
    ///    the instance id ends in "&amp;&lt;bt address&gt;_..."; address 000000000000 = incoming port.
    ///  - HKLM\SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Devices\&lt;address&gt;\Name: the device name.
    /// </summary>
    public static List<PortInfo> ListPorts()
    {
        var present = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        using (var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM"))
        {
            if (key != null)
                foreach (var dev in key.GetValueNames())
                    if (key.GetValue(dev) is string com)
                        present[com] = dev.Contains("Bth", StringComparison.OrdinalIgnoreCase);
        }
        foreach (var com in SerialPort.GetPortNames())
            present.TryAdd(com, false);

        var bt = BluetoothPorts();
        return present
            .Select(p => bt.TryGetValue(p.Key, out var b)
                ? new PortInfo(p.Key, true, b.Incoming, b.Name)
                : new PortInfo(p.Key, p.Value, false, ""))
            .OrderBy(p => p.Name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && int.TryParse(p.Name.AsSpan(3), out var n) ? n : 999)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static Dictionary<string, (bool Incoming, string Name)> BluetoothPorts()
    {
        var result = new Dictionary<string, (bool, string)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var bthenum = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\BTHENUM");
            if (bthenum == null) return result;
            foreach (var cls in bthenum.GetSubKeyNames())
            {
                using var clsKey = bthenum.OpenSubKey(cls);
                if (clsKey == null) continue;
                foreach (var inst in clsKey.GetSubKeyNames())
                {
                    using var dp = clsKey.OpenSubKey(inst + @"\Device Parameters");
                    if (dp?.GetValue("PortName") is not string port) continue;
                    // "8&1a2b3c4d&0&001122AABBCC_C00000000" -> "001122AABBCC"
                    var tail = inst[(inst.LastIndexOf('&') + 1)..];
                    var addr = tail.Split('_')[0];
                    bool incoming = addr.Trim('0').Length == 0;
                    result[port] = (incoming, incoming ? "" : DeviceName(addr));
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            System.Diagnostics.Debug.WriteLine($"Bluetooth ports: {ex.Message}");
        }
        return result;
    }

    private static string DeviceName(string address)
    {
        try
        {
            using var dev = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Devices\" + address.ToLowerInvariant());
            if (dev?.GetValue("Name") is byte[] raw)
                return System.Text.Encoding.UTF8.GetString(raw).TrimEnd('\0');
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return "";
    }
}
