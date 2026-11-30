namespace FaxRouter.Modem;

/// <summary>
/// HDLC framing for ECM image data. Class 1 modems carry high-speed ECM frames as a plain bit stream (+FTM/+FRM),
/// so the DTE adds flags, zero-bit stuffing and the 16-bit FCS itself. Bytes are in modem order: the least
/// significant bit of each byte is sent first.
/// </summary>
internal sealed class HdlcEncoder
{
    private readonly List<byte> _out = new(512);
    private int _acc, _bits, _ones;

    private void Bit(int b)
    {
        _acc |= b << _bits;
        if (++_bits == 8) { _out.Add((byte)_acc); _acc = 0; _bits = 0; }
    }

    public void Flags(int count)
    {
        for (int i = 0; i < count; i++)
            for (int k = 0; k < 8; k++) Bit((0x7E >> k) & 1);
        _ones = 0;
    }

    /// <summary>Frame (without FCS) followed by a closing flag.</summary>
    public void Frame(ReadOnlySpan<byte> data)
    {
        ushort fcs = (ushort)~Fcs.Compute(data);
        foreach (var b in data) Byte(b);
        Byte((byte)fcs); Byte((byte)(fcs >> 8));
        Flags(1);
    }

    private void Byte(byte v)
    {
        for (int k = 0; k < 8; k++)
        {
            int b = (v >> k) & 1;
            Bit(b);
            if (b == 0) _ones = 0;
            else if (++_ones == 5) { Bit(0); _ones = 0; }
        }
    }

    /// <summary>Whole bytes produced so far (a partial byte stays for the next call).</summary>
    public byte[] Take()
    {
        var a = _out.ToArray();
        _out.Clear();
        return a;
    }
}

internal sealed class HdlcDecoder(Action<byte[], bool> frame)
{
    private readonly List<byte> _buf = new(300);
    private int _acc, _bits, _ones;
    private bool _inFrame;

    /// <summary>Flags seen since the last call (the far end's carrier is sending HDLC).</summary>
    public bool FramingSeen { get; set; }

    public void Put(ReadOnlySpan<byte> data)
    {
        foreach (var v in data)
            for (int k = 0; k < 8; k++) PutBit((v >> k) & 1);
    }

    private void PutBit(int b)
    {
        if (b == 1) { if (_ones < 100) _ones++; return; }
        if (_ones >= 7)
        {
            // Abort (or idle ones): drop the frame in progress, wait for the next flag.
            _inFrame = false;
            Reset();
            _ones = 0;
            return;
        }
        if (_ones == 6)
        {
            // Flag: end of one frame, start of the next. Its leading 0 was taken as data; take it back.
            FramingSeen = true;
            DropLastBit();
            if (_inFrame && _bits == 0 && _buf.Count >= 4)
            {
                var all = _buf.ToArray();
                bool ok = Fcs.Compute(all) == Fcs.GoodResidue;
                frame(all[..^2], ok);
            }
            _inFrame = true;
            Reset();
            _ones = 0;
            return;
        }
        if (_ones == 5) { Data(1, 5); _ones = 0; return; } // stuffed zero: drop it
        Data(1, _ones);
        Data(0, 1);
        _ones = 0;
    }

    private void Data(int bit, int count)
    {
        if (!_inFrame) return;
        for (int i = 0; i < count; i++)
        {
            _acc |= bit << _bits;
            if (++_bits == 8)
            {
                if (_buf.Count < 1024) _buf.Add((byte)_acc);
                _acc = 0; _bits = 0;
            }
        }
    }

    private void DropLastBit()
    {
        if (!_inFrame) return;
        if (_bits > 0) { _bits--; _acc &= ~(1 << _bits); }
        else if (_buf.Count > 0) { _acc = _buf[^1] & 0x7F; _buf.RemoveAt(_buf.Count - 1); _bits = 7; }
    }

    private void Reset() { _buf.Clear(); _acc = 0; _bits = 0; }
}

/// <summary>ITU-T / X.25 16-bit FCS (reflected 0x1021).</summary>
internal static class Fcs
{
    public const ushort GoodResidue = 0xF0B8;
    private static readonly ushort[] Table = Build();

    private static ushort[] Build()
    {
        var t = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            int c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x8408 : c >> 1;
            t[i] = (ushort)c;
        }
        return t;
    }

    public static ushort Compute(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data) crc = (ushort)((crc >> 8) ^ Table[(crc ^ b) & 0xFF]);
        return crc;
    }
}
