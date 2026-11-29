namespace FaxRouter.Sip;

/// <summary>ITU-T G.711 mu-law (PCMU, payload type 0) and A-law (PCMA, payload type 8).</summary>
internal static class G711
{
    private static readonly short[] UlawTable = BuildTable(DecodeUlaw);
    private static readonly short[] AlawTable = BuildTable(DecodeAlaw);

    private static short[] BuildTable(Func<byte, short> f) { var t = new short[256]; for (int i = 0; i < 256; i++) t[i] = f((byte)i); return t; }

    public static void Decode(int payloadType, ReadOnlySpan<byte> src, Span<short> dst)
    {
        var table = payloadType == 8 ? AlawTable : UlawTable;
        for (int i = 0; i < src.Length; i++) dst[i] = table[src[i]];
    }

    public static void Encode(int payloadType, ReadOnlySpan<short> src, Span<byte> dst)
    {
        if (payloadType == 8) for (int i = 0; i < src.Length; i++) dst[i] = EncodeAlaw(src[i]);
        else for (int i = 0; i < src.Length; i++) dst[i] = EncodeUlaw(src[i]);
    }

    private static short DecodeUlaw(byte u)
    {
        u = (byte)~u;
        int t = ((u & 0x0F) << 3) + 0x84;
        t <<= (u & 0x70) >> 4;
        return (short)((u & 0x80) != 0 ? 0x84 - t : t - 0x84);
    }

    private static byte EncodeUlaw(short pcm)
    {
        const int Bias = 0x84, Clip = 32635;
        int sign = (pcm >> 8) & 0x80, s = pcm;
        if (sign != 0) s = -s;
        if (s > Clip) s = Clip;
        s += Bias;
        int exponent = 7;
        for (int mask = 0x4000; (s & mask) == 0 && exponent > 0; mask >>= 1) exponent--;
        int mantissa = (s >> (exponent + 3)) & 0x0F;
        return (byte)~(sign | (exponent << 4) | mantissa);
    }

    private static short DecodeAlaw(byte a)
    {
        a ^= 0x55;
        int t = (a & 0x0F) << 4;
        int seg = (a & 0x70) >> 4;
        t = seg switch { 0 => t + 8, 1 => t + 0x108, _ => (t + 0x108) << (seg - 1) };
        return (short)((a & 0x80) != 0 ? t : -t);
    }

    private static byte EncodeAlaw(short pcm)
    {
        int s = pcm, mask;
        if (s >= 0) mask = 0xD5; else { mask = 0x55; s = -s - 1; }
        if (s > 32767) s = 32767;
        int seg = 0;
        for (int end = 0xFF; seg < 8 && s > end; seg++) end = (end << 1) | 1;
        if (seg >= 8) return (byte)(0x7F ^ mask);
        int aval = seg << 4;
        aval |= seg < 2 ? (s >> 4) & 0x0F : (s >> (seg + 3)) & 0x0F;
        return (byte)(aval ^ mask);
    }
}
