using System.IO.Ports;

namespace DM40Companion.Meter;

/// <summary>A byte link to the meter: the real COM port or a simulated meter.</summary>
public interface ITransport : IDisposable
{
    IReadOnlyList<PortInfo> ListPorts();

    /// <summary>Open a port. Throws when it cannot be opened (device off, no such port).</summary>
    void Open(string port);
    void Close();
    void Write(byte[] data);

    /// <summary>Drop bytes that arrived but were not read yet (a late answer to an earlier request).</summary>
    void DiscardInput();

    /// <summary>
    /// Read whatever has arrived, waiting at most <paramref name="timeoutMs"/>.
    /// Returns 0 on a timeout; throws IOException when the link is gone.
    /// </summary>
    int Read(byte[] buffer, int timeoutMs);
}

/// <summary>A COM port, read synchronously on the connection's own thread (no event hops).</summary>
public sealed class SerialTransport : ITransport
{
    private SerialPort? _sp;

    public IReadOnlyList<PortInfo> ListPorts() => PortScanner.ListPorts();

    public void Open(string port)
    {
        Close();
        // Opening an outgoing Bluetooth port makes Windows connect to the
        // device: this can take a few seconds, or fail when the meter is off.
        var sp = new SerialPort(port, 115200)
        {
            DtrEnable = true,
            RtsEnable = true,
            ReadBufferSize = 16384,
            WriteTimeout = 1000,
        };
        try
        {
            sp.Open();
            sp.DiscardInBuffer();
        }
        catch
        {
            sp.Dispose();   // else a half-opened port stays locked until the GC runs
            throw;
        }
        _sp = sp;
    }

    public void Close()
    {
        var sp = _sp;
        _sp = null;
        if (sp == null) return;
        try { sp.Close(); } catch { /* the device may be gone already */ }
        sp.Dispose();
    }

    public void Write(byte[] data)
    {
        var sp = _sp ?? throw new IOException("Port is not open");
        try { sp.Write(data, 0, data.Length); }
        catch (TimeoutException ex) { throw new IOException("Write timed out", ex); }
        catch (InvalidOperationException ex) { throw new IOException(ex.Message, ex); }
    }

    public void DiscardInput()
    {
        var sp = _sp ?? throw new IOException("Port is not open");
        try { sp.DiscardInBuffer(); }
        catch (InvalidOperationException ex) { throw new IOException(ex.Message, ex); }
    }

    public int Read(byte[] buffer, int timeoutMs)
    {
        var sp = _sp ?? throw new IOException("Port is not open");
        try
        {
            sp.ReadTimeout = Math.Max(1, timeoutMs);
            return sp.Read(buffer, 0, buffer.Length);
        }
        catch (TimeoutException) { return 0; }
        catch (InvalidOperationException ex) { throw new IOException(ex.Message, ex); }
    }

    public void Dispose() => Close();
}
