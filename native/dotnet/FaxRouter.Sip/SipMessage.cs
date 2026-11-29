using System.Net;
using System.Text;

namespace FaxRouter.Sip;

/// <summary>A parsed SIP request or response (RFC 3261 section 7). Header order is preserved.</summary>
internal sealed class SipMessage
{
    private static readonly Dictionary<string, string> Compact = new(StringComparer.OrdinalIgnoreCase)
    {
        ["v"] = "Via", ["f"] = "From", ["t"] = "To", ["i"] = "Call-ID", ["m"] = "Contact", ["l"] = "Content-Length",
        ["c"] = "Content-Type", ["k"] = "Supported", ["s"] = "Subject", ["e"] = "Content-Encoding",
    };
    private static readonly HashSet<string> MultiValue = new(StringComparer.OrdinalIgnoreCase) { "Via", "Route", "Record-Route", "Diversion", "History-Info", "P-Asserted-Identity" };

    public string? Method;             // requests
    public string? RequestUri;
    public int Status;                 // responses
    public string Reason = "";
    public List<(string Name, string Value)> Headers = [];
    public string Body = "";

    public bool IsRequest => Method is not null;

    public static SipMessage? Parse(ReadOnlySpan<byte> data)
    {
        var text = Encoding.UTF8.GetString(data);
        int split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        string head = split < 0 ? text : text[..split], body = split < 0 ? "" : text[(split + 4)..];
        var lines = new List<string>();
        foreach (var l in head.Split("\r\n"))
        {
            if (l.Length > 0 && (l[0] == ' ' || l[0] == '\t') && lines.Count > 0) lines[^1] += " " + l.Trim(); // folding
            else if (l.Length > 0) lines.Add(l);
        }
        if (lines.Count == 0) return null;
        var msg = new SipMessage();
        var start = lines[0].Split(' ', 3);
        if (start.Length < 3) return null;
        if (start[0].StartsWith("SIP/2.0", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(start[1], out msg.Status)) return null;
            msg.Reason = start[2];
        }
        else if (start[2].Equals("SIP/2.0", StringComparison.OrdinalIgnoreCase)) { msg.Method = start[0].ToUpperInvariant(); msg.RequestUri = start[1]; }
        else return null;
        foreach (var l in lines.Skip(1))
        {
            int c = l.IndexOf(':');
            if (c <= 0) continue;
            var name = l[..c].Trim();
            if (Compact.TryGetValue(name, out var full)) name = full;
            var value = l[(c + 1)..].Trim();
            if (MultiValue.Contains(name)) foreach (var v in SplitList(value)) msg.Headers.Add((name, v));
            else msg.Headers.Add((name, value));
        }
        if (int.TryParse(msg.Get("Content-Length"), out var len) && len >= 0)
        {
            var bodyBytes = Encoding.UTF8.GetBytes(body);
            msg.Body = len <= bodyBytes.Length ? Encoding.UTF8.GetString(bodyBytes, 0, len) : body;
        }
        else msg.Body = body;
        return msg;
    }

    /// <summary>Split a comma-separated header list, ignoring commas inside quotes and angle brackets.</summary>
    private static IEnumerable<string> SplitList(string v)
    {
        int depth = 0, start = 0; bool quoted = false;
        for (int i = 0; i < v.Length; i++)
        {
            char ch = v[i];
            if (ch == '"') quoted = !quoted;
            else if (!quoted && ch == '<') depth++;
            else if (!quoted && ch == '>') depth--;
            else if (!quoted && depth == 0 && ch == ',') { yield return v[start..i].Trim(); start = i + 1; }
        }
        yield return v[start..].Trim();
    }

