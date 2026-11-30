using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FaxRouter.WinFax;

/// <summary>Whether the Windows fax service and its Extended COM API (fxscomex.dll, FaxComEx.*) are present.</summary>
public static class WinFaxAvailability
{
    /// <summary>Null when usable; otherwise the problem and how to fix it on this kind of Windows.</summary>
    public static WinFaxUnavailableException? Check()
    {
        if (!OperatingSystem.IsWindows()) return new("The Windows fax service only exists on Windows.", "");
        bool server = IsServer();
        string remedy = server
            ? "Install the Fax Server role (Server Manager > Add Roles and Features > Fax Server; it needs the Desktop Experience, not Server Core)."
            : "Install the \"Windows Fax and Scan\" optional feature (Settings > System > Optional features, or as administrator: DISM /Online /Add-Capability /CapabilityName:Print.Fax.Scan~~~~0.0.1.0). It is not preinstalled after Windows 11 22H2.";
        using (var svc = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Fax"))
        {
            if (svc is null) return new("The Fax service is not installed.", remedy);
            if (svc.GetValue("Start") is int start && start == 4)
                return new("The Fax service is disabled.", "Set the Fax service's startup type to Manual or Automatic (services.msc).");
        }
        if (Type.GetTypeFromProgID("FaxComEx.FaxServer") is null)
            return new("The fax Extended COM API (FaxComEx.FaxServer, fxscomex.dll) is not registered.", remedy);
        return null;
    }

    private static bool IsServer()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        return (k?.GetValue("InstallationType") as string)?.StartsWith("Server", StringComparison.OrdinalIgnoreCase) == true;
    }
}

/// <summary>
/// Sends and receives through the Windows fax service (Extended COM API, late-bound). Sends go through
/// FaxDocument.ConnectedSubmit and are followed in the outgoing queue/archive; received faxes are picked up from the
/// incoming archive (and failed receptions from the incoming queue) by polling. All COM calls run on one STA thread.
/// <para>Limits: on client Windows the service, not the caller, picks the sending device (one device by default),
/// so the <c>line</c> of <see cref="SendFaxAsync"/> is checked but cannot steer the call. The service sets the
/// outbound caller ID itself (the line), so <c>callerId</c> is ignored.</para>
/// </summary>
public sealed class WinFaxEndpoint : IAsyncDisposable
{
    // FAX_JOB_STATUS_ENUM
    private const int JobPending = 0x1, JobInProgress = 0x2, JobFailed = 0x8, JobPaused = 0x10, JobNoLine = 0x20,
        JobRetrying = 0x40, JobRetriesExceeded = 0x80, JobCompleted = 0x100, JobCanceled = 0x200, JobCanceling = 0x400;

    // FAX_JOB_EXTENDED_STATUS_ENUM, in declaration order from 0
    private static readonly string[] ExtendedNames =
    [
        "NONE", "DISCONNECTED", "INITIALIZING", "DIALING", "TRANSMITTING", "ANSWERED", "RECEIVING", "LINE_UNAVAILABLE",
        "BUSY", "NO_ANSWER", "BAD_ADDRESS", "NO_DIAL_TONE", "FATAL_ERROR", "CALL_DELAYED", "CALL_BLACKLISTED",
        "NOT_FAX_CALL", "PARTIALLY_RECEIVED", "HANDLED", "CALL_COMPLETED", "CALL_ABORTED",
    ];
    private const int ExtPartiallyReceived = 16;

    private readonly WinFaxEndpointOptions _o;
    private readonly StaWorker _sta = new();
    private readonly HashSet<string> _seenIncoming = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seenFailedIncoming = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stop = new();
    private dynamic? _server;
    private Task? _poller;
    private List<WinFaxDevice> _devices = [];

    public WinFaxEndpoint(WinFaxEndpointOptions options) => _o = options;

    /// <summary>Raised (on a thread-pool thread) for each fax the service received, or failed to receive, after start.</summary>
    public event Action<WinFaxCallInfo, WinFaxReceiveResult>? IncomingFaxCompleted;

    public IReadOnlyList<WinFaxDevice> Devices => _devices;

