using System.Buffers.Binary;

namespace FaxRouter.Sip;

/// <summary>
/// T.38 UDPTL framing (ITU-T T.38 clause 9.1, ASN.1 PER): sequence number, primary IFP packet and
/// redundancy error recovery (copies of the previous primaries). FEC recovery is not implemented: received
/// FEC packets are accepted for their primary only, and we never send FEC.
/// </summary>
internal sealed class UdptlSession
{
    private readonly Queue<byte[]> _history = new();
    private ushort _txSeq;
    private int _rxExpected = -1;

    /// <summary>Number of previous primaries carried in each packet (0 = no error recovery).</summary>
    public int Redundancy { get; set; } = 3;

    /// <summary>Peer's T38FaxMaxDatagram: whole UDPTL payload must fit.</summary>
    public int MaxDatagram { get; set; } = 400;

    public long PacketsReceived, PacketsRecovered, PacketsLost;

    public byte[] Encode(ReadOnlySpan<byte> ifp)
    {
        var secondaries = _history.Reverse().Take(Redundancy).ToList(); // newest first
        byte[] pkt;
        while (true)
        {
            pkt = Build(_txSeq, ifp, secondaries);
            if (pkt.Length <= MaxDatagram || secondaries.Count == 0) break;
            secondaries.RemoveAt(secondaries.Count - 1);
        }
        _txSeq++;
        _history.Enqueue(ifp.ToArray());
        while (_history.Count > 16) _history.Dequeue();
        return pkt;
    }

    private static byte[] Build(ushort seq, ReadOnlySpan<byte> primary, List<byte[]> secondaries)
    {
        var b = new List<byte>(primary.Length + 64);
        b.Add((byte)(seq >> 8)); b.Add((byte)seq);
        PutOpenType(b, primary);
        b.Add(0x00);                       // error-recovery CHOICE: secondary-ifp-packets
        PutLength(b, secondaries.Count);
        foreach (var s in secondaries) PutOpenType(b, s);
        return b.ToArray();
    }

    private static void PutLength(List<byte> b, int n)
    {
        if (n < 0x80) b.Add((byte)n);
        else if (n < 0x4000) { b.Add((byte)(0x80 | (n >> 8))); b.Add((byte)n); }
        else throw new ArgumentOutOfRangeException(nameof(n), "IFP too large for UDPTL");
    }

    private static void PutOpenType(List<byte> b, ReadOnlySpan<byte> data)
    {
        PutLength(b, data.Length);
        foreach (var x in data) b.Add(x);
    }

    private static bool GetLength(ReadOnlySpan<byte> p, ref int pos, out int n)
    {
        n = 0;
        if (pos >= p.Length) return false;
        byte v = p[pos++];
        if ((v & 0x80) == 0) { n = v; return true; }
        if ((v & 0x40) != 0 || pos >= p.Length) return false; // fragmented lengths not supported
        n = ((v & 0x3F) << 8) | p[pos++];
        return true;
    }

    private static bool GetOpenType(ReadOnlySpan<byte> p, ref int pos, out byte[] data)
    {
        data = [];
        if (!GetLength(p, ref pos, out int n) || pos + n > p.Length) return false;
        data = p.Slice(pos, n).ToArray();
        pos += n;
        return true;
    }

    /// <summary>Decode one UDPTL packet; delivers recovered packets (oldest first) and then the primary, in sequence order.
    /// Old or duplicate packets are dropped.</summary>
    public bool Decode(ReadOnlySpan<byte> packet, Action<byte[], ushort> deliver)
    {
        if (packet.Length < 3) return false;
        ushort seq = BinaryPrimitives.ReadUInt16BigEndian(packet);
        int pos = 2;
        if (!GetOpenType(packet, ref pos, out var primary)) return false;
        var secondaries = new List<byte[]>();
        if (pos < packet.Length && (packet[pos] & 0x80) == 0)
        {
            pos++;
            if (GetLength(packet, ref pos, out int count))
                for (int i = 0; i < count && GetOpenType(packet, ref pos, out var s); i++) secondaries.Add(s);
        }
        PacketsReceived++;
        if (_rxExpected < 0) _rxExpected = seq;
        int gap = (short)(seq - (ushort)_rxExpected);
        if (gap < -100 || gap > 1000) { _rxExpected = seq; gap = 0; } // peer restarted its numbering
        if (gap < 0) return true; // old or duplicate
        for (int k = gap; k >= 1; k--)
        {
            if (k - 1 < secondaries.Count) { deliver(secondaries[k - 1], (ushort)(seq - k)); PacketsRecovered++; }
            else PacketsLost++;
        }
        deliver(primary, seq);
        _rxExpected = (ushort)(seq + 1);
        return true;
    }
}
