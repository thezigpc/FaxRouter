using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SpanDsp.Interop;

/// <summary>Modem types T.30 asks its front end for (spandsp T30_MODEM_*).</summary>
public enum T30Modem { None = 0, Pause, Ced, Cng, V21, V27ter, V29, V17, V34Hdx, Done }

/// <summary>Modems T.30 may negotiate (spandsp T30_SUPPORT_*).</summary>
[Flags]
public enum T30Modems { V27ter = 0x01, V29 = 0x02, V17 = 0x04 }

/// <summary>Front-end signal status values (spandsp SIG_STATUS_*).</summary>
public enum SignalStatus
{
    CarrierDown = -1, CarrierUp = -2, TrainingInProgress = -3, TrainingSucceeded = -4, TrainingFailed = -5,
    FramingOk = -6, EndOfData = -7, Abort = -8,
}

/// <summary>
/// The modem side of a bare T.30 engine. T.30 calls these from inside <see cref="T30Engine"/> methods (on the
/// thread driving the engine); implementations should only record what was asked and act on it afterwards.
/// </summary>
public interface IT30FrontEnd
{
    /// <summary>Which receiver T.30 wants running. <paramref name="hdlc"/> is true for HDLC framing (V.21 control
    /// frames, ECM image frames), false for the non-ECM image/TCF bit stream.</summary>
    void SetRxType(T30Modem type, int bitRate, bool shortTrain, bool hdlc);

    /// <summary>Which transmitter T.30 wants. For <see cref="T30Modem.Pause"/>, <paramref name="shortTrainOrMs"/> is
    /// the pause in milliseconds; otherwise non-zero means short training.</summary>
    void SetTxType(T30Modem type, int bitRate, int shortTrainOrMs, bool hdlc);

    /// <summary>Queue one HDLC frame (address, control, FCF, info; no FCS).</summary>
    void SendHdlc(ReadOnlySpan<byte> frame);

    /// <summary>No more frames in this transmission: stop the carrier once queued frames are out.</summary>
    void EndHdlc();

    /// <summary>Discard queued frames that have not been sent.</summary>
    void FlushHdlc();
}

/// <summary>
/// A spandsp T.30 engine without a built-in modem: the caller supplies the modem through <see cref="IT30FrontEnd"/>
/// and reports back with <see cref="SendStepComplete"/>, <see cref="HdlcAccept"/>, <see cref="NonEcmPut"/> and the
/// status methods. Used for Class 1 fax modems. Not thread-safe: drive it from one thread.
/// </summary>
public sealed unsafe class T30Engine : FaxSession
{
    private readonly IT30FrontEnd _frontEnd;

    public T30Engine(bool callingParty, IT30FrontEnd frontEnd, string? localIdent = null) : base(callingParty)
    {
        _frontEnd = frontEnd;
        var user = GCHandle.ToIntPtr(_self);
        // t30_init already starts phase A, so the front end sees its first SetRxType/SetTxType from here.
        var s = Native.t30_init(0, callingParty, &OnSetRxType, user, &OnSetTxType, user, &OnSendHdlc, user);
        if (s == 0) { _self.Free(); throw new InvalidOperationException("t30_init failed"); }
        Attach(s, s, localIdent);
    }

    /// <summary>Modems T.30 may offer or accept (default V.27ter, V.29 and V.17).</summary>
    public void SetSupportedModems(T30Modems modems) => Native.t30_set_supported_modems(T30, (int)modems);

    /// <summary>The current transmit step (frame, end of frames, image data, pause or CED) has finished.</summary>
    public void SendStepComplete() => Native.t30_front_end_status(T30, 0);

    /// <summary>A receive ended without a carrier-down indication (e.g. the modem link failed).</summary>
    public void ReceiveComplete() => Native.t30_front_end_status(T30, 1);

    /// <summary>Next block of non-ECM image or TCF data to transmit. Returns fewer than requested at the end.</summary>
    public int NonEcmGet(Span<byte> buffer)
    {
        fixed (byte* p = buffer) return Native.t30_non_ecm_get(T30, p, buffer.Length);
    }

