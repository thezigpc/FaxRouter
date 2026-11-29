using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SpanDsp.Interop;

/// <summary>Result of a finished fax session (spandsp T.30 phase E).</summary>
public sealed record FaxCompletion(int ResultCode, string ResultText, int PagesTransferred,
    int PagesInFile, int BitRate, bool Ecm, string? RemoteIdent)
{
    public bool Success => ResultCode == 0;

    /// <summary>T.30 failure that may succeed on a later attempt (line/training/page problems), as opposed to
    /// a document or capability problem that will fail again.</summary>
    public bool Retryable => !Success && ResultCode is not (>= 8 and <= 12) and not (>= 41 and <= 47);
}

/// <summary>Supported T.4 compressions (subset of spandsp T4_COMPRESSION_*).</summary>
[Flags]
public enum FaxCompression { T4_1D = 0x02, T4_2D = 0x04, T6 = 0x08 }

/// <summary>
/// Common T.30 configuration for a spandsp fax endpoint, shared by <see cref="T38Terminal"/> (T.38 IFP packets)
/// and <see cref="AudioFaxTerminal"/> (8 kHz linear audio, e.g. G.711 RTP). Not thread-safe: use from one thread.
/// </summary>
public abstract unsafe class FaxSession : IDisposable
{
    /// <summary>spandsp timing runs on 8 kHz samples.</summary>
    public const int SamplesPerSecond = 8000;

    private protected nint _state;
    private protected nint _t30;
    private protected GCHandle _self;
    private readonly bool _callingParty;

    private protected FaxSession(bool callingParty)
    {
        _callingParty = callingParty;
        _self = GCHandle.Alloc(this);
    }

    /// <summary>Call from the derived constructor once the native state exists.</summary>
    private protected void Attach(nint state, nint t30, string? localIdent)
    {
        _state = state;
        _t30 = t30;
        Native.t30_set_phase_e_handler(_t30, &OnPhaseE, GCHandle.ToIntPtr(_self));
        if (localIdent is not null) Native.t30_set_tx_ident(_t30, localIdent);
    }

    /// <summary>Raised once when the T.30 session ends (success or failure), on the thread driving the session.</summary>
    public event Action<FaxSession, FaxCompletion>? Completed;

    public FaxCompletion? Result { get; private set; }
    public bool IsComplete => Result is not null;
    public bool CallingParty => _callingParty;

    /// <summary>TIFF-F document to send. Pages: -1 means first/last.</summary>
    public void SetTransmitDocument(string tiffPath, int startPage = -1, int stopPage = -1)
        => Native.t30_set_tx_file(T30, tiffPath, startPage, stopPage);

    /// <summary>File that received pages are written to (TIFF, T.4/T.6 compressed).</summary>
    public void SetReceiveDocument(string tiffPath, int stopPage = -1)
        => Native.t30_set_rx_file(T30, tiffPath, stopPage);

    public void SetEcm(bool enabled) => Native.t30_set_ecm_capability(T30, enabled);

    public void SetSupportedCompressions(FaxCompression c) => Native.t30_set_supported_compressions(T30, (int)c);

    /// <summary>spandsp log level for T.30 (e.g. 0x0800|5 = show protocol + flow). Logs go to stderr.</summary>
    public virtual void SetLogLevel(int level) => Native.span_log_set_level(Native.t30_get_logging_state(T30), level);

    /// <summary>Snapshot of the current transfer statistics (pages so far, rate, ...).</summary>
    public (int PagesTx, int PagesRx, int BitRate, bool Ecm) GetStatistics()
    {
        T30Stats st;
        Native.t30_get_transfer_statistics(T30, &st);
        return (st.PagesTx, st.PagesRx, st.BitRate, st.ErrorCorrectingMode != 0);
    }

    public string? RemoteIdent => Marshal.PtrToStringUTF8(Native.t30_get_rx_ident(T30)) is { Length: > 0 } s ? s.Trim() : null;

    public void Dispose()
    {
        if (_state != 0) { Free(_state); _state = 0; _t30 = 0; }
        if (_self.IsAllocated) _self.Free();
        GC.SuppressFinalize(this);
    }

    ~FaxSession() { if (_state != 0) Free(_state); }

    private protected abstract void Free(nint state);
    private protected nint State => _state != 0 ? _state : throw new ObjectDisposedException(GetType().Name);
    private protected nint T30 => _t30 != 0 ? _t30 : throw new ObjectDisposedException(GetType().Name);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPhaseE(nint user, int completionCode)
    {
        try
        {
            var self = (FaxSession)GCHandle.FromIntPtr(user).Target!;
            T30Stats st;
            Native.t30_get_transfer_statistics(self._t30, &st);
            var text = Marshal.PtrToStringUTF8(Native.t30_completion_code_to_str(completionCode)) ?? completionCode.ToString();
            self.Result = new FaxCompletion(completionCode, text, self._callingParty ? st.PagesTx : st.PagesRx,
                st.PagesInFile, st.BitRate, st.ErrorCorrectingMode != 0, self.RemoteIdent);
            self.Completed?.Invoke(self, self.Result);
        }
        catch { }
    }
}

/// <summary>
/// Audio fax endpoint (spandsp fax_state_t): consumes and produces 8 kHz 16-bit linear audio, including CNG/CED
/// tones and V.21/V.27ter/V.29/V.17 modems. Feed it with decoded G.711 and send what <see cref="Transmit"/> returns.
/// </summary>
public sealed unsafe class AudioFaxTerminal : FaxSession
{
    public AudioFaxTerminal(bool callingParty, string? localIdent = null) : base(callingParty)
    {
        var s = Native.fax_init(0, callingParty);
        if (s == 0) { _self.Free(); throw new InvalidOperationException("fax_init failed"); }
        Native.fax_set_transmit_on_idle(s, 1); // always produce a full buffer (silence when idle)
        Attach(s, Native.fax_get_t30_state(s), localIdent);
    }

    /// <summary>Process received audio. Returns true once the session has ended.</summary>
    public bool Receive(ReadOnlySpan<short> samples)
    {
        fixed (short* p = samples) Native.fax_rx(State, p, samples.Length);
        return IsComplete;
    }

    /// <summary>Tell spandsp that <paramref name="samples"/> of audio were lost (keeps its clock running).</summary>
    public void ReceiveFillIn(int samples) => Native.fax_rx_fillin(State, samples);

    /// <summary>Generate the next block of audio to send; returns the number of samples written.</summary>
    public int Transmit(Span<short> buffer)
    {
        fixed (short* p = buffer) return Native.fax_tx(State, p, buffer.Length);
    }

    private protected override void Free(nint state) => Native.fax_free(state);
}
