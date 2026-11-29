using System.Net;
using System.Net.Sockets;
using SpanDsp.Interop;

namespace FaxRouter.Sip;

/// <summary>
/// A SIP (UDP) fax endpoint for static peering with fax gateways. Receives faxes (raising
/// <see cref="IncomingFaxCompleted"/>) and sends them (<see cref="SendFaxAsync"/>), over G.711 audio or T.38/UDPTL,
/// including the G.711-then-re-INVITE-to-T.38 flow. Transport only: no routing, queueing or retry policy.
/// </summary>
public sealed partial class FaxEndpoint : IAsyncDisposable
{
    private const string Allow = "INVITE, ACK, BYE, CANCEL, OPTIONS";
    private const string UserAgent = "FaxRouter";
    private readonly FaxEndpointOptions _o;
    private readonly object _lock = new();
    private readonly Dictionary<string, Call> _calls = new();
    private readonly Dictionary<string, ClientTx> _clientTx = new();
    private readonly Dictionary<string, (byte[] Bytes, IPEndPoint Dest, DateTime Expires)> _serverTx = new();
    private readonly HashSet<int> _usedPorts = new();
    private Socket? _sip;
    private CancellationTokenSource? _cts;
    private Task? _rxLoop, _timerLoop;
    private IPAddress _adv = IPAddress.Loopback;

    public FaxEndpoint(FaxEndpointOptions options) => _o = options;

    /// <summary>Raised when an inbound fax call ends (successfully or not), on a thread-pool thread.</summary>
    public event Action<InboundCallInfo, ReceiveResult>? IncomingFaxCompleted;

    public IPEndPoint LocalEndPoint => (IPEndPoint)(_sip?.LocalEndPoint ?? _o.Listen);
    public int ActiveCalls { get { lock (_lock) return _calls.Values.Count(c => !c.Ended); } }

    public Task StartAsync(CancellationToken ct = default)
    {
        if (_sip is not null) throw new InvalidOperationException("Already started");
        _adv = _o.AdvertisedAddress ?? (_o.Listen.Address.Equals(IPAddress.Any) || _o.Listen.Address.Equals(IPAddress.IPv6Any)
            ? throw new InvalidOperationException("AdvertisedAddress is required when listening on a wildcard address")
            : _o.Listen.Address);
        Directory.CreateDirectory(_o.ReceiveDirectory);
        _sip = new Socket(_o.Listen.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows()) _sip.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, [0, 0, 0, 0], null);
        _sip.Bind(_o.Listen);
        _cts = new CancellationTokenSource();
        _rxLoop = Task.Run(() => ReceiveLoop(_cts.Token));
        _timerLoop = Task.Run(() => TimerLoop(_cts.Token));
        Log($"listening on {LocalEndPoint}, media {_o.MediaPortMin}-{_o.MediaPortMax}, {_o.Peers.Count} peers");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        List<Call> active;
        lock (_lock) active = _calls.Values.Where(c => !c.Ended).ToList();
        foreach (var c in active) Hangup(c, "endpoint stopping");
        var until = DateTime.UtcNow.AddSeconds(5);
        while (ActiveCalls > 0 && DateTime.UtcNow < until && !ct.IsCancellationRequested) await Task.Delay(50, CancellationToken.None);
        _cts?.Cancel();
        _sip?.Dispose();
        try { await Task.WhenAll(_rxLoop ?? Task.CompletedTask, _timerLoop ?? Task.CompletedTask); } catch { }
        _sip = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private void Log(string s) => _o.Log?.Invoke(s);

    // ------------------------------------------------------------------ transport

