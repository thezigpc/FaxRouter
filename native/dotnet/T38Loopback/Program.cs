// Loopback proof: two spandsp t38_terminal instances in one process, each one's outgoing IFP packets
// fed into the other's receiver. No SIP, no UDPTL. Sends a generated multi-page TIFF-F and checks the
// received pages against the originals (pixel-for-pixel, via tiffcp -c none decoding when available).
using SpanDsp.Interop;

var work = Path.Combine(AppContext.BaseDirectory, "loopback");
Directory.CreateDirectory(work);
var txFile = Path.Combine(work, "tx.tif");
var rxFile = Path.Combine(work, "rx.tif");
File.Delete(rxFile);
const int Pages = 3;
var original = TiffF.WriteTestDocument(txFile, Pages);
Console.WriteLine($"Generated {txFile}: {Pages} pages, {TiffF.Width}x{TiffF.Rows} @ 204x98 dpi");
if (args.Contains("--codec")) { CodecCheck.Run(original, TiffF.Width, TiffF.Rows); return 0; }

using var sender = new T38Terminal(callingParty: true, localIdent: "+1 555 0100");
using var receiver = new T38Terminal(callingParty: false, localIdent: "+1 555 0199");
if (args.Contains("--log")) { sender.SetLogLevel(0x0800 | 5); receiver.SetLogLevel(0x0800 | 5); }
var sendFile = txFile;
if (args.Contains("--g4") && Environment.GetEnvironmentVariable("TIFFCP") is { } cp && File.Exists(cp))
{
    // Re-encode the test document as CCITT G4 (what real TIFF-F senders usually hold) before sending.
    sendFile = Path.Combine(work, "tx-g4.tif");
    using var pr = System.Diagnostics.Process.Start(cp, ["-c", "g4", txFile, sendFile])!;
    pr.WaitForExit();
    Console.WriteLine($"Sending G4 copy {sendFile}");
}
sender.SetTransmitDocument(sendFile);
receiver.SetReceiveDocument(rxFile);
foreach (var t in new[] { sender, receiver })
{
    t.SetEcm(!args.Contains("--noecm"));
    if (args.Contains("--1d")) t.SetSupportedCompressions(FaxCompression.T4_1D);
    if (args.Contains("--2d")) t.SetSupportedCompressions(FaxCompression.T4_1D | FaxCompression.T4_2D);
    if (args.Contains("--t6")) t.SetSupportedCompressions(FaxCompression.T4_1D | FaxCompression.T4_2D | FaxCompression.T6);
}

// Queue packets instead of delivering re-entrantly from inside the native tx callback.
var toReceiver = new Queue<byte[]>();
var toSender = new Queue<byte[]>();
ushort seqToReceiver = 0, seqToSender = 0;
sender.PacketToSend = (pkt, _) => toReceiver.Enqueue(pkt.ToArray());
receiver.PacketToSend = (pkt, _) => toSender.Enqueue(pkt.ToArray());
sender.Completed += (_, r) => Console.WriteLine($"Sender   done: {r.ResultCode} {r.ResultText}, pages={r.PagesTransferred}, {r.BitRate} bps, ECM={r.Ecm}");
receiver.Completed += (_, r) => Console.WriteLine($"Receiver done: {r.ResultCode} {r.ResultText}, pages={r.PagesTransferred}, {r.BitRate} bps, ECM={r.Ecm}");

// Simulated time: 20 ms ticks (160 samples at 8 kHz), up to 10 minutes.
var sw = System.Diagnostics.Stopwatch.StartNew();
int ticks = 0, packets = 0;
for (; ticks < 30_000; ticks++)
{
    bool a = sender.Tick(160), b = receiver.Tick(160);
    while (toReceiver.TryDequeue(out var p)) { receiver.ReceivePacket(p, seqToReceiver++); packets++; }
    while (toSender.TryDequeue(out var p)) { sender.ReceivePacket(p, seqToSender++); packets++; }
    if (a && b) break;
}
Console.WriteLine($"Simulated {ticks * 20 / 1000.0:F1} s of call time in {sw.ElapsedMilliseconds} ms, {packets} IFP packets exchanged");

bool ok = sender.Result?.Success == true && receiver.Result?.Success == true
          && receiver.Result.PagesTransferred == Pages && File.Exists(rxFile);
if (ok)
{
    var tiffcp = Environment.GetEnvironmentVariable("TIFFCP");
    if (tiffcp is not null && File.Exists(tiffcp))
    {
        var rxRaw = Path.Combine(work, "rx-uncompressed.tif");
        var psi = new System.Diagnostics.ProcessStartInfo(tiffcp) { RedirectStandardError = true };
        foreach (var a in new[] { "-c", "none", "-f", "msb2lsb", rxFile, rxRaw }) psi.ArgumentList.Add(a);
        // tiffcp keeps FillOrder; we read raw strips below, so normalise via our own reader instead.
        using (var pr = System.Diagnostics.Process.Start(psi)!) { pr.WaitForExit(); }
        var received = TiffF.ReadUncompressedPages(rxRaw);
        ok = received.Count == Pages;
        for (int i = 0; ok && i < Pages; i++)
        {
            bool same = received[i].AsSpan().SequenceEqual(original[i]);
            Console.WriteLine($"Page {i + 1}: {(same ? "identical" : "DIFFERENT")} ({received[i].Length} bytes)");
            ok &= same;
        }
    }
    else Console.WriteLine("TIFFCP not set: skipped pixel comparison (page count only).");
}
Console.WriteLine(ok ? "LOOPBACK PASS" : "LOOPBACK FAIL");
return ok ? 0 : 1;

