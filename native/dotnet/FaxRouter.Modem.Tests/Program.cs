// Local tests for FaxRouter.Modem without hardware: the Class 1 driver talks AT to spandsp's T.31 soft modem over
// a simulated serial port, and the soft modem talks audio over a simulated phone line to a spandsp fax machine or
// to a second soft modem. Every scenario has its own line; all run in parallel in real time.
// Set TIFFCP to libtiff's tiffcp.exe to enable pixel comparison of the received pages. -v logs the AT dialogue.
using System.Diagnostics;
using FaxRouter.Modem;

var work = Path.Combine(AppContext.BaseDirectory, "modem-tests");
if (Directory.Exists(work)) Directory.Delete(work, true);
Directory.CreateDirectory(work);
const int Pages = 2;
var tx = Path.Combine(work, "tx.tif");
var original = TiffF.WriteTestDocument(tx, Pages);
bool verbose = args.Contains("-v");
int t31Log = args.Contains("-vv") ? 0x0800 | 5 : 0;
var only = args.FirstOrDefault(a => !a.StartsWith('-'));

var scenarios = new (string Name, Func<string, Task<string?>> Run)[]
{
    ("send-ecm", n => SendToFaxMachine(n, ecm: true)),
    ("send-non-ecm", n => SendToFaxMachine(n, ecm: false)),
    ("receive-ecm-callerid", n => ReceiveFromFaxMachine(n, ecm: true)),
    ("receive-non-ecm", n => ReceiveFromFaxMachine(n, ecm: false)),
    ("modem-to-modem", ModemToModem),
    ("dial-busy", n => DialFailure(n, PhoneLine.BusyNumber, "BUSY")),
    ("dial-no-answer", n => DialFailure(n, PhoneLine.NoAnswerNumber, "NO ANSWER")),
    ("probe", Probe),
    ("hdlc-roundtrip", _ => Task.FromResult(HdlcRoundTrip())),
};

var sw = Stopwatch.StartNew();
var tasks = scenarios.Where(s => only is null || s.Name == only).Select(s => Task.Run(async () =>
{
    var t = Stopwatch.StartNew();
    string? err;
    try { err = await s.Run(s.Name).WaitAsync(TimeSpan.FromMinutes(5)); }
    catch (Exception ex) { err = ex.GetType().Name + ": " + ex.Message; }
    Console.WriteLine($"{(err is null ? "PASS" : "FAIL")}  {s.Name,-22} {t.Elapsed.TotalSeconds,5:F1}s  {err}");
    return err is null;
})).ToList();
var results = await Task.WhenAll(tasks);
Console.WriteLine($"{results.Count(r => r)}/{results.Length} passed in {sw.Elapsed.TotalSeconds:F0}s");
return results.All(r => r) ? 0 : 1;

ModemFaxEndpointOptions Options(string name, SoftModemEnd modem, bool ecm = true) => new()
{
    Lines = [new ModemLineOptions { Name = "line1", PortFactory = () => modem.Port, DialSuffix = "" }],
    ReceiveDirectory = Path.Combine(work, name),
    LocalIdent = name.ToUpperInvariant()[..Math.Min(20, name.Length)],
    Ecm = ecm,
    Log = verbose ? s => Console.WriteLine($"  [{name}] {s}") : null,
    SpanDspLogLevel = t31Log,
};

string? ComparePages(string file)
{
    var pages = TiffF.DecodeReceived(file);
    if (pages is null) return Environment.GetEnvironmentVariable("TIFFCP") is null ? null : "could not decode received TIFF";
    if (pages.Count != Pages) return $"received TIFF has {pages.Count} pages";
    for (int i = 0; i < Pages; i++) if (!pages[i].AsSpan().SequenceEqual(original[i])) return $"page {i + 1} differs";
    return null;
}

