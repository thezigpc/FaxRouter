using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SpanDsp.Interop;

/// <summary>Called for each outgoing T.38 IFP packet. <paramref name="repeatCount"/> is spandsp's
/// suggested redundancy (send the same packet that many times, or use UDPTL redundancy).</summary>
public delegate void T38PacketHandler(ReadOnlySpan<byte> ifpPacket, int repeatCount);

/// <summary>Result of a finished fax session (spandsp T.30 phase E).</summary>
public sealed record FaxCompletion(int ResultCode, string ResultText, int PagesTransferred,
    int PagesInFile, int BitRate, bool Ecm)
{
    public bool Success => ResultCode == 0;
}

/// <summary>Supported T.4 compressions (subset of spandsp T4_COMPRESSION_*).</summary>
[Flags]
public enum FaxCompression { T4_1D = 0x02, T4_2D = 0x04, T6 = 0x08 }

/// <summary>
/// One T.38 fax endpoint (spandsp t38_terminal + T.30). Not thread-safe: call every member from one
/// thread, or serialise externally. Drive it by calling <see cref="Tick"/> regularly (e.g. every 20 ms with 160 samples)
/// and feeding received IFP packets to <see cref="ReceivePacket"/>.
/// </summary>
public sealed unsafe class T38Terminal : IDisposable
{
    /// <summary>spandsp timing runs on 8 kHz samples.</summary>
    public const int SamplesPerSecond = 8000;

    private nint _state;
    private nint _t30;
    private GCHandle _self;
    private readonly bool _isSender;

    /// <param name="callingParty">True for the side that places the call.</param>
    /// <param name="localIdent">Local fax identity (TSI/CSI), up to 20 characters.</param>
    public T38Terminal(bool callingParty, string? localIdent = null)
    {
        _self = GCHandle.Alloc(this);
        _state = Native.t38_terminal_init(0, callingParty, &OnTxPacket, GCHandle.ToIntPtr(_self));
        if (_state == 0) { _self.Free(); throw new InvalidOperationException("t38_terminal_init failed"); }
        _t30 = Native.t38_terminal_get_t30_state(_state);
        Native.t30_set_phase_e_handler(_t30, &OnPhaseE, GCHandle.ToIntPtr(_self));
        if (localIdent is not null) Native.t30_set_tx_ident(_t30, localIdent);
        _isSender = callingParty;
    }

    /// <summary>Handler for outgoing IFP packets; set before the session starts.</summary>
    public T38PacketHandler? PacketToSend { get; set; }

    /// <summary>Raised once when the session ends (success or failure).</summary>
    public event Action<T38Terminal, FaxCompletion>? Completed;

    public FaxCompletion? Result { get; private set; }
    public bool IsComplete => Result is not null;

    /// <summary>Queue a TIFF-F document to send. Pages are 1-based in the UI sense; -1 means first/last.</summary>
    public void SetTransmitDocument(string tiffPath, int startPage = -1, int stopPage = -1)
        => Native.t30_set_tx_file(Live, tiffPath, startPage, stopPage);

    /// <summary>File that received pages are written to (TIFF, T.4/T.6 compressed).</summary>
    public void SetReceiveDocument(string tiffPath, int stopPage = -1)
        => Native.t30_set_rx_file(Live, tiffPath, stopPage);

    public void SetEcm(bool enabled) => Native.t30_set_ecm_capability(Live, enabled);

    public void SetSupportedCompressions(FaxCompression c) => Native.t30_set_supported_compressions(Live, (int)c);

    /// <summary>T38_TERMINAL_OPTION_* bits (0x01 no pacing, 0x02 regular indicators, ...).</summary>
    public void SetConfig(int t38TerminalOptions) => Native.t38_terminal_set_config(StateOrThrow, t38TerminalOptions);

    /// <summary>spandsp log level for T.30 and T.38 core (e.g. 0x0800|5 = show protocol + flow). Logs go to stderr.</summary>
    public void SetLogLevel(int level)
    {
        Native.span_log_set_level(Native.t30_get_logging_state(Live), level);
        Native.span_log_set_level(Native.t38_core_get_logging_state(Native.t38_terminal_get_t38_core_state(StateOrThrow)), level);
    }

    /// <summary>Feed one received IFP packet (already stripped of UDPTL/RTP framing).</summary>
    public int ReceivePacket(ReadOnlySpan<byte> ifpPacket, ushort sequenceNumber)
    {
        fixed (byte* p = ifpPacket)
            return Native.t38_core_rx_ifp_packet(Native.t38_terminal_get_t38_core_state(StateOrThrow), p, ifpPacket.Length, sequenceNumber);
    }

    /// <summary>Advance spandsp's clock by <paramref name="samples"/> (8 kHz). Returns true once the session has ended.</summary>
    public bool Tick(int samples = 160) => Native.t38_terminal_send_timeout(StateOrThrow, samples) != 0 || IsComplete;

    public void Dispose()
    {
        if (_state != 0) { Native.t38_terminal_free(_state); _state = 0; _t30 = 0; }
        if (_self.IsAllocated) _self.Free();
        GC.SuppressFinalize(this);
    }

    ~T38Terminal() { if (_state != 0) Native.t38_terminal_free(_state); }

    private nint StateOrThrow => _state != 0 ? _state : throw new ObjectDisposedException(nameof(T38Terminal));
    private nint Live => _t30 != 0 ? _t30 : throw new ObjectDisposedException(nameof(T38Terminal));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnTxPacket(nint core, nint user, byte* buf, int len, int count)
    {
        try
        {
            var self = (T38Terminal)GCHandle.FromIntPtr(user).Target!;
            self.PacketToSend?.Invoke(new ReadOnlySpan<byte>(buf, len), count);
            return 0;
        }
        catch { return -1; } // never let exceptions cross into native code
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPhaseE(nint user, int completionCode)
    {
        try
        {
            var self = (T38Terminal)GCHandle.FromIntPtr(user).Target!;
            T30Stats st;
            Native.t30_get_transfer_statistics(self._t30, &st);
            var text = Marshal.PtrToStringUTF8(Native.t30_completion_code_to_str(completionCode)) ?? completionCode.ToString();
            self.Result = new FaxCompletion(completionCode, text, self._isSender ? st.PagesTx : st.PagesRx,
                st.PagesInFile, st.BitRate, st.ErrorCorrectingMode != 0);
            self.Completed?.Invoke(self, self.Result);
        }
        catch { }
    }
}
