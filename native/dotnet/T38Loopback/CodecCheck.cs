using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>Diagnostic: spandsp T.4/T.6 encoder -> decoder round trip on known rows, no TIFF, no T.38.</summary>
static unsafe class CodecCheck
{
    [DllImport("libspandsp")] static extern nint t4_t6_encode_init(nint s, int encoding, int width, int length, delegate* unmanaged[Cdecl]<nint, byte*, nuint, int> h, nint user);
    [DllImport("libspandsp")] static extern int t4_t6_encode_get(nint s, byte* buf, int maxLen);
    [DllImport("libspandsp")] static extern int t4_t6_encode_free(nint s);
    [DllImport("libspandsp")] static extern nint t4_t6_decode_init(nint s, int encoding, int width, delegate* unmanaged[Cdecl]<nint, byte*, nuint, int> h, nint user);
    [DllImport("libspandsp")] static extern int t4_t6_decode_put(nint s, byte* buf, nuint len);
    [DllImport("libspandsp")] static extern int t4_t6_decode_free(nint s);

    static byte[][] _src = [];
    static int _next;
    static readonly List<byte[]> _out = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Read(nint u, byte* buf, nuint len)
    {
        if (_next >= _src.Length) return 0;
        _src[_next++].AsSpan().CopyTo(new Span<byte>(buf, (int)len));
        return (int)len;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int Write(nint u, byte* buf, nuint len)
    {
        if (len > 0) _out.Add(new ReadOnlySpan<byte>(buf, (int)len).ToArray());
        return 0;
    }

    public static void Run(IReadOnlyList<byte[]> pages, int width, int rows)
    {
        foreach (var (name, enc) in new[] { ("T4_1D", 2), ("T4_2D", 4), ("T6", 8) })
        {
            int stride = width / 8;
            _src = Enumerable.Range(0, rows).Select(r => pages[0].AsSpan(r * stride, stride).ToArray()).ToArray();
            _next = 0; _out.Clear();
            nint e = t4_t6_encode_init(0, enc, width, rows, &Read, 0);
            nint d = t4_t6_decode_init(0, enc, width, &Write, 0);
            var chunk = new byte[4096]; int total = 0, n;
            fixed (byte* p = chunk)
                while ((n = t4_t6_encode_get(e, p, chunk.Length)) > 0) { t4_t6_decode_put(d, p, (nuint)n); total += n; }
            t4_t6_decode_put(d, null, 0);
            int same = 0;
            for (int r = 0; r < Math.Min(rows, _out.Count); r++) if (_out[r].AsSpan().SequenceEqual(_src[r])) same++;
            Console.WriteLine($"codec {name}: {total} bytes encoded, {_out.Count} rows decoded, {same}/{rows} rows identical" +
                (_out.Count > 0 ? $"; row0 in {Convert.ToHexString(_src[0], 0, 4)} out {Convert.ToHexString(_out[0], 0, 4)}" : ""));
            t4_t6_encode_free(e); t4_t6_decode_free(d);
        }
    }
}
