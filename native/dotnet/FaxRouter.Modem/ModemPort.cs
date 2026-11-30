using System.IO.Ports;

namespace FaxRouter.Modem;

/// <summary>Byte transport to a modem (a serial port, or a simulated one in tests).</summary>
public interface IModemPort : IDisposable
{
    string Name { get; }

    /// <summary>Write all bytes; blocks while the modem holds off the DTE (flow control).</summary>
    void Write(ReadOnlySpan<byte> data);

    /// <summary>Read what is available, waiting up to <paramref name="timeout"/>. Returns 0 on timeout.</summary>
    int Read(Span<byte> buffer, TimeSpan timeout);
}

/// <summary>A modem on a (real or USB-CDC) serial port, with RTS/CTS flow control by default.</summary>
public sealed class SerialModemPort : IModemPort
{
    private readonly SerialPort _port;
    private int _timeoutMs = -2;

    public SerialModemPort(string portName, int baudRate = 115200, bool hardwareFlowControl = true)
    {
        _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            Handshake = hardwareFlowControl ? Handshake.RequestToSend : Handshake.None,
            DtrEnable = true, // most modems hang up and ignore commands while DTR is low
            WriteTimeout = 30_000,
            ReadBufferSize = 64 * 1024,
            WriteBufferSize = 4096,
        };
        _port.Open();
    }

    public string Name => _port.PortName;

    public void Write(ReadOnlySpan<byte> data)
    {
        var a = data.ToArray();
        _port.Write(a, 0, a.Length);
    }

    public int Read(Span<byte> buffer, TimeSpan timeout)
    {
        int ms = Math.Max(1, (int)timeout.TotalMilliseconds);
        if (_port.BytesToRead == 0)
        {
            if (ms != _timeoutMs) { _port.ReadTimeout = ms; _timeoutMs = ms; }
            try
            {
                int b = _port.ReadByte();
                if (b < 0) return 0;
                buffer[0] = (byte)b;
                int more = Math.Min(_port.BytesToRead, buffer.Length - 1);
                return 1 + (more > 0 ? ReadAvailable(buffer[1..], more) : 0);
            }
            catch (TimeoutException) { return 0; }
        }
        return ReadAvailable(buffer, Math.Min(_port.BytesToRead, buffer.Length));
    }

    private int ReadAvailable(Span<byte> buffer, int count)
    {
        var a = new byte[count];
        int n = _port.Read(a, 0, count);
        a.AsSpan(0, n).CopyTo(buffer);
        return n;
    }

    public void Dispose()
    {
        try { _port.DtrEnable = false; } catch { }
        _port.Dispose();
    }
}