async Task<string?> SendToFaxMachine(string name, bool ecm)
{
    var rx = Path.Combine(work, name + "-machine.tif");
    using var modem = new SoftModemEnd("5550101", name, t31Log);
    using var machine = new FaxMachineEnd { Number = "5550100", ReceiveTiff = rx, Ecm = ecm, LogLevel = t31Log };
    using var line = new PhoneLine(modem, machine);
    line.Start();
    await using var ep = new ModemFaxEndpoint(Options(name, modem, ecm));
    await ep.StartAsync();
    var r = await ep.SendFaxAsync("line1", "555-0100", tx);
    var m = await machine.Done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    if (!r.Success) return $"send failed: {r.Reason} (pages {r.Pages}, retryable {r.Retryable})";
    if (r.Pages != Pages || r.RemoteIdent != "FAX MACHINE") return $"send result: {r.Pages} pages, remote '{r.RemoteIdent}'";
    if (m is null || !m.Success || m.PagesTransferred != Pages) return $"fax machine: {m?.ResultText ?? "no result"}, {m?.PagesTransferred} pages";
    if (m.Ecm != ecm) return $"ECM was {m.Ecm}, expected {ecm}";
    if (line.Error is not null) return "line: " + line.Error.Message;
    Console.WriteLine($"      {name}: {r.Pages} pages at {m.BitRate} bps, ECM {m.Ecm}, call {r.Duration.TotalSeconds:F0}s");
    return ComparePages(rx);
}

async Task<string?> ReceiveFromFaxMachine(string name, bool ecm)
{
    using var modem = new SoftModemEnd("5550101", name, t31Log);
    using var machine = new FaxMachineEnd { Number = "5550199", CallerName = "TEST SENDER", Target = "5550101", SendTiff = tx, Ecm = ecm, LogLevel = t31Log, Go = false };
    using var line = new PhoneLine(modem, machine);
    line.Start();
    await using var ep = new ModemFaxEndpoint(Options(name, modem, ecm));
    var done = new TaskCompletionSource<(ModemCallInfo, ModemReceiveResult)>(TaskCreationOptions.RunContinuationsAsynchronously);
    ep.IncomingFaxCompleted += (i, r) => done.TrySetResult((i, r));
    await ep.StartAsync();
    machine.Go = true;

    // While the call is in progress the line is busy for sending.
    string? busyErr = null;
    var until = DateTime.UtcNow.AddSeconds(30);
    while (!ep.Lines[0].Busy && DateTime.UtcNow < until) await Task.Delay(50);
    if (!ep.Lines[0].Busy) busyErr = "line never reported busy";
    else
    {
        var b = await ep.SendFaxAsync("line1", "5550100", tx);
        if (b.Success || !b.Retryable || b.DialResult != "LINE BUSY") busyErr = $"send during call: {b.DialResult} {b.Reason}";
    }

    var (info, res) = await done.Task.WaitAsync(TimeSpan.FromMinutes(3));
    var m = await machine.Done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    if (!res.Success || res.Pages != Pages) return $"receive: {res.ResultText}, {res.Pages} pages";
    if (info.CallerNumber != "5550199" || info.CallerName != "TEST SENDER") return $"caller ID: {info.CallerNumber} / {info.CallerName}";
    if (res.RemoteIdent != "FAX MACHINE" || res.Ecm != ecm) return $"remote '{res.RemoteIdent}', ECM {res.Ecm}";
    if (m is null || !m.Success) return $"fax machine: {m?.ResultText ?? "no result"}";
    if (busyErr is not null) return busyErr;
    Console.WriteLine($"      {name}: {res.Pages} pages at {res.BitRate} bps, ECM {res.Ecm}, caller {info.CallerNumber} '{info.CallerName}', call {res.Duration.TotalSeconds:F0}s");
    return ComparePages(res.TiffPath);
}

async Task<string?> ModemToModem(string name)
{
    using var ma = new SoftModemEnd("5550101", name + "-a", t31Log);
    using var mb = new SoftModemEnd("5550102", name + "-b", t31Log);
    using var line = new PhoneLine(ma, mb);
    line.Start();
    await using var a = new ModemFaxEndpoint(Options(name + "-a", ma));
    await using var b = new ModemFaxEndpoint(Options(name + "-b", mb));
    var done = new TaskCompletionSource<(ModemCallInfo, ModemReceiveResult)>(TaskCreationOptions.RunContinuationsAsynchronously);
    b.IncomingFaxCompleted += (i, r) => done.TrySetResult((i, r));
    await a.StartAsync(); await b.StartAsync();
    var s = await a.SendFaxAsync("line1", "5550102", tx, localIdent: "SENDER A");
    var (info, res) = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    if (!s.Success || s.Pages != Pages) return $"send: {s.Reason}, {s.Pages} pages";
    if (!res.Success || res.Pages != Pages) return $"receive: {res.ResultText}, {res.Pages} pages";
    if (res.RemoteIdent != "SENDER A" || info.CallerNumber != "5550101") return $"remote '{res.RemoteIdent}', caller {info.CallerNumber}";
    Console.WriteLine($"      {name}: {res.Pages} pages at {res.BitRate} bps, ECM {res.Ecm}, call {s.Duration.TotalSeconds:F0}s");
    return ComparePages(res.TiffPath);
}

