using System.Runtime.InteropServices;

namespace SpanDsp.Interop;

/// <summary>Raw P/Invoke declarations for libspandsp.dll (x64, cdecl). Signatures mirror spandsp 3.1.1 headers.</summary>
internal static unsafe partial class Native
{
    private const string Lib = "libspandsp";

    // t38_terminal.h
    [LibraryImport(Lib)] internal static partial nint t38_terminal_init(nint s, [MarshalAs(UnmanagedType.U1)] bool callingParty,
        delegate* unmanaged[Cdecl]<nint, nint, byte*, int, int, int> txPacketHandler, nint txPacketUserData);
    [LibraryImport(Lib)] internal static partial int t38_terminal_free(nint s);
    [LibraryImport(Lib)] internal static partial int t38_terminal_send_timeout(nint s, int samples);
    [LibraryImport(Lib)] internal static partial void t38_terminal_set_config(nint s, int config);
    [LibraryImport(Lib)] internal static partial nint t38_terminal_get_t30_state(nint s);
    [LibraryImport(Lib)] internal static partial nint t38_terminal_get_t38_core_state(nint s);
    [LibraryImport(Lib)] internal static partial nint t38_terminal_get_logging_state(nint s);

    // t38_core.h
    [LibraryImport(Lib)] internal static partial int t38_core_rx_ifp_packet(nint s, byte* buf, int len, ushort seqNo);
    [LibraryImport(Lib)] internal static partial nint t38_core_get_logging_state(nint s);

    // t30_api.h / t30.h / t30_logging.h
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial void t30_set_tx_file(nint s, string file, int startPage, int stopPage);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial void t30_set_rx_file(nint s, string file, int stopPage);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial int t30_set_tx_ident(nint s, string id);
    [LibraryImport(Lib)] internal static partial int t30_set_ecm_capability(nint s, [MarshalAs(UnmanagedType.U1)] bool enabled);
    [LibraryImport(Lib)] internal static partial int t30_set_supported_compressions(nint s, int compressions);
    [LibraryImport(Lib)] internal static partial void t30_set_phase_e_handler(nint s, delegate* unmanaged[Cdecl]<nint, int, void> handler, nint userData);
    [LibraryImport(Lib)] internal static partial void t30_get_transfer_statistics(nint s, T30Stats* stats);
    [LibraryImport(Lib)] internal static partial nint t30_completion_code_to_str(int result);
    [LibraryImport(Lib)] internal static partial nint t30_get_logging_state(nint s);

    [LibraryImport(Lib)] internal static partial nint t30_get_rx_ident(nint s);
    [LibraryImport(Lib)] internal static partial void t38_set_t38_version(nint s, int version);
    [LibraryImport(Lib)] internal static partial void t38_set_data_rate_management_method(nint s, int method);
    [LibraryImport(Lib)] internal static partial void t38_set_max_datagram_size(nint s, int size);
    [LibraryImport(Lib)] internal static partial void t38_set_fastest_image_data_rate(nint s, int rate);

    // fax.h (audio fax)
    [LibraryImport(Lib)] internal static partial nint fax_init(nint s, [MarshalAs(UnmanagedType.U1)] bool callingParty);
    [LibraryImport(Lib)] internal static partial int fax_free(nint s);
    [LibraryImport(Lib)] internal static partial int fax_rx(nint s, short* amp, int len);
    [LibraryImport(Lib)] internal static partial int fax_rx_fillin(nint s, int len);
    [LibraryImport(Lib)] internal static partial int fax_tx(nint s, short* amp, int maxLen);
    [LibraryImport(Lib)] internal static partial void fax_set_transmit_on_idle(nint s, int transmitOnIdle);
    [LibraryImport(Lib)] internal static partial nint fax_get_t30_state(nint s);

    // logging.h
    [LibraryImport(Lib)] internal static partial int span_log_set_level(nint s, int level);

    // t30.h: bare T.30 engine whose modems are supplied by the caller (e.g. a Class 1 modem)
    [LibraryImport(Lib)] internal static partial nint t30_init(nint s, [MarshalAs(UnmanagedType.U1)] bool callingParty,
        delegate* unmanaged[Cdecl]<nint, int, int, int, int, void> setRxType, nint setRxTypeUserData,
        delegate* unmanaged[Cdecl]<nint, int, int, int, int, void> setTxType, nint setTxTypeUserData,
        delegate* unmanaged[Cdecl]<nint, byte*, int, void> sendHdlc, nint sendHdlcUserData);
    [LibraryImport(Lib)] internal static partial int t30_free(nint s);
    [LibraryImport(Lib)] internal static partial void t30_terminate(nint s);
    [LibraryImport(Lib)] internal static partial int t30_call_active(nint s);
    [LibraryImport(Lib)] internal static partial void t30_front_end_status(nint s, int status);
    [LibraryImport(Lib)] internal static partial int t30_non_ecm_get(nint s, byte* buf, int maxLen);
    [LibraryImport(Lib)] internal static partial void t30_non_ecm_put(nint s, byte* buf, int len);
    [LibraryImport(Lib)] internal static partial void t30_non_ecm_put_bit(nint s, int bit);
    [LibraryImport(Lib)] internal static partial void t30_hdlc_accept(nint s, byte* msg, int len, int ok);
    [LibraryImport(Lib)] internal static partial void t30_timer_update(nint s, int samples);
    [LibraryImport(Lib)] internal static partial int t30_set_supported_modems(nint s, int supportedModems);

    // t31.h / at_interpreter.h: spandsp's soft modem (AT command interpreter + audio fax modems)
    [LibraryImport(Lib)] internal static partial nint t31_init(nint s,
        delegate* unmanaged[Cdecl]<nint, byte*, nuint, int> atTx, nint atTxUserData,
        delegate* unmanaged[Cdecl]<nint, nint, int, nint, int> modemControl, nint modemControlUserData,
        nint txT38Packet, nint txT38PacketUserData);
    [LibraryImport(Lib)] internal static partial int t31_free(nint s);
    [LibraryImport(Lib)] internal static partial int t31_at_rx(nint s, byte* t, int len);
    [LibraryImport(Lib)] internal static partial int t31_at_rx_free_space(nint s);
    [LibraryImport(Lib)] internal static partial int t31_rx(nint s, short* amp, int len);
    [LibraryImport(Lib)] internal static partial int t31_rx_fillin(nint s, int len);
    [LibraryImport(Lib)] internal static partial int t31_tx(nint s, short* amp, int maxLen);
    [LibraryImport(Lib)] internal static partial void t31_call_event(nint s, int evt);
    [LibraryImport(Lib)] internal static partial void t31_set_transmit_on_idle(nint s, [MarshalAs(UnmanagedType.U1)] bool transmitOnIdle);
    [LibraryImport(Lib)] internal static partial nint t31_get_at_state(nint s);
    [LibraryImport(Lib)] internal static partial nint t31_get_logging_state(nint s);
    [LibraryImport(Lib)] internal static partial void at_reset_call_info(nint s);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] internal static partial void at_set_call_info(nint s, string id, string? value);
}

/// <summary>Mirror of t30_stats_t (23 ints), with spare room in case a later spandsp appends fields.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct T30Stats
{
    public int BitRate, ErrorCorrectingMode, PagesTx, PagesRx, PagesInFile, ImageType, ImageXResolution,
        ImageYResolution, ImageWidth, ImageLength, Type, XResolution, YResolution, Width, Length, ImageSize,
        Compression, BadRows, LongestBadRowRun, EcmRetries, CurrentStatus, RtpEvents, RtnEvents;
    private fixed int _spare[32];
}
