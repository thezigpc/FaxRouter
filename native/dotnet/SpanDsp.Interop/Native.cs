using System.Runtime.InteropServices;

namespace SpanDsp.Interop;

/// <summary>Raw P/Invoke declarations for libspandsp.dll (x64, cdecl). Signatures mirror spandsp 3.1.1 headers.</summary>
internal static unsafe partial class Native
{
    private const string Lib = "libspandsp";

    // logging.h — process-wide handler used by every logging state that has none of its own
    [LibraryImport(Lib)] internal static partial void span_set_message_handler(delegate* unmanaged[Cdecl]<nint, int, byte*, void> func, nint userData);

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
