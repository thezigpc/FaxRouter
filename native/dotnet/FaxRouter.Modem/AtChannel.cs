using System.Diagnostics;
using System.Text;

namespace FaxRouter.Modem;

/// <summary>Thrown when a modem does not respond or rejects a required command.</summary>
public sealed class ModemException(string message) : Exception(message);

/// <summary>
/// AT command/response layer over an <see cref="IModemPort"/>: buffered reads, response lines (verbose result
/// codes, V1), and DLE-framed binary data. Lines end at LF; CR is dropped. Not thread-safe.
/// </summary>
internal sealed class AtChannel(IModemPort port, Action<string>? log)
{
    public const byte DLE = 0x10, ETX = 0x03, SUB = 0x1A, CAN = 0x18;

    private readonly byte[] _buf = new byte[8192];
    private int _pos, _len;
    private readonly StringBuilder _line = new();

    /// <summary>Called roughly every 20 ms while waiting for the modem (used to run T.30 timers).</summary>
    public Action? Idle { get; set; }

    public IModemPort Port => port;

    private static readonly string[] Finals =
        ["OK", "CONNECT", "ERROR", "NO CARRIER", "BUSY", "NO DIALTONE", "NO DIAL TONE", "NO ANSWER", "+FCERROR", "DELAYED", "BLACKLISTED"];

    public static bool IsFinal(string line) => Finals.Any(f => line.StartsWith(f, StringComparison.Ordinal));

    public void Log(string s) => log?.Invoke(s);

    /// <summary>Next byte, or -1 if none arrives within <paramref name="timeout"/>.</summary>
    public int ReadByte(TimeSpan timeout)
    {
        if (_pos < _len) return _buf[_pos++];
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
            var slice = left < TimeSpan.FromMilliseconds(20) ? left : TimeSpan.FromMilliseconds(20);
            _pos = 0;
            _len = slice > TimeSpan.Zero ? port.Read(_buf, slice) : 0;
            if (_len > 0) return _buf[_pos++];
            Idle?.Invoke();
            if (Stopwatch.GetTimestamp() >= deadline) return -1;
        }
    }

    /// <summary>Next non-empty response line, or null on timeout (a partial line is kept for the next call).</summary>
    public string? ReadLine(TimeSpan timeout)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
            int b = ReadByte(left > TimeSpan.Zero ? left : TimeSpan.Zero);
            if (b < 0) return null;
            if (b == '\n')
            {
                var s = _line.ToString().Trim();
                _line.Clear();
                if (s.Length > 0) { log?.Invoke("<- " + s); return s; }
            }
            else if (b != '\r' && _line.Length < 512) _line.Append((char)b);
        }
    }

    public void Send(string command)
    {
        log?.Invoke("-> " + command);
        _line.Clear();
        port.Write(Encoding.ASCII.GetBytes(command + "\r"));
    }

    public void WriteRaw(ReadOnlySpan<byte> data) => port.Write(data);

    /// <summary>Send a command and wait for its final result code. Intermediate lines go to <paramref name="info"/>.
    /// Returns null on timeout. Unsolicited RING lines are ignored.</summary>
    public string? Command(string command, TimeSpan timeout, List<string>? info = null)
    {
        Send(command);
        return WaitFinal(timeout, info, echo: command);
    }

    public string? WaitFinal(TimeSpan timeout, List<string>? info = null, string? echo = null, Func<bool>? abort = null)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            if (abort?.Invoke() == true) return null;
            var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
            if (left <= TimeSpan.Zero) return null;
            var l = ReadLine(abort is null ? left : (left < TimeSpan.FromMilliseconds(40) ? left : TimeSpan.FromMilliseconds(40)));
            if (l is null) continue;
            if (IsFinal(l)) return l;
            if (l == echo || l == "RING") continue;
            info?.Add(l);
        }
    }

    /// <summary>Command that must succeed with OK.</summary>
    public List<string> Require(string command, TimeSpan? timeout = null)
    {
        var info = new List<string>();
        var r = Command(command, timeout ?? TimeSpan.FromSeconds(5), info);
        if (r != "OK") throw new ModemException($"{port.Name}: '{command}' returned {r ?? "no response"}");
        return info;
    }

    /// <summary>Abort a pending receive/command with CAN and wait for the modem to settle (OK / NO CARRIER).</summary>
    public void Abort()
    {
        log?.Invoke("-> <CAN>");
        port.Write([CAN]);
        var deadline = Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency;
        while (Stopwatch.GetTimestamp() < deadline)
        {
            var l = ReadLine(TimeSpan.FromMilliseconds(200));
            if (l is "OK" or "NO CARRIER" or "ERROR") return;
        }
    }

    /// <summary>Discard anything buffered (stale responses).</summary>
    public void Drain(TimeSpan quiet)
    {
        _pos = _len = 0;
        _line.Clear();
        var tmp = new byte[1024];
        while (port.Read(tmp, quiet) > 0) { }
    }

    /// <summary>Write <paramref name="data"/> with DLE doubling, optionally followed by DLE ETX.</summary>
    public void WriteStuffed(ReadOnlySpan<byte> data, bool end)
    {
        var o = new byte[data.Length * 2 + 2];
        int n = 0;
        foreach (var b in data) { if (b == DLE) o[n++] = DLE; o[n++] = b; }
        if (end) { o[n++] = DLE; o[n++] = ETX; }
        port.Write(o.AsSpan(0, n));
    }
}
