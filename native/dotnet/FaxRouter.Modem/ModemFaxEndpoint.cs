using System.Collections.Concurrent;
using System.Diagnostics;
using SpanDsp.Interop;

namespace FaxRouter.Modem;

/// <summary>
/// Sends and receives faxes through fax modems on serial ports (Class 1). Each line runs on its own thread and
/// handles one call at a time: a send while the line is ringing or in a call fails at once with a retryable
/// "LINE BUSY" result. There is no queueing, routing or retry here.
/// </summary>
public sealed class ModemFaxEndpoint : IAsyncDisposable
{
    private readonly ModemFaxEndpointOptions _o;
    private readonly Dictionary<string, ModemLine> _lines;
    private readonly CancellationTokenSource _stop = new();

    public ModemFaxEndpoint(ModemFaxEndpointOptions options)
    {
        _o = options;
        _lines = options.Lines.ToDictionary(l => l.Name, l => new ModemLine(l, options, Raise, _stop.Token), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Raised (on a thread-pool thread) after each answered call, successful or not.</summary>
    public event Action<ModemCallInfo, ModemReceiveResult>? IncomingFaxCompleted;

    /// <summary>Open and initialise every line. Throws <see cref="ModemException"/> if a modem does not respond,
    /// rejects an init command or does not support Class 1.</summary>
    public Task StartAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        Directory.CreateDirectory(_o.ReceiveDirectory);
        try { foreach (var l in _lines.Values) { ct.ThrowIfCancellationRequested(); l.Open(); } }
        catch { foreach (var l in _lines.Values) l.Dispose(); throw; }
    }, ct);

    public Task StopAsync()
    {
        _stop.Cancel();
        return Task.Run(() => { foreach (var l in _lines.Values) l.Dispose(); });
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    public IReadOnlyList<ModemLineStatus> Lines => _lines.Values.Select(l => l.Status).ToList();

    /// <summary>Dial <paramref name="number"/> on <paramref name="line"/> and send <paramref name="tiffPath"/>.
    /// <paramref name="callerId"/> is ignored: on an analog line the caller ID is set by the line, not the modem.</summary>
    public Task<ModemSendResult> SendFaxAsync(string line, string number, string tiffPath, string? callerId = null,
        string? localIdent = null, CancellationToken ct = default)
    {
        if (!_lines.TryGetValue(line, out var l))
            return Task.FromResult(new ModemSendResult(false, false, null, $"unknown line '{line}'", 0, null, null, TimeSpan.Zero));
        return l.Send(number, tiffPath, localIdent ?? _o.LocalIdent, ct);
    }

    private void Raise(ModemCallInfo info, ModemReceiveResult result) =>
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { IncomingFaxCompleted?.Invoke(info, result); }
            catch (Exception ex) { _o.Log?.Invoke($"IncomingFaxCompleted handler threw: {ex.Message}"); }
        });
}

/// <summary>One modem: initialisation, ring/caller-ID handling, answering and dialling.</summary>
internal sealed class ModemLine : IDisposable
{
    private const int Idle = 0, Incoming = 1, Outgoing = 2;

    private readonly ModemLineOptions _o;
    private readonly ModemFaxEndpointOptions _e;
    private readonly Action<ModemCallInfo, ModemReceiveResult> _received;
    private readonly CancellationToken _stopping;
    private readonly ConcurrentQueue<SendJob> _jobs = new();
    private IModemPort? _port;
    private AtChannel _at = null!;
    private Thread? _thread;
    private int _state;
    private T30Modems _modems = T30Modems.V27ter | T30Modems.V29 | T30Modems.V17;
    private List<int> _modulations = [];
    private string? _identity, _cidCommand;

    // Ring state
    private int _rings;
    private long _lastRing;
    private readonly Dictionary<string, string> _cid = new(StringComparer.OrdinalIgnoreCase);