async Task<string?> DialFailure(string name, string number, string expected)
{
    using var modem = new SoftModemEnd("5550101", name, t31Log);
    using var line = new PhoneLine(modem);
    line.Start();
    await using var ep = new ModemFaxEndpoint(Options(name, modem));
    await ep.StartAsync();
    var r = await ep.SendFaxAsync("line1", number, tx);
    if (r.Success || !r.Retryable || r.DialResult != expected) return $"expected retryable {expected}, got {r.DialResult} '{r.Reason}' retryable={r.Retryable}";
    // The line must be usable again afterwards.
    var again = await ep.SendFaxAsync("line1", number, tx);
    return again.DialResult == expected ? null : $"second attempt: {again.DialResult} {again.Reason}";
}

Task<string?> Probe(string name)
{
    using var modem = new SoftModemEnd("5550101", name, t31Log);
    using var line = new PhoneLine(modem);
    line.Start();
    var p = ModemDiscovery.Probe(modem.Port, verbose ? s => Console.WriteLine($"  [{name}] {s}") : null);
    if (!p.Responds) return Task.FromResult<string?>("no response: " + p.Error);
    if (!p.SupportsClass1) return Task.FromResult<string?>("Class 1 not reported: " + string.Join(",", p.FaxClasses));
    if (!p.Class1Modulations.Contains(146) || p.CallerIdCommand is null)
        return Task.FromResult<string?>($"modulations {string.Join(",", p.Class1Modulations)}, caller ID {p.CallerIdCommand}");
    Console.WriteLine($"      probe: {string.Join(" / ", p.Identity)}; classes {string.Join(",", p.FaxClasses)}; caller ID via {p.CallerIdCommand}");
    return Task.FromResult<string?>(null);
}


// Software HDLC used for ECM over +FTM/+FRM: random frames (with runs of 1s to exercise bit stuffing) must come back
// intact, and a corrupted frame must fail its FCS.
string? HdlcRoundTrip()
{
    var rng = new Random(7);
    var sent = new List<byte[]>();
    var got = new List<(byte[] F, bool Ok)>();
    var enc = new HdlcEncoder();
    var dec = new HdlcDecoder((f, ok) => got.Add((f, ok)));
    enc.Flags(10);
    for (int i = 0; i < 200; i++)
    {
        var f = new byte[3 + rng.Next(260)];
        rng.NextBytes(f);
        if (i % 3 == 0) Array.Fill(f, (byte)0xFF, 3, f.Length - 3);
        sent.Add(f);
        enc.Frame(f);
        if (i % 7 == 0) enc.Flags(rng.Next(4));
        dec.Put(enc.Take());
    }
    enc.Flags(2);
    dec.Put(enc.Take());
    if (got.Count != sent.Count) return $"decoded {got.Count}/{sent.Count} frames";
    for (int i = 0; i < sent.Count; i++)
        if (!got[i].Ok || !got[i].F.AsSpan().SequenceEqual(sent[i])) return $"frame {i} differs (ok={got[i].Ok})";
    got.Clear();
    enc.Frame([0xFF, 0x03, 0x06, 0x00, 0x12, 0x34]);
    var bytes = enc.Take();
    bytes[3] ^= 0x10;
    dec.Put(bytes);
    enc.Flags(2);
    dec.Put(enc.Take());
    return got.Count == 1 && !got[0].Ok ? null : $"corrupted frame: {got.Count} frames, ok={(got.Count > 0 && got[0].Ok)}";
}