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

using var sender = new T38Terminal(callingParty: true, localIdent: "LOOPBACK TX");
using var receiver = new T38Terminal(callingParty: false, localIdent: "LOOPBACK RX");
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

