using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SpanDsp.Interop;

/// <summary>
/// Routes spandsp's own log output (T.30 frames, T.38 packets, modem events) to managed code.
/// Without a sink spandsp writes to stderr, which a GUI or service process does not have.
/// The sink is process-wide and is called on whichever thread is running the fax engine.
/// </summary>
public static unsafe class SpanLog
{
    /// <summary>spandsp severity for protocol flow (T.30 frames sent and received).</summary>
    public const int Flow = 5;
    /// <summary>Flags: prefix each line with the protocol name and the tag.</summary>
    public const int ShowProtocol = 0x80, ShowTag = 0x100;

    private static Action<string>? _sink;

    /// <summary>Sets (or with null, removes) the sink for every spandsp log line.</summary>
    public static void SetSink(Action<string>? sink)
    {
        _sink = sink;
        Native.span_set_message_handler(sink is null ? null : &OnMessage, 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnMessage(nint userData, int level, byte* text)
    {
        try
        {
            var line = Marshal.PtrToStringUTF8((nint)text)?.TrimEnd('\r', '\n', ' ');
            if (!string.IsNullOrEmpty(line)) _sink?.Invoke(line);
        }
        catch { /* never let a logging problem reach native code */ }
    }
}
