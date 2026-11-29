using System.Net;
using System.Text;

namespace FaxRouter.Sip;

internal sealed class SdpMedia
{
    public string Type = "audio";          // audio | image
    public int Port;
    public string Proto = "RTP/AVP";       // RTP/AVP | udptl
    public List<string> Formats = [];      // "0","8" | "t38"
    public string? Connection;             // media-level c= address
    public List<(string Name, string? Value)> Attributes = [];

    public string? Attr(string name) => Attributes.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    public bool HasAttr(string name) => Attributes.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    public bool IsT38 => Type.Equals("image", StringComparison.OrdinalIgnoreCase) && Formats.Any(f => f.Equals("t38", StringComparison.OrdinalIgnoreCase));
    public bool IsAudio => Type.Equals("audio", StringComparison.OrdinalIgnoreCase);
}

internal sealed class Sdp
{
    public string? Connection;
    public List<SdpMedia> Media = [];
    public long SessionId = Random.Shared.NextInt64(1, long.MaxValue / 2);
    public long Version = 1;

    public static Sdp? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sdp = new Sdp();
        SdpMedia? m = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length < 2 || line[1] != '=') continue;
            var v = line[2..];
            switch (line[0])
            {
                case 'c':
                    var addr = v.Split(' ').LastOrDefault()?.Split('/')[0];
                    if (m is null) sdp.Connection = addr; else m.Connection = addr;
                    break;
                case 'm':
                    var p = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length < 3) { m = null; continue; }
                    m = new SdpMedia { Type = p[0], Port = int.TryParse(p[1].Split('/')[0], out var port) ? port : 0, Proto = p[2], Formats = p.Skip(3).ToList() };
                    sdp.Media.Add(m);
                    break;
                case 'a' when m is not null:
                    int c = v.IndexOf(':');
                    m.Attributes.Add(c < 0 ? (v.Trim(), null) : (v[..c].Trim(), v[(c + 1)..].Trim()));
                    break;
            }
        }
        return sdp;
    }

    public IPEndPoint? EndPointOf(SdpMedia m)
    {
        var a = m.Connection ?? Connection;
        return a is not null && IPAddress.TryParse(a, out var ip) && m.Port > 0 ? new IPEndPoint(ip, m.Port) : null;
    }

    public string Build(IPAddress local)
    {
        var sb = new StringBuilder();
        string fam = local.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "IP6" : "IP4";
        sb.Append("v=0\r\n");
        sb.Append($"o=FaxRouter {SessionId} {Version} IN {fam} {local}\r\n");
        sb.Append("s=FaxRouter\r\n");
        sb.Append($"c=IN {fam} {local}\r\n");
        sb.Append("t=0 0\r\n");
        foreach (var m in Media)
        {
            sb.Append($"m={m.Type} {m.Port} {m.Proto} {string.Join(' ', m.Formats)}\r\n");
            foreach (var (n, v) in m.Attributes) sb.Append(v is null ? $"a={n}\r\n" : $"a={n}:{v}\r\n");
        }
        return sb.ToString();
    }

    public static SdpMedia AudioMedia(int port, IEnumerable<int> payloadTypes, string direction = "sendrecv")
    {
        var m = new SdpMedia { Type = "audio", Port = port, Proto = "RTP/AVP" };
        foreach (var pt in payloadTypes)
        {
            m.Formats.Add(pt.ToString());
            m.Attributes.Add(("rtpmap", pt == 8 ? "8 PCMA/8000" : "0 PCMU/8000"));
        }
        m.Attributes.Add(("ptime", "20"));
        m.Attributes.Add((direction, null));
        return m;
    }

    public static SdpMedia T38Media(int port, T38Params p)
    {
        var m = new SdpMedia { Type = "image", Port = port, Proto = "udptl", Formats = ["t38"] };
        m.Attributes.Add(("T38FaxVersion", p.Version.ToString()));
        m.Attributes.Add(("T38MaxBitRate", p.MaxBitRate.ToString()));
        m.Attributes.Add(("T38FaxRateManagement", p.TransferredTcf ? "transferredTCF" : "localTCF"));
        m.Attributes.Add(("T38FaxMaxBuffer", p.MaxBuffer.ToString()));
        m.Attributes.Add(("T38FaxMaxDatagram", p.MaxDatagram.ToString()));
        if (p.ErrorCorrection != T38ErrorCorrection.None)
            m.Attributes.Add(("T38FaxUdpEC", p.ErrorCorrection == T38ErrorCorrection.Fec ? "t38UDPFEC" : "t38UDPRedundancy"));
        return m;
    }

    public static SdpMedia Rejected(SdpMedia offered) => new() { Type = offered.Type, Port = 0, Proto = offered.Proto, Formats = offered.Formats.ToList() };
}

internal enum T38ErrorCorrection { None, Redundancy, Fec }

/// <summary>T.38 session parameters (RFC 4612 / T.38 Annex D SDP attributes).</summary>
internal sealed record T38Params(int Version = 0, int MaxBitRate = 14400, bool TransferredTcf = true,
    int MaxBuffer = 400, int MaxDatagram = 400, T38ErrorCorrection ErrorCorrection = T38ErrorCorrection.Redundancy)
{
    public static T38Params FromMedia(SdpMedia m)
    {
        int Int(string n, int d) => int.TryParse(m.Attr(n), out var v) ? v : d;
        var ec = m.Attr("T38FaxUdpEC")?.ToLowerInvariant() switch
        {
            "t38udpredundancy" => T38ErrorCorrection.Redundancy,
            "t38udpfec" => T38ErrorCorrection.Fec,
            _ => T38ErrorCorrection.None,
        };
        var rm = m.Attr("T38FaxRateManagement");
        return new T38Params(Int("T38FaxVersion", 0), Int("T38MaxBitRate", 14400),
            rm is null || !rm.Equals("localTCF", StringComparison.OrdinalIgnoreCase),
            Int("T38FaxMaxBuffer", 400), Int("T38FaxMaxDatagram", 400), ec);
    }

    /// <summary>Answer to an offer: lowest common version and rate, offerer's rate management, our buffer
    /// and datagram limits, and redundancy if any error correction was offered (we can't do FEC).</summary>
    public T38Params Answer(T38Params offer) => new(
        Math.Min(Version, offer.Version), Math.Min(MaxBitRate, offer.MaxBitRate), offer.TransferredTcf,
        MaxBuffer, MaxDatagram, offer.ErrorCorrection == T38ErrorCorrection.None ? T38ErrorCorrection.None : T38ErrorCorrection.Redundancy);
}