    public void NonEcmPut(ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data) Native.t30_non_ecm_put(T30, p, data.Length);
    }

    public void NonEcmStatus(SignalStatus status) => Native.t30_non_ecm_put_bit(T30, (int)status);

    /// <summary>A received HDLC frame without its FCS; <paramref name="crcOk"/> is the modem's FCS check.</summary>
    public void HdlcAccept(ReadOnlySpan<byte> frame, bool crcOk)
    {
        fixed (byte* p = frame) Native.t30_hdlc_accept(T30, p, frame.Length, crcOk ? 1 : 0);
    }

    public void HdlcStatus(SignalStatus status) => Native.t30_hdlc_accept(T30, null, (int)status, 1);

    /// <summary>Advance T.30's timers by <paramref name="samples"/> at 8 kHz.</summary>
    public void TimerUpdate(int samples) => Native.t30_timer_update(T30, samples);

    /// <summary>Abort the session; T.30 reports completion through <see cref="FaxSession.Completed"/>.</summary>
    public void Terminate() => Native.t30_terminate(T30);

    public bool CallActive => Native.t30_call_active(T30) != 0;

    private protected override void Free(nint state) => Native.t30_free(state);

    private static IT30FrontEnd? FrontEnd(nint user) => (GCHandle.FromIntPtr(user).Target as T30Engine)?._frontEnd;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSetRxType(nint user, int type, int bitRate, int shortTrain, int hdlc)
    {
        try { FrontEnd(user)?.SetRxType((T30Modem)type, bitRate, shortTrain != 0, hdlc != 0); } catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSetTxType(nint user, int type, int bitRate, int shortTrain, int hdlc)
    {
        try { FrontEnd(user)?.SetTxType((T30Modem)type, bitRate, shortTrain, hdlc != 0); } catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSendHdlc(nint user, byte* msg, int len)
    {
        try
        {
            var fe = FrontEnd(user);
            if (fe is null) return;
            if (len > 0) fe.SendHdlc(new ReadOnlySpan<byte>(msg, len));
            else if (len == 0) fe.EndHdlc();
            else fe.FlushHdlc();
        }
        catch { }
    }
}

/// <summary>Call events for <see cref="T31SoftModem.CallEvent"/> (spandsp AT_CALL_EVENT_*).</summary>
public enum AtCallEvent { Alerting = 1, Connected, Answered, Busy, NoDialtone, NoAnswer, Hangup }

/// <summary>Modem control requests from the AT interpreter (spandsp AT_MODEM_CONTROL_*).</summary>
public enum AtModemControl { Call, Answer, Hangup, OffHook, OnHook, Dtr, Rts, Cts, Car, Rng, Dsr, SetId, Restart, DteTimeout }

/// <summary>
/// spandsp's T.31 soft modem: an AT command interpreter (Class 1) driving audio fax modems. On one side it takes
/// DTE bytes (<see cref="AtRx"/>) and produces DTE output (<see cref="AtTx"/>); on the other it consumes and
/// produces 8 kHz audio. Useful as a stand-in for a hardware modem in tests. Not thread-safe.
/// </summary>
public sealed unsafe class T31SoftModem : IDisposable
{
    private nint _s;
    private GCHandle _self;

    public T31SoftModem()
    {
        _self = GCHandle.Alloc(this);
        var user = GCHandle.ToIntPtr(_self);
        _s = Native.t31_init(0, &OnAtTx, user, &OnModemControl, user, 0, 0);
        if (_s == 0) { _self.Free(); throw new InvalidOperationException("t31_init failed"); }
        Native.t31_set_transmit_on_idle(_s, true);
    }

    /// <summary>Bytes the modem sends to the DTE (responses, received data).</summary>
    public Action<ReadOnlySpan<byte>>? AtTx { get; set; }

    /// <summary>Modem control requests (dial, answer, hang up, CTS flow control, ...). The <c>nint</c> argument is
    /// the dial string (UTF-8 char*) for <see cref="AtModemControl.Call"/>, or an integer for CTS/RNG etc.</summary>
    public Func<AtModemControl, nint, int>? ModemControl { get; set; }

    /// <summary>Feed DTE bytes. Returns the number consumed.</summary>
    public int AtRx(ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data) return Native.t31_at_rx(S, p, data.Length);
    }

    public int AtRxFreeSpace => Native.t31_at_rx_free_space(S);

    public void Rx(ReadOnlySpan<short> samples)
    {
        fixed (short* p = samples) Native.t31_rx(S, p, samples.Length);
    }

    public int Tx(Span<short> buffer)
    {
        fixed (short* p = buffer) return Native.t31_tx(S, p, buffer.Length);
    }

    public void CallEvent(AtCallEvent e) => Native.t31_call_event(S, (int)e);

    /// <summary>Caller ID shown with RING when the DTE has enabled it (+VCID=1).</summary>
    public void SetCallerId(params (string Id, string Value)[] items)
    {
        var at = Native.t31_get_at_state(S);
        Native.at_reset_call_info(at);
        foreach (var (id, value) in items) Native.at_set_call_info(at, id, value);
    }

    public void SetLogLevel(int level) => Native.span_log_set_level(Native.t31_get_logging_state(S), level);

    public void Dispose()
    {
        if (_s != 0) { Native.t31_free(_s); _s = 0; }
        if (_self.IsAllocated) _self.Free();
    }

    private nint S => _s != 0 ? _s : throw new ObjectDisposedException(nameof(T31SoftModem));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnAtTx(nint user, byte* buf, nuint len)
    {
        try { (GCHandle.FromIntPtr(user).Target as T31SoftModem)?.AtTx?.Invoke(new ReadOnlySpan<byte>(buf, (int)len)); return 0; }
        catch { return -1; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnModemControl(nint t31, nint user, int op, nint num)
    {
        try { return (GCHandle.FromIntPtr(user).Target as T31SoftModem)?.ModemControl?.Invoke((AtModemControl)op, num) ?? 0; }
        catch { return -1; }
    }
}
