// Local end-to-end tests for FaxRouter.Sip: pairs of FaxEndpoints on loopback faxing to each other over
// SIP + UDPTL / G.711 RTP. Each scenario uses its own ports; all scenarios run in parallel.
// Set TIFFCP to libtiff's tiffcp.exe to enable pixel comparison of the received pages.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using FaxRouter.Sip;

var work = Path.Combine(AppContext.BaseDirectory, "sip-tests");
if (Directory.Exists(work)) Directory.Delete(work, true);
Directory.CreateDirectory(work);
const int Pages = 2;
var tx = Path.Combine(work, "tx.tif");
var original = TiffF.WriteTestDocument(tx, Pages);
bool verbose = args.Contains("-v");
var only = args.FirstOrDefault(a => !a.StartsWith('-'));
int basePort = 15060;

var scenarios = new (string Name, Func<int, Task<string?>> Run)[]
{
    ("t38-direct", p => Fax(p, a => a.OfferT38Initially = true, _ => { }, expectT38: true)),
    ("g711-reinvite-by-caller", p => Fax(p, a => a.T38ReinviteAfter = TimeSpan.FromSeconds(1), b => b.T38ReinviteAfter = null, expectT38: true)),
    ("g711-reinvite-by-callee", p => Fax(p, a => a.T38ReinviteAfter = null, b => b.T38ReinviteAfter = TimeSpan.FromSeconds(1), expectT38: true)),
    ("t38-5pct-loss", p => Fax(p, a => { a.OfferT38Initially = true; a.UdptlTxLossRate = 0.05; }, b => b.UdptlTxLossRate = 0.05, expectT38: true)),
    ("3-concurrent", p => Fax(p, a => a.OfferT38Initially = true, _ => { }, expectT38: true, calls: 3)),
    ("pure-g711", p => Fax(p, a => a.EnableT38 = false, b => b.EnableT38 = false, expectT38: false)),
    ("refused-peer", Refused),
};

var sw = Stopwatch.StartNew();
var tasks = scenarios.Where(s => only is null || s.Name == only).Select((s, i) => Task.Run(async () =>
{
    var t = Stopwatch.StartNew();
    string? err;
    try { err = await s.Run(basePort + i * 10).WaitAsync(TimeSpan.FromMinutes(4)); }
    catch (Exception ex) { err = ex.GetType().Name + ": " + ex.Message; }
    Console.WriteLine($"{(err is null ? "PASS" : "FAIL")}  {s.Name,-26} {t.Elapsed.TotalSeconds,5:F1}s  {err}");
    return err is null;
})).ToList();
var results = await Task.WhenAll(tasks);
Console.WriteLine($"{results.Count(r => r)}/{results.Length} passed in {sw.Elapsed.TotalSeconds:F0}s");
return results.All(r => r) ? 0 : 1;

FaxEndpointOptions Options(string name, int sipPort, int mediaBase, params (string, int)[] peers) => new()
{
    Listen = new IPEndPoint(IPAddress.Loopback, sipPort),
    MediaPortMin = mediaBase, MediaPortMax = mediaBase + 98,
    Peers = peers.Select(p => new FaxPeer(p.Item1, IPAddress.Loopback, p.Item2)).ToList(),
    ReceiveDirectory = Path.Combine(work, name),
    LocalIdent = name.ToUpperInvariant(),
    Log = verbose ? s => Console.WriteLine($"  [{name}] {s}") : null,
};

async Task<string?> Fax(int port, Action<FaxEndpointOptions> cfgA, Action<FaxEndpointOptions> cfgB, bool expectT38, int calls = 1)
{
    int media = 20000 + (port - basePort) * 100;
    var oa = Options($"a{port}", port, media, ("b", port + 1));
    var ob = Options($"b{port}", port + 1, media + 50 * 0 + 1000, ("a", port));
    cfgA(oa); cfgB(ob);
    await using var a = new FaxEndpoint(oa);
    await using var b = new FaxEndpoint(ob);
    var received = new ConcurrentQueue<(InboundCallInfo Info, ReceiveResult R)>();
    b.IncomingFaxCompleted += (i, r) => received.Enqueue((i, r));
    await a.StartAsync(); await b.StartAsync();

    var sends = Enumerable.Range(0, calls).Select(_ => a.SendFaxAsync("b", "fax1", tx, callerId: "5550101")).ToArray();
    var sent = await Task.WhenAll(sends);
    var until = DateTime.UtcNow.AddSeconds(10);
    while (received.Count < calls && DateTime.UtcNow < until) await Task.Delay(100);

    foreach (var s in sent)
        if (!s.Success) return $"send failed: {s.SipStatus} {s.Reason} (pages {s.Pages}, retryable {s.Retryable})";
        else if (s.UsedT38 != expectT38) return $"send UsedT38={s.UsedT38}, expected {expectT38}";
    if (received.Count != calls) return $"receiver reported {received.Count}/{calls} calls";
    foreach (var (info, r) in received)
    {
        if (!r.Success || r.Pages != Pages) return $"receive: {r.ResultText}, {r.Pages} pages";
        if (info.DialedUser != "fax1" || info.CallerNumber != "5550101" || info.PeerName != "a") return $"call info wrong: {info}";
        if (r.UsedT38 != expectT38) return $"receive UsedT38={r.UsedT38}, expected {expectT38}";
        var pages = TiffF.DecodeReceived(r.TiffPath);
        if (pages is null) { if (Environment.GetEnvironmentVariable("TIFFCP") is not null) return "could not decode received TIFF"; continue; }
        if (pages.Count != Pages) return $"received TIFF has {pages.Count} pages";
        for (int i = 0; i < Pages; i++) if (!pages[i].AsSpan().SequenceEqual(original[i])) return $"page {i + 1} differs";
    }
    var s0 = sent[0];
    Console.WriteLine($"      port {port}: {s0.Pages} pages, call {s0.Duration.TotalSeconds:F0}s, T.38={s0.UsedT38}");
    return null;
}

async Task<string?> Refused(int port)
{
    // b only trusts 127.0.0.1; c sends from 127.0.0.2.
    var ob = Options($"b{port}", port + 1, 29000, ("a", port));
    var oc = Options($"c{port}", port + 2, 29200, ("b", port + 1));
    oc.Listen = new IPEndPoint(IPAddress.Parse("127.0.0.2"), port + 2);
    oc.Peers = [new FaxPeer("b", IPAddress.Loopback, port + 1)];
    ob.Peers = [new FaxPeer("a", IPAddress.Loopback, port) ]; // exact /32 match on 127.0.0.1
    await using var b = new FaxEndpoint(ob);
    await using var c = new FaxEndpoint(oc);
    int inbound = 0;
    b.IncomingFaxCompleted += (_, _) => Interlocked.Increment(ref inbound);
    await b.StartAsync(); await c.StartAsync();
    var r = await c.SendFaxAsync("b", "fax1", tx);
    if (r.Success || r.SipStatus != 403 || r.Retryable) return $"expected non-retryable 403, got {r.SipStatus} {r.Reason} retryable={r.Retryable}";
    return inbound == 0 ? null : "refused call still reached the receiver";
}


