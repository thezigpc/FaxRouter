using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SpanDsp.Interop;

/// <summary>Called for each outgoing T.38 IFP packet. <paramref name="repeatCount"/> is spandsp's
/// suggested redundancy (send the same packet that many times, or rely on UDPTL redundancy).</summary>
public delegate void T38PacketHandler(ReadOnlySpan<byte> ifpPacket, int repeatCount);

/// <summary>
/// One T.38 fax endpoint (spandsp t38_terminal + T.30). Not thread-safe: call every member from one
/// thread. Drive it by calling <see cref="Tick"/> regularly (e.g. every 20 ms with 160 samples)
/// and feeding received IFP packets to <see cref="ReceivePacket"/>.
/// </summary>
public sealed unsafe class T38Terminal : FaxSession
{
    /// <param name="callingParty">True for the side that places the call.</param>
    /// <param name="localIdent">Local fax identity (TSI/CSI), up to 20 characters.</param>
    public T38Terminal(bool callingParty, string? localIdent = null) : base(callingParty)
    {
        var s = Native.t38_terminal_init(0, callingParty, &OnTxPacket, GCHandle.ToIntPtr(_self));
        if (s == 0) { _self.Free(); throw new InvalidOperationException("t38_terminal_init failed"); }
        Attach(s, Native.t38_terminal_get_t30_state(s), localIdent);
    }

    /// <summary>Handler for outgoing IFP packets; set before the session starts.</summary>
    public T38PacketHandler? PacketToSend { get; set; }

    /// <summary>T38_TERMINAL_OPTION_* bits (0x01 no pacing, 0x02 regular indicators, ...).</summary>
    public void SetConfig(int t38TerminalOptions) => Native.t38_terminal_set_config(State, t38TerminalOptions);

    /// <summary>T.38 version negotiated in SDP (T38FaxVersion).</summary>
    public void SetT38Version(int version) => Native.t38_set_t38_version(Core, version);

    /// <summary>True for transferredTCF (normal over UDP), false for localTCF.</summary>
    public void SetTransferredTcf(bool transferred) => Native.t38_set_data_rate_management_method(Core, transferred ? 2 : 1);

    /// <summary>Largest IFP packet spandsp may produce (from the peer's T38FaxMaxDatagram, minus UDPTL overhead).</summary>
    public void SetMaxDatagramSize(int bytes) => Native.t38_set_max_datagram_size(Core, bytes);

    /// <summary>Highest image data rate in bps (from T38MaxBitRate).</summary>
    public void SetFastestImageDataRate(int bps) => Native.t38_set_fastest_image_data_rate(Core, bps);

    public override void SetLogLevel(int level)
    {
        base.SetLogLevel(level);
        Native.span_log_set_level(Native.t38_terminal_get_logging_state(State), level);
        // The T.38 core logs every packet at "flow": only switch it on above that (debug levels),
        // or a one-page fax produces thousands of lines.
        if ((level & 0x0F) > SpanLog.Flow)
            Native.span_log_set_level(Native.t38_core_get_logging_state(Core), level);
    }

    /// <summary>Feed one received IFP packet (already stripped of UDPTL framing).</summary>
    public int ReceivePacket(ReadOnlySpan<byte> ifpPacket, ushort sequenceNumber)
    {
        fixed (byte* p = ifpPacket)
            return Native.t38_core_rx_ifp_packet(Core, p, ifpPacket.Length, sequenceNumber);
    }

    /// <summary>Advance spandsp's clock by <paramref name="samples"/> (8 kHz). Returns true once the session has ended.</summary>
    public bool Tick(int samples = 160) => Native.t38_terminal_send_timeout(State, samples) != 0 || IsComplete;

    private nint Core => Native.t38_terminal_get_t38_core_state(State);

    private protected override void Free(nint state) => Native.t38_terminal_free(state);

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
}