    private sealed record SendJob(string Number, string Tiff, string Ident, CancellationToken Ct, TaskCompletionSource<ModemSendResult> Done);

    public ModemLine(ModemLineOptions o, ModemFaxEndpointOptions e, Action<ModemCallInfo, ModemReceiveResult> received, CancellationToken stopping)
    {
        _o = o; _e = e; _received = received; _stopping = stopping;
    }

    public ModemLineStatus Status => new(_o.Name, _port?.Name ?? _o.PortName, _identity, _modulations, _cidCommand, Volatile.Read(ref _state) != Idle);

    private void Log(string s) => _e.Log?.Invoke($"[{_o.Name}] {s}");

    public void Open()
    {
        _port = _o.PortFactory?.Invoke() ?? new SerialModemPort(_o.PortName, _o.BaudRate, _o.HardwareFlowControl);
        _at = new AtChannel(_port, _e.Log is null ? null : Log);
        if (!ModemDiscovery.Wake(_at)) throw new ModemException($"{_port.Name}: no response to AT");
        foreach (var c in _o.InitCommands) _at.Require(c, TimeSpan.FromSeconds(10));
        if (_o.FlowControlCommand is not null && _at.Command(_o.FlowControlCommand, TimeSpan.FromSeconds(3)) != "OK")
            Log($"warning: '{_o.FlowControlCommand}' rejected; check the modem's flow control setting");
        var classes = ModemDiscovery.FaxClasses(_at);
        if (!classes.Contains("1"))
            throw new ModemException($"{_port.Name}: modem does not support fax Class 1 (+FCLASS=? gave {(classes.Count == 0 ? "nothing" : string.Join(",", classes))})");
        _at.Require("AT+FCLASS=1");
        _modulations = ModemDiscovery.Class1Modulations(_at);
        _modems = ModemsFrom(_modulations, _o.MaxBitRate);
        _identity = string.Join(" / ", ModemDiscovery.Identify(_at));
        _cidCommand = ModemDiscovery.EnableCallerId(_at, _o.CallerIdCommands);
        Log($"ready: {_identity}; Class 1 modulations {string.Join(",", _modulations)}; caller ID {(_cidCommand ?? "off")}");
        _thread = new Thread(Loop) { IsBackground = true, Name = $"modem {_o.Name}" };
        _thread.Start();
    }

    /// <summary>Map +FTM=? codes to the modems T.30 may use, capped at <paramref name="maxRate"/>.</summary>
    internal static T30Modems ModemsFrom(IReadOnlyList<int> mods, int maxRate)
    {
        if (mods.Count == 0) return T30Modems.V27ter | T30Modems.V29;
        T30Modems m = 0;
        if (mods.Any(x => x is 24 or 48)) m |= T30Modems.V27ter;
        if (mods.Any(x => x is 72 or 96) && maxRate >= 7200) m |= T30Modems.V29;
        if (mods.Any(x => x is 145 or 146 or 121 or 122) && maxRate >= 12000) m |= T30Modems.V17;
        return m == 0 ? T30Modems.V27ter : m;
    }

    public Task<ModemSendResult> Send(string number, string tiff, string ident, CancellationToken ct)
    {
        static ModemSendResult Fail(string reason, bool retry, string? dial = null) => new(false, retry, dial, reason, 0, null, null, TimeSpan.Zero);
        if (!File.Exists(tiff)) return Task.FromResult(Fail($"document not found: {tiff}", false));
        var dial = new string(number.Where(c => char.IsDigit(c) || c is '*' or '#' or ',' or 'W' or 'w' or 'P' or 'p' or 'T' or 't').ToArray());
        if (dial.Length == 0) return Task.FromResult(Fail($"invalid number '{number}'", false));
        if (_thread is null) return Task.FromResult(Fail("line not started", true));
        if (Interlocked.CompareExchange(ref _state, Outgoing, Idle) != Idle) return Task.FromResult(Fail("line in use", true, "LINE BUSY"));
        var job = new SendJob(dial, tiff, ident, ct, new TaskCompletionSource<ModemSendResult>(TaskCreationOptions.RunContinuationsAsynchronously));
        _jobs.Enqueue(job);
        return job.Done.Task;
    }