    public string? Get(string name) => Headers.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    public IEnumerable<string> GetAll(string name) => Headers.Where(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value);
    public void Set(string name, string value) { Remove(name); Headers.Add((name, value)); }
    public void Add(string name, string value) => Headers.Add((name, value));
    public void Remove(string name) => Headers.RemoveAll(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public string CallId => Get("Call-ID") ?? "";
    public (int Number, string Method) CSeq
    {
        get
        {
            var p = (Get("CSeq") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return (p.Length > 0 && int.TryParse(p[0], out var n) ? n : 0, p.Length > 1 ? p[1].ToUpperInvariant() : "");
        }
    }
    public string? TopViaBranch => NameAddr.Param(GetAll("Via").FirstOrDefault() ?? "", "branch");
    public string? FromTag => NameAddr.Param(Get("From") ?? "", "tag");
    public string? ToTag => NameAddr.Param(Get("To") ?? "", "tag");

    public byte[] ToBytes()
    {
        var bodyBytes = Encoding.UTF8.GetBytes(Body);
        var sb = new StringBuilder();
        sb.Append(IsRequest ? $"{Method} {RequestUri} SIP/2.0\r\n" : $"SIP/2.0 {Status} {Reason}\r\n");
        foreach (var (n, v) in Headers)
            if (!n.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) sb.Append(n).Append(": ").Append(v).Append("\r\n");
        sb.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n\r\n");
        return [.. Encoding.UTF8.GetBytes(sb.ToString()), .. bodyBytes];
    }

    public override string ToString() => IsRequest ? $"{Method} {RequestUri}" : $"{Status} {Reason} ({CSeq.Method})";
}

/// <summary>Helpers for name-addr / addr-spec values such as <c>"Name" &lt;sip:user@host:port;x=y&gt;;tag=abc</c>.</summary>
internal static class NameAddr
{
    /// <summary>Header parameter (outside the angle brackets), e.g. tag or branch.</summary>
    public static string? Param(string value, string name)
    {
        int gt = value.LastIndexOf('>');
        var tail = gt >= 0 ? value[(gt + 1)..] : value;
        foreach (var p in tail.Split(';').Skip(gt >= 0 ? 0 : 1))
        {
            var kv = p.Split('=', 2);
            if (kv[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) return kv.Length > 1 ? kv[1].Trim() : "";
        }
        return null;
    }

    public static string Uri(string value)
    {
        int lt = value.IndexOf('<'), gt = value.IndexOf('>');
        if (lt >= 0 && gt > lt) return value[(lt + 1)..gt];
        return value.Split(';')[0].Trim();
    }

    public static string? Display(string value)
    {
        int lt = value.IndexOf('<');
        if (lt <= 0) return null;
        var d = value[..lt].Trim().Trim('"').Trim();
        return d.Length > 0 ? d : null;
    }

    /// <summary>User part of a sip/sips/tel URI, without parameters.</summary>
    public static string? User(string uri)
    {
        var u = uri;
        int colon = u.IndexOf(':');
        if (colon < 0) return null;
        var scheme = u[..colon].ToLowerInvariant();
        u = u[(colon + 1)..];
        if (scheme == "tel") return u.Split(';')[0];
        int at = u.IndexOf('@');
        return at < 0 ? null : Uri2User(u[..at]);
        static string Uri2User(string s) => System.Uri.UnescapeDataString(s.Split(';')[0]);
    }

    /// <summary>Host and port of a sip URI (port defaults to 5060).</summary>
    public static (string Host, int Port) HostPort(string uri)
    {
        var u = uri;
        int colon = u.IndexOf(':');
        if (colon >= 0) u = u[(colon + 1)..];
        int at = u.IndexOf('@');
        if (at >= 0) u = u[(at + 1)..];
        u = u.Split(';', '?')[0];
        if (u.StartsWith('['))
        {
            int rb = u.IndexOf(']');
            var h = u[1..rb];
            return (h, rb + 2 < u.Length && int.TryParse(u[(rb + 2)..], out var p6) ? p6 : 5060);
        }
        var parts = u.Split(':');
        return (parts[0], parts.Length > 1 && int.TryParse(parts[1], out var p) ? p : 5060);
    }

    public static IPEndPoint? Resolve(string uri)
    {
        var (host, port) = HostPort(uri);
        if (IPAddress.TryParse(host, out var ip)) return new IPEndPoint(ip, port);
        try { return Dns.GetHostAddresses(host).Select(a => new IPEndPoint(a, port)).FirstOrDefault(); }
        catch { return null; }
    }
}