    private async Task ReceiveLoop(CancellationToken ct)
    {
        var buf = new byte[65535];
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try { r = await _sip!.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }
            var src = (IPEndPoint)r.RemoteEndPoint;
            var msg = SipMessage.Parse(buf.AsSpan(0, r.ReceivedBytes));
            if (msg is null) continue;
            try
            {
                lock (_lock) { if (msg.IsRequest) OnRequest(msg, src); else OnResponse(msg); }
            }
            catch (Exception ex) { Log($"error handling {msg}: {ex.Message}"); }
        }
    }

    private void SendRaw(byte[] bytes, IPEndPoint dest)
    {
        try { _sip?.SendTo(bytes, dest); } catch (Exception ex) { Log($"send to {dest} failed: {ex.Message}"); }
    }

    private async Task TimerLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(25, ct); } catch { break; }
            var now = DateTime.UtcNow;
            lock (_lock)
            {
                foreach (var tx in _clientTx.Values.ToList()) tx.OnTimer(this, now);
                foreach (var k in _serverTx.Where(kv => kv.Value.Expires < now).Select(kv => kv.Key).ToList()) _serverTx.Remove(k);
                foreach (var c in _calls.Values.ToList())
                {
                    if (c.PendingAck is { } p && now >= p.Next)
                    {
                        if (now >= p.Deadline) { c.PendingAck = null; Log($"{c.Id}: no ACK for INVITE response"); if (p.IsSuccess) Hangup(c, "no ACK"); }
                        else { SendRaw(p.Bytes, p.Dest); c.PendingAck = p with { Next = now + p.Interval, Interval = Min(p.Interval * 2, _o.T2) }; }
                    }
                    if (c.Ended && now > c.EndedAt + TimeSpan.FromSeconds(32)) _calls.Remove(c.CallId);
                }
            }
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
    private static string NewTag() => Convert.ToHexString(Guid.NewGuid().ToByteArray(), 0, 6).ToLowerInvariant();
    private static string NewBranch() => "z9hG4bK" + Convert.ToHexString(Guid.NewGuid().ToByteArray(), 0, 10).ToLowerInvariant();
    private string HostPort => _adv.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{_adv}]:{LocalEndPoint.Port}" : $"{_adv}:{LocalEndPoint.Port}";
    private string Contact => $"<sip:faxrouter@{HostPort}>";

    // ------------------------------------------------------------------ client transactions

    private sealed class ClientTx
    {
        public required string Key;
        public required SipMessage Request;
        public required byte[] Bytes;
        public required IPEndPoint Dest;
        public bool Invite => Request.Method == "INVITE";
        public TaskCompletionSource<SipMessage> Final = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<SipMessage>? OnProvisional;
        public DateTime Next, Deadline, RemoveAt = DateTime.MaxValue;
        public TimeSpan Interval;
        public bool GotProvisional;
        public byte[]? AckBytes;   // non-2xx INVITE: resend on retransmitted final

        public void OnTimer(FaxEndpoint ep, DateTime now)
        {
            if (Final.Task.IsCompleted) { if (now >= RemoveAt) ep._clientTx.Remove(Key); return; }
            if (now >= Deadline && !(Invite && GotProvisional))
            {
                Final.TrySetResult(new SipMessage { Status = 408, Reason = "Request Timeout (local)" });
                ep._clientTx.Remove(Key);
                return;
            }
            if (now >= Next && !(Invite && GotProvisional))
            {
                ep.SendRaw(Bytes, Dest);
                Interval = Invite ? Interval * 2 : Min(Interval * 2, ep._o.T2);
                Next = now + Interval;
            }
        }
    }

    private Task<SipMessage> SendRequest(SipMessage req, IPEndPoint dest, Action<SipMessage>? onProvisional = null)
    {
        var tx = new ClientTx
        {
            Key = req.TopViaBranch + "|" + req.CSeq.Method, Request = req, Bytes = req.ToBytes(), Dest = dest,
            OnProvisional = onProvisional, Interval = _o.T1, Next = DateTime.UtcNow + _o.T1, Deadline = DateTime.UtcNow + _o.T1 * 64,
        };
        _clientTx[tx.Key] = tx;
        SendRaw(tx.Bytes, dest);
        return tx.Final.Task;
    }

    private void OnResponse(SipMessage rsp)
    {
        var key = rsp.TopViaBranch + "|" + rsp.CSeq.Method;
        if (!_clientTx.TryGetValue(key, out var tx))
        {
            // Retransmitted 2xx to an INVITE whose transaction is gone: repeat our ACK.
            if (rsp.CSeq.Method == "INVITE" && rsp.Status is >= 200 and < 300 && _calls.TryGetValue(rsp.CallId, out var c) && c.AckBytes is { } ack)
                SendRaw(ack, c.AckDest!);
            return;
        }
        if (tx.Final.Task.IsCompleted)
        {
            if (tx.AckBytes is not null && rsp.Status >= 300) SendRaw(tx.AckBytes, tx.Dest);
            else if (rsp.Status is >= 200 and < 300 && _calls.TryGetValue(rsp.CallId, out var c2) && c2.AckBytes is { } ack2) SendRaw(ack2, c2.AckDest!);
            return;
        }
        if (rsp.Status < 200)
        {
            tx.GotProvisional = true;
            if (!tx.Invite) { tx.Interval = _o.T2; }
            tx.OnProvisional?.Invoke(rsp);
            return;
        }
        if (tx.Invite && rsp.Status >= 300)
        {
            // ACK for a non-2xx final is part of the INVITE transaction (same branch, To from the response).
            var ack = new SipMessage { Method = "ACK", RequestUri = tx.Request.RequestUri };
            ack.Add("Via", tx.Request.GetAll("Via").First());
            foreach (var r in tx.Request.GetAll("Route")) ack.Add("Route", r);
            ack.Add("Max-Forwards", "70");
            ack.Add("From", tx.Request.Get("From")!);
            ack.Add("To", rsp.Get("To")!);
            ack.Add("Call-ID", tx.Request.CallId);
            ack.Add("CSeq", $"{tx.Request.CSeq.Number} ACK");
            tx.AckBytes = ack.ToBytes();
            SendRaw(tx.AckBytes, tx.Dest);
        }
        tx.RemoveAt = DateTime.UtcNow + (tx.Invite ? TimeSpan.FromSeconds(32) : _o.T1 * 8);
        tx.Final.TrySetResult(rsp);
    }

    // ------------------------------------------------------------------ server side

    private void Respond(SipMessage req, IPEndPoint dest, int status, string reason, Call? call = null, string? body = null,
        params (string, string)[] extra)
    {
        var rsp = new SipMessage { Status = status, Reason = reason };
        foreach (var v in req.GetAll("Via")) rsp.Add("Via", v);
        if (status is >= 180 and < 300) foreach (var rr in req.GetAll("Record-Route")) rsp.Add("Record-Route", rr);
        rsp.Add("From", req.Get("From") ?? "");
        var to = req.Get("To") ?? "";
        if (status > 100 && NameAddr.Param(to, "tag") is null) to += ";tag=" + (call?.LocalTag ?? NewTag());
        rsp.Add("To", to);
        rsp.Add("Call-ID", req.CallId);
        rsp.Add("CSeq", req.Get("CSeq") ?? "");
        if (req.Method == "INVITE" && status is >= 180 and < 300) rsp.Add("Contact", Contact);
        rsp.Add("Server", UserAgent);
        foreach (var (n, v) in extra) rsp.Add(n, v);
        if (body is not null) { rsp.Add("Content-Type", "application/sdp"); rsp.Body = body; }
        var bytes = rsp.ToBytes();
        _serverTx[req.TopViaBranch + "|" + req.Method] = (bytes, dest, DateTime.UtcNow.AddSeconds(32));
        SendRaw(bytes, dest);
        if (req.Method == "INVITE" && status >= 200 && call is not null)
            call.PendingAck = new PendingResponse(bytes, dest, req.CSeq.Number, status < 300, DateTime.UtcNow + _o.T1, _o.T1 * 2, DateTime.UtcNow + _o.T1 * 64);
    }

    private void OnRequest(SipMessage req, IPEndPoint src)
    {
        if (req.Method == "ACK")
        {
            if (_calls.TryGetValue(req.CallId, out var c) && c.PendingAck is { } p && p.CSeq == req.CSeq.Number)
            {
                c.PendingAck = null;
            }
            return;
        }
        if (_serverTx.TryGetValue(req.TopViaBranch + "|" + req.Method, out var cached)) { SendRaw(cached.Bytes, cached.Dest); return; }

        var peer = _o.Peers.FirstOrDefault(p => p.Matches(src.Address));
        if (peer is null)
        {
            Log($"refused {req.Method} from {src}: not a configured peer");
            Respond(req, src, 403, "Forbidden");
            return;
        }
        switch (req.Method)
        {
            case "OPTIONS":
                Respond(req, src, 200, "OK", extra: [("Allow", Allow), ("Accept", "application/sdp")]);
                break;
            case "REGISTER":
                Respond(req, src, 405, "Method Not Allowed", extra: [("Allow", Allow)]);
                break;
            case "INVITE" when req.ToTag is null:
                OnNewInvite(req, src, peer);
                break;
            case "INVITE":
                OnReinvite(req, src);
                break;
            case "BYE":
                if (_calls.TryGetValue(req.CallId, out var bc) && !bc.Ended)
                {
                    Respond(req, src, 200, "OK", bc);
                    bc.ByeReceived = true;
                    if (bc.Media is null) EndCall(bc, "remote hangup"); else bc.Media.RemoteHangup();
                }
                else if (bc is not null) Respond(req, src, 200, "OK", bc);
                else Respond(req, src, 481, "Call/Transaction Does Not Exist");
                break;
            case "CANCEL":
                OnCancel(req, src);
                break;
            default:
                Respond(req, src, 501, "Not Implemented", extra: [("Allow", Allow)]);
                break;
        }
    }

    private void OnCancel(SipMessage req, IPEndPoint src)
    {
        if (_calls.TryGetValue(req.CallId, out var c) && c.Uas && c.Invite is { } inv && inv.TopViaBranch == req.TopViaBranch)
        {
            Respond(req, src, 200, "OK", c);
            if (!c.Answered && !c.Ended)
            {
                Respond(inv, c.Source, 487, "Request Terminated", c);
                Log($"{c.Id}: cancelled by caller");
                EndCall(c, "cancelled by caller");
            }
        }
        else Respond(req, src, 481, "Call/Transaction Does Not Exist");
    }
}