    private void Loop()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                if (_jobs.TryDequeue(out var job))
                {
                    try { job.Done.TrySetResult(RunSend(job)); }
                    catch (Exception ex) { job.Done.TrySetResult(new(false, true, null, "modem error: " + ex.Message, 0, null, null, TimeSpan.Zero)); }
                    finally { ResetRing(); Volatile.Write(ref _state, Idle); }
                    continue;
                }
                var line = _at.ReadLine(TimeSpan.FromMilliseconds(200));
                if (line is null)
                {
                    if (_rings > 0 && Stopwatch.GetElapsedTime(_lastRing) > TimeSpan.FromSeconds(10))
                    {
                        Log($"caller gave up after {_rings} ring(s)");
                        ResetRing();
                        Interlocked.CompareExchange(ref _state, Idle, Incoming);
                    }
                    continue;
                }
                if (line.StartsWith("RING", StringComparison.Ordinal))
                {
                    if (Interlocked.CompareExchange(ref _state, Incoming, Idle) == Outgoing) continue;
                    _rings++;
                    _lastRing = Stopwatch.GetTimestamp();
                    if (_o.AnswerIncoming && _rings >= Math.Max(1, _o.RingsBeforeAnswer))
                    {
                        try { RunReceive(); }
                        finally { ResetRing(); Volatile.Write(ref _state, Idle); }
                    }
                    continue;
                }
                ParseCallerId(line);
            }
            catch (Exception ex) when (!_stopping.IsCancellationRequested)
            {
                Log("line error: " + ex.Message);
                Thread.Sleep(1000);
            }
            catch (Exception) { break; }
        }
    }

    private void ResetRing() { _rings = 0; _cid.Clear(); }

    /// <summary>Caller ID report lines: "NMBR = 5550199", "NAME=...", "DATE = 1129", "TIME = 1830", ...</summary>
    private void ParseCallerId(string line)
    {
        int eq = line.IndexOf('=');
        if (eq <= 0) return;
        var key = line[..eq].Trim();
        if (key.Length is 0 or > 12 || !key.All(c => char.IsLetterOrDigit(c) || c == '_')) return;
        _cid[key] = line[(eq + 1)..].Trim();
    }

    private ModemCallInfo CallInfo()
    {
        static string? Clean(string? v) => v is null or "" or "O" or "P" or "<NONE>" ? null : v; // O = out of area, P = private
        return new ModemCallInfo(_o.Name, Clean(_cid.GetValueOrDefault("NMBR") ?? _cid.GetValueOrDefault("DDN_NMBR")),
            Clean(_cid.GetValueOrDefault("NAME")), new Dictionary<string, string>(_cid), DateTimeOffset.Now);
    }

    private void RunReceive()
    {
        var info = CallInfo();
        var started = Stopwatch.GetTimestamp();
        var file = Path.Combine(_e.ReceiveDirectory, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Sanitize(_o.Name)}-{Guid.NewGuid().ToString("N")[..8]}.tif");
        Log($"answering (caller {info.CallerNumber ?? "unknown"})");
        var r = _at.Command("ATA", TimeSpan.FromSeconds(40));
        if (r != "CONNECT")
        {
            if (r is null) _at.Abort();
            Hangup();
            _received(info, new ModemReceiveResult(false, false, 0, -1, $"answer failed: {r ?? "timeout"}", null, Stopwatch.GetElapsedTime(started), 0, false, file));
            return;
        }
        var call = new Class1Call(_at, _o.SwitchingCommand, _o.TransmitGapCommand);
        FaxCompletion? c;
        using (var t30 = new T30Engine(callingParty: false, call, _e.LocalIdent))
        {
            Configure(t30);
            t30.SetReceiveDocument(file);
            call.Run(t30, afterAnswer: true, afterDial: false, _e.MaxCallDuration, _stopping);
            c = t30.Result;
        }
        Hangup();
        var text = (c?.ResultText ?? "no result") + (call.LinkError is { } le ? $" (modem: {le})" : "");
        int pages = c?.PagesTransferred ?? 0;
        Log($"receive finished: {text}, {pages} page(s)");
        _received(info, new ModemReceiveResult(c?.Success == true, c?.Success != true && pages > 0, pages, c?.ResultCode ?? -1, text,
            c?.RemoteIdent, Stopwatch.GetElapsedTime(started), c?.BitRate ?? 0, c?.Ecm ?? false, file));
    }

    private ModemSendResult RunSend(SendJob job)
    {
        var started = Stopwatch.GetTimestamp();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping, job.Ct);
        var r = _at.Command(_o.DialPrefix + job.Number + _o.DialSuffix, _o.DialTimeout);
        if (r != "CONNECT")
        {
            if (r is null) _at.Abort();
            Hangup();
            var dial = r ?? "NO RESPONSE";
            bool retry = dial is "BUSY" or "NO ANSWER" or "NO CARRIER" or "NO DIALTONE" or "NO DIAL TONE" or "DELAYED" or "NO RESPONSE";
            Log($"dial failed: {dial}");
            return new ModemSendResult(false, retry, dial, $"dial failed: {dial}", 0, null, null, Stopwatch.GetElapsedTime(started));
        }
        var call = new Class1Call(_at, _o.SwitchingCommand, _o.TransmitGapCommand);
        FaxCompletion? c;
        using (var t30 = new T30Engine(callingParty: true, call, job.Ident))
        {
            Configure(t30);
            t30.SetTransmitDocument(job.Tiff);
            call.Run(t30, afterAnswer: false, afterDial: true, _e.MaxCallDuration, cts.Token);
            c = t30.Result;
        }
        Hangup();
        var text = (c?.ResultText ?? "no result") + (call.LinkError is { } le ? $" (modem: {le})" : "");
        Log($"send finished: {text}, {c?.PagesTransferred ?? 0} page(s)");
        return new ModemSendResult(c?.Success == true, c is null ? true : c.Retryable || call.LinkError is not null, null, text,
            c?.PagesTransferred ?? 0, c?.ResultCode, c?.RemoteIdent, Stopwatch.GetElapsedTime(started));
    }

    private void Configure(T30Engine t30)
    {
        t30.SetEcm(_e.Ecm);
        t30.SetSupportedModems(_modems);
        t30.SetSupportedCompressions(FaxCompression.T4_1D | FaxCompression.T4_2D | FaxCompression.T6);
        if (_e.SpanDspLogLevel != 0) t30.SetLogLevel(_e.SpanDspLogLevel);
    }

    private void Hangup()
    {
        if (_at.Command("ATH0", TimeSpan.FromSeconds(10)) != "OK")
        {
            _at.Abort();
            _at.Command("ATH0", TimeSpan.FromSeconds(5));
        }
        // Some modems drop back to data mode or forget caller ID after a call.
        _at.Command("AT+FCLASS=1", TimeSpan.FromSeconds(3));
        if (_cidCommand is not null) _at.Command(_cidCommand, TimeSpan.FromSeconds(3));
    }

    private static string Sanitize(string s) => new(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());

    public void Dispose()
    {
        _thread?.Join(TimeSpan.FromSeconds(5));
        while (_jobs.TryDequeue(out var j)) j.Done.TrySetResult(new(false, true, null, "endpoint stopped", 0, null, null, TimeSpan.Zero));
        try { if (_port is not null && _thread is not null) _at.Command("ATH0", TimeSpan.FromSeconds(2)); } catch { }
        _port?.Dispose();
        _port = null;
    }
}
