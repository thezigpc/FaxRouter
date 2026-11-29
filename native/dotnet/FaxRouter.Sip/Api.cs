using System.Net;

namespace FaxRouter.Sip;

/// <summary>A statically configured SIP peer (e.g. an analog fax gateway). Requests are accepted only from
/// addresses inside <see cref="Address"/>/<see cref="PrefixLength"/>; outbound calls go to Address:Port.</summary>
public sealed record FaxPeer(string Name, IPAddress Address, int Port = 5060, int PrefixLength = -1)
{
    /// <summary>Optional host name for the Request-URI/To of outbound calls (default: the address).</summary>
    public string? Host { get; init; }

    internal bool Matches(IPAddress source)
    {
        var a = Address.MapToIPv6().GetAddressBytes();
        var b = source.MapToIPv6().GetAddressBytes();
        int bits = PrefixLength < 0 ? 128 : Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? PrefixLength + 96 : PrefixLength;
        for (int i = 0; i < 16 && bits > 0; i++, bits -= 8)
        {
            int mask = bits >= 8 ? 0xFF : (0xFF << (8 - bits)) & 0xFF;
            if ((a[i] & mask) != (b[i] & mask)) return false;
        }
        return true;
    }
}

public sealed class FaxEndpointOptions
{
    /// <summary>Local SIP address and port (UDP).</summary>
    public IPEndPoint Listen { get; set; } = new(IPAddress.Any, 5060);

    /// <summary>Address written into Via/Contact/SDP. Required when <see cref="Listen"/> is a wildcard address.</summary>
    public IPAddress? AdvertisedAddress { get; set; }

    /// <summary>Inclusive UDP port range for per-call media (RTP and UDPTL share one port per call).</summary>
    public int MediaPortMin { get; set; } = 40000;
    public int MediaPortMax { get; set; } = 40999;

    public List<FaxPeer> Peers { get; set; } = [];

    /// <summary>Directory for received TIFF files.</summary>
    public string ReceiveDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "FaxRouter", "rx");

    /// <summary>Accept and offer T.38. When false, calls stay G.711 audio fax and T.38 offers are declined.</summary>
    public bool EnableT38 { get; set; } = true;

    /// <summary>Offer T.38 directly in outbound INVITEs instead of starting with G.711.</summary>
    public bool OfferT38Initially { get; set; }

    /// <summary>If an audio call has not been switched to T.38 by the peer after this long, send our own re-INVITE.
    /// Null disables our own re-INVITE (we still accept the peer's).</summary>
    public TimeSpan? T38ReinviteAfter { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>Delay between 180 Ringing and 200 OK for inbound calls.</summary>
    public TimeSpan AnswerDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Give up on an unanswered outbound call (CANCEL) after this long.</summary>
    public TimeSpan RingTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Hard limit for a call once answered.</summary>
    public TimeSpan MaxCallDuration { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Audio codecs in preference order (0 = PCMU, 8 = PCMA).</summary>
    public int[] AudioPayloadTypes { get; set; } = [0, 8];

    /// <summary>Our T.38 parameters (offer, and limits in answers).</summary>
    public int T38MaxBitRate { get; set; } = 14400;
    public int T38MaxDatagram { get; set; } = 400;
    public int T38MaxBuffer { get; set; } = 400;

    /// <summary>Previous IFP packets carried in each UDPTL packet.</summary>
    public int UdptlRedundancy { get; set; } = 3;

    public bool Ecm { get; set; } = true;

    /// <summary>Default local fax ident (TSI/CSI), max 20 characters.</summary>
    public string LocalIdent { get; set; } = "FaxRouter";

    /// <summary>SIP timers (RFC 3261): T1 default 500 ms, T2 default 4 s.</summary>
    public TimeSpan T1 { get; set; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan T2 { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>Diagnostic log sink (one line per event). Null = silent.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>Test hook: probability (0..1) of dropping each outgoing UDPTL packet.</summary>
    public double UdptlTxLossRate { get; set; }

    /// <summary>spandsp log level for each call (0 = off).</summary>
    public int SpanDspLogLevel { get; set; }
}

/// <summary>Who called and how the call reached us. The routing key is <see cref="DialedUser"/>.</summary>
public sealed record InboundCallInfo(
    string CallId,
    string DialedUser,
    string? ToUser,
    string From,
    string? CallerNumber,
    string? CallerName,
    string? OriginalTarget,
    IPEndPoint Source,
    string PeerName);

public sealed record ReceiveResult(
    bool Success,
    bool Partial,
    int Pages,
    int ResultCode,
    string ResultText,
    string? RemoteIdent,
    TimeSpan Duration,
    int BitRate,
    bool Ecm,
    bool UsedT38,
    string TiffPath);

public sealed record SendResult(
    bool Success,
    bool Retryable,
    int? SipStatus,
    string Reason,
    int Pages,
    int? T30ResultCode,
    string? RemoteIdent,
    TimeSpan Duration,
    bool UsedT38)
{
    /// <summary>Classify a final SIP failure: busy / no answer / temporarily unavailable are retryable.</summary>
    internal static bool IsRetryableSip(int status) => status is 408 or 480 or 486 or 487 or 503 or 600 or 0;
}