/// <summary>Minimal TIFF-F style writer/reader: uncompressed, 1 bit, WhiteIsZero, one strip per page.</summary>
static class TiffF
{
    public const int Width = 1728, Rows = 1100, Stride = Width / 8;

    public static List<byte[]> WriteTestDocument(string path, int pages)
    {
        var images = new List<byte[]>();
        var rng = new Random(38);
        for (int p = 0; p < pages; p++)
        {
            var img = new byte[Stride * Rows];
            for (int y = 0; y < Rows; y++)
                for (int x = 0; x < Stride; x++)
                {
                    // Page-specific bands plus a few random specks so pages differ and compress non-trivially.
                    bool band = ((y / (20 + 10 * p)) % 2 == 0) && (x % (8 + p) < 3);
                    img[y * Stride + x] = band ? (byte)0xFF : (rng.Next(200) == 0 ? (byte)0x18 : (byte)0);
                }
            images.Add(img);
        }
        using var w = new BinaryWriter(File.Create(path));
        w.Write((ushort)0x4949); w.Write((ushort)42); w.Write(8u);
        const int Entries = 15;
        for (int p = 0; p < pages; p++)
        {
            long ifd = w.BaseStream.Position;
            long after = ifd + 2 + Entries * 12 + 4;
            long xres = after, yres = after + 8, data = after + 16;
            long next = p == pages - 1 ? 0 : data + images[p].Length;
            w.Write((ushort)Entries);
            void Tag(ushort tag, ushort type, uint count, uint value) { w.Write(tag); w.Write(type); w.Write(count); w.Write(value); }
            Tag(254, 4, 1, 2);                         // NewSubfileType: page
            Tag(256, 4, 1, Width);
            Tag(257, 4, 1, Rows);
            Tag(258, 3, 1, 1);                         // BitsPerSample
            Tag(259, 3, 1, 1);                         // Compression: none
            Tag(262, 3, 1, 0);                         // Photometric: WhiteIsZero
            Tag(266, 3, 1, 1);                         // FillOrder: MSB first
            Tag(273, 4, 1, (uint)data);                // StripOffsets
            Tag(277, 3, 1, 1);                         // SamplesPerPixel
            Tag(278, 4, 1, Rows);                      // RowsPerStrip
            Tag(279, 4, 1, (uint)images[p].Length);    // StripByteCounts
            Tag(282, 5, 1, (uint)xres);
            Tag(283, 5, 1, (uint)yres);
            Tag(296, 3, 1, 2);                         // ResolutionUnit: inch
            Tag(297, 3, 2, (uint)(p | (pages << 16))); // PageNumber
            w.Write((uint)next);
            w.Write(204u); w.Write(1u); w.Write(98u); w.Write(1u);
            w.Write(images[p]);
        }
        return images;
    }

    /// <summary>Reads every page of an uncompressed 1-bit little-endian TIFF into packed rows (WhiteIsZero).</summary>
    public static List<byte[]> ReadUncompressedPages(string path)
    {
        var b = File.ReadAllBytes(path);
        if (b[0] != 'I') throw new NotSupportedException("expects little-endian TIFF");
        uint U32(long o) => BitConverter.ToUInt32(b, (int)o);
        ushort U16(long o) => BitConverter.ToUInt16(b, (int)o);
        var pages = new List<byte[]>();
        for (uint ifd = U32(4); ifd != 0;)
        {
            int n = U16(ifd); uint width = 0, rows = 0, photometric = 0; var offsets = new List<uint>(); var counts = new List<uint>();
            for (int i = 0; i < n; i++)
            {
                long e = ifd + 2 + i * 12; ushort tag = U16(e), type = U16(e + 2); uint count = U32(e + 4);
                uint Val(int k) { long vo = (type == 3 ? 2 : 4) * count <= 4 ? e + 8 : U32(e + 8); return type == 3 ? U16(vo + 2 * k) : U32(vo + 4 * k); }
                switch (tag)
                {
                    case 256: width = Val(0); break;
                    case 257: rows = Val(0); break;
                    case 262: photometric = Val(0); break;
                    case 273: for (int k = 0; k < count; k++) offsets.Add(Val(k)); break;
                    case 279: for (int k = 0; k < count; k++) counts.Add(Val(k)); break;
                }
            }
            var img = new byte[(width / 8) * rows]; int pos = 0;
            for (int s = 0; s < offsets.Count; s++) { Array.Copy(b, offsets[s], img, pos, Math.Min(counts[s], img.Length - pos)); pos += (int)counts[s]; }
            if (photometric == 1) for (int i = 0; i < img.Length; i++) img[i] = (byte)~img[i]; // normalise BlackIsZero
            pages.Add(img);
            ifd = U32(ifd + 2 + n * 12);
        }
        return pages;
    }
}