    private void Log(string s) => _o.Log?.Invoke("[winfax] " + s);

    /// <summary>Connect to the service, map devices to lines and start watching for received faxes. Throws
    /// <see cref="WinFaxUnavailableException"/> when the service or a mapped device is missing.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        if (WinFaxAvailability.Check() is { } problem) throw problem;
        Directory.CreateDirectory(_o.ReceiveDirectory);
        await _sta.Run(() =>
        {
            dynamic server = Activator.CreateInstance(Type.GetTypeFromProgID("FaxComEx.FaxServer")!)!;
            try { server.Connect(_o.Server ?? ""); }
            catch (COMException ex) { throw new WinFaxUnavailableException($"Could not connect to the fax service: {ex.Message}", "Check that the Fax service can start (services.msc) and that you have fax rights."); }
            _server = server;
            _devices = LoadDevices();
            if (_devices.Count == 0)
                throw new WinFaxUnavailableException("The fax service has no fax devices.", "Install a fax modem (its driver must register it with Windows) and check it appears in Windows Fax and Scan > Tools > Fax Settings.");
            foreach (var (line, dev) in _o.Lines)
                if (!_devices.Any(d => d.DeviceName.Equals(dev, StringComparison.OrdinalIgnoreCase)))
                    throw new WinFaxUnavailableException($"Line '{line}': no fax device named '{dev}'.", $"Devices: {string.Join(", ", _devices.Select(d => d.DeviceName))}.");
            if (_o.ConfigureDevices) ConfigureDevices();
            // Faxes already in the archive are not new.
            foreach (var m in IncomingMessages()) _seenIncoming.Add((string)m.Id);
            Log($"connected; devices: {string.Join(", ", _devices.Select(d => $"{d.DeviceName} (receive mode {d.ReceiveMode}, send {(d.SendEnabled ? "on" : "off")})"))}");
            return 0;
        });
        _poller = Task.Run(PollLoop);
    }

    public async Task StopAsync()
    {
        _stop.Cancel();
        if (_poller is not null) { try { await _poller; } catch (OperationCanceledException) { } }
        await _sta.Run(() => { try { _server?.Disconnect(); } catch (COMException) { } _server = null; return 0; });
        _sta.Dispose();
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>Submit <paramref name="tiffPath"/> to <paramref name="number"/> and wait for the service's result.</summary>
    public async Task<WinFaxSendResult> SendFaxAsync(string? line, string number, string tiffPath, string? callerId = null,
        string? localIdent = null, CancellationToken ct = default)
    {
        var started = Stopwatch.GetTimestamp();
        WinFaxSendResult Fail(string reason, bool retry, string? ext = null, string? job = null) =>
            new(false, retry, ext, reason, 0, null, Stopwatch.GetElapsedTime(started), job);
        if (!File.Exists(tiffPath)) return Fail($"document not found: {tiffPath}", false);
        if (line is not null && _o.Lines.Count > 0 && !_o.Lines.ContainsKey(line)) return Fail($"unknown line '{line}'", false);

        string jobId;
        try
        {
            jobId = await _sta.Run(() =>
            {
                dynamic doc = Activator.CreateInstance(Type.GetTypeFromProgID("FaxComEx.FaxDocument")!)!;
                doc.Body = Path.GetFullPath(tiffPath);
                doc.DocumentName = Path.GetFileName(tiffPath);
                doc.Recipients.Add(number);
                if (localIdent is not null) doc.Sender.TSID = localIdent;
                object ids = doc.ConnectedSubmit(_server);
                return ids switch { string[] s => s[0], object[] o => (string)o[0], _ => ids.ToString()! };
            });
        }
        catch (COMException ex) { return Fail($"submit failed: {ex.Message} (0x{ex.HResult:X8})", false); }
        Log($"submitted job {jobId} to {number}");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        cts.CancelAfter(_o.SendTimeout);
        try
        {
            while (true)
            {
                await Task.Delay(_o.PollInterval, cts.Token);
                var r = await _sta.Run(() => CheckJob(jobId, started));
                if (r is not null) return r;
            }
        }
        catch (OperationCanceledException)
        {
            await _sta.Run(() => { CancelJob(jobId); return 0; });
            return Fail(ct.IsCancellationRequested ? "cancelled" : "timed out waiting for the fax service", true, null, jobId);
        }
    }

    /// <summary>Null while the job is still going.</summary>
    private WinFaxSendResult? CheckJob(string jobId, long started)
    {
        var elapsed = Stopwatch.GetElapsedTime(started);
        dynamic? job = null;
        try { job = _server!.Folders.OutgoingQueue.GetJob(jobId); }
        catch (COMException) { }
        if (job is null)
        {
            // Gone from the queue: a sent fax is in the outgoing archive under the same id.
            try
            {
                dynamic m = _server!.Folders.OutgoingArchive.GetMessage(jobId);
                return new WinFaxSendResult(true, false, null, "OK", (int)m.Pages, Str(m.CSID), elapsed, jobId);
            }
            catch (COMException) { return new WinFaxSendResult(false, true, null, "job disappeared from the fax queue", 0, null, elapsed, jobId); }
        }
        int status = (int)job.Status & ~(JobPaused | JobNoLine);
        int extCode = (int)job.ExtendedStatusCode;
        string ext = extCode >= 0 && extCode < ExtendedNames.Length ? ExtendedNames[extCode] : extCode.ToString();
        string extText = Str(job.ExtendedStatus) ?? ext;
        if ((status & JobCompleted) != 0)
            return new WinFaxSendResult(true, false, null, "OK", (int)job.Pages, Str(job.CSID), elapsed, jobId);
        bool failed = (status & (JobFailed | JobRetriesExceeded | JobCanceled)) != 0 || ((status & JobRetrying) != 0 && !_o.LetServiceRetry);
        if (!failed) return null;
        CancelJob(jobId);
        bool retry = (status & JobCanceled) == 0 && ext is not ("BAD_ADDRESS" or "CALL_BLACKLISTED");
        return new WinFaxSendResult(false, retry, ext, $"fax service: {extText}", (int)job.CurrentPage > 0 ? (int)job.CurrentPage - 1 : 0, Str(job.CSID), elapsed, jobId);
    }

    private void CancelJob(string jobId)
    {
        try { _server?.Folders.OutgoingQueue.GetJob(jobId).Cancel(); } catch (COMException) { }
    }

    private async Task PollLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { await Task.Delay(_o.PollInterval, _stop.Token); }
            catch (OperationCanceledException) { return; }
            try
            {
                var found = await _sta.Run(PollIncoming);
                foreach (var (info, result) in found)
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try { IncomingFaxCompleted?.Invoke(info, result); }
                        catch (Exception ex) { Log("IncomingFaxCompleted handler threw: " + ex.Message); }
                    });
            }
            catch (COMException ex) { Log("poll failed: " + ex.Message); }
        }
    }

    private List<(WinFaxCallInfo, WinFaxReceiveResult)> PollIncoming()
    {
        var found = new List<(WinFaxCallInfo, WinFaxReceiveResult)>();
        foreach (var m in IncomingMessages())
        {
            string id = m.Id;
            if (!_seenIncoming.Add(id)) continue;
            string device = Str(m.DeviceName) ?? "";
            var line = LineFor(device);
            if (line is null) continue;
            var file = Path.Combine(_o.ReceiveDirectory, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-winfax-{Sanitize(id)}.tif");
            m.CopyTiff(file);
            DateTime start = m.TransmissionStart, end = m.TransmissionEnd;
            var info = new WinFaxCallInfo(line, device, Str(m.CallerId), Str(m.TSID), id, start);
            found.Add((info, new WinFaxReceiveResult(true, false, (int)m.Pages, "OK", Str(m.TSID), end - start, file)));
            if (_o.DeleteFromArchive) { try { m.Delete(); } catch (COMException ex) { Log($"could not delete {id}: {ex.Message}"); } }
        }
        // Receptions that failed stay in the incoming queue with a failed status.
        dynamic jobs = _server!.Folders.IncomingQueue.GetJobs();
        for (int i = 1; i <= (int)jobs.Count; i++)
        {
            dynamic j = jobs.Item(i);
            string id = j.Id;
            if (((int)j.Status & JobFailed) == 0 || !_seenFailedIncoming.Add(id)) continue;
            var line = LineFor(DeviceName((int)j.DeviceId));
            if (line is null) continue;
            bool partial = (int)j.ExtendedStatusCode == ExtPartiallyReceived;
            string? file = null;
            if (partial)
            {
                file = Path.Combine(_o.ReceiveDirectory, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-winfax-{Sanitize(id)}-partial.tif");
                try { j.CopyTiff(file); } catch (COMException) { file = null; }
            }
            var info = new WinFaxCallInfo(line, DeviceName((int)j.DeviceId), Str(j.CallerId), Str(j.TSID), id, (DateTime)j.TransmissionStart);
            found.Add((info, new WinFaxReceiveResult(false, partial, Math.Max(0, (int)j.CurrentPage - 1), $"fax service: {Str(j.ExtendedStatus) ?? "failed"}", Str(j.TSID), TimeSpan.Zero, file)));
        }
        return found;
    }

    private IEnumerable<dynamic> IncomingMessages()
    {
        dynamic it = _server!.Folders.IncomingArchive.GetMessages(100);
        it.MoveFirst();
        while (!(bool)it.AtEOF)
        {
            yield return it.Message;
            it.MoveNext();
        }
    }

    private List<WinFaxDevice> LoadDevices()
    {
        var list = new List<WinFaxDevice>();
        dynamic devs = _server!.GetDevices();
        for (int i = 1; i <= (int)devs.Count; i++)
        {
            dynamic d = devs.Item(i);
            string name = d.DeviceName;
            list.Add(new WinFaxDevice((int)d.Id, name, Str(d.ProviderUniqueName), (int)d.ReceiveMode, (bool)d.SendEnabled, null));
        }
        return list.Select(d => d with { Line = LineFor(d.DeviceName) }).ToList();
    }

    private void ConfigureDevices()
    {
        dynamic devs = _server!.GetDevices();
        for (int i = 1; i <= (int)devs.Count; i++)
        {
            dynamic d = devs.Item(i);
            if (LineFor((string)d.DeviceName) is null) continue;
            d.ReceiveMode = 1; // fdrmAUTO_ANSWER
            d.RingsBeforeAnswer = _o.RingsBeforeAnswer;
            d.SendEnabled = true;
            try { d.Save(); }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
            {
                throw new WinFaxUnavailableException($"Could not configure fax device '{(string)d.DeviceName}': {ex.Message}", "Configuring devices needs the fax 'manage configuration' right; run elevated or set ConfigureDevices = false and configure the device in Fax Settings.");
            }
        }
        _devices = LoadDevices();
    }

    private string DeviceName(int id) => _devices.FirstOrDefault(d => d.Id == id)?.DeviceName ?? id.ToString();

    private string? LineFor(string device) => _o.Lines.Count == 0
        ? device
        : _o.Lines.FirstOrDefault(kv => kv.Value.Equals(device, StringComparison.OrdinalIgnoreCase)).Key;

    private static string? Str(object? v) => v is string s && s.Trim().Length > 0 ? s.Trim() : null;
    private static string Sanitize(string s) => new(s.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
}

/// <summary>A single STA thread for COM calls.</summary>
internal sealed class StaWorker : IDisposable
{
    private readonly BlockingCollection<Action> _q = new();
    private readonly Thread _t;

    public StaWorker()
    {
        _t = new Thread(() => { foreach (var a in _q.GetConsumingEnumerable()) a(); }) { IsBackground = true, Name = "winfax COM" };
        _t.SetApartmentState(ApartmentState.STA);
        _t.Start();
    }

    public Task<T> Run<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try { _q.Add(() => { try { tcs.SetResult(f()); } catch (Exception ex) { tcs.SetException(ex); } }); }
        catch (InvalidOperationException) { tcs.SetException(new ObjectDisposedException(nameof(WinFaxEndpoint))); }
        return tcs.Task;
    }

    public void Dispose() { _q.CompleteAdding(); _t.Join(TimeSpan.FromSeconds(5)); }
}
