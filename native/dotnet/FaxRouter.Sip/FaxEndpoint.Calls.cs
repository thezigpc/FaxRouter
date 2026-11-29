using System.Net;
using System.Net.Sockets;

namespace FaxRouter.Sip;

public sealed partial class FaxEndpoint
{
    private sealed record PendingResponse(byte[] Bytes, IPEndPoint Dest, int CSeq, bool IsSuccess, DateTime Next, TimeSpan Interval, DateTime Deadline);

    /// <summary>One SIP call and its dialog state. Guarded by the endpoint lock.</summary>
    private sealed class Call
    {
        public required string CallId;
        public required FaxPeer Peer;
        public required IPEndPoint Source;
        public bool Uas;
        public string LocalAddr = "", LocalTag = NewTag(), RemoteAddr = "", RemoteTarget = "";
        public string? RemoteTag;
        public List<string> RouteSet = [];
        public int LocalCseq, RemoteCseq;
        public SipMessage? Invite;              // initial INVITE (ours or theirs)
        public MediaSession? Media;
        public Sdp? LocalSdp;
        public bool Answered, Ended, ByeReceived, ByeSent, ReinvitePending, PeerReinvited, Cancelled;
        public DateTime Started = DateTime.UtcNow, AnsweredAt, EndedAt;
        public PendingResponse? PendingAck;     // UAS: final INVITE response awaiting ACK
        public byte[]? AckBytes;                // UAC: our ACK to the 2xx
        public IPEndPoint? AckDest;
        public InboundCallInfo? Info;
        public string? RxFile;
        public string EndReason = "";
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Id => CallId.Length > 8 ? CallId[..8] : CallId;
    }

    private T38Params OurT38 => new(0, _o.T38MaxBitRate, true, _o.T38MaxBuffer, _o.T38MaxDatagram,
        _o.UdptlRedundancy > 0 ? T38ErrorCorrection.Redundancy : T38ErrorCorrection.None);

    private static string StripTag(string nameAddr)
    {
        int gt = nameAddr.LastIndexOf('>');
        int i = nameAddr.IndexOf(";tag=", gt < 0 ? 0 : gt, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return nameAddr;
        int end = nameAddr.IndexOf(';', i + 1);
        return end < 0 ? nameAddr[..i] : nameAddr[..i] + nameAddr[end..];
    }

    private SipMessage NewInDialog(Call c, string method, int? cseq = null)
    {
        var m = new SipMessage { Method = method, RequestUri = c.RemoteTarget };
        m.Add("Via", $"SIP/2.0/UDP {HostPort};branch={NewBranch()};rport");
        m.Add("Max-Forwards", "70");
        foreach (var r in c.RouteSet) m.Add("Route", r);
        m.Add("From", $"{c.LocalAddr};tag={c.LocalTag}");
        m.Add("To", c.RemoteTag is null ? c.RemoteAddr : $"{c.RemoteAddr};tag={c.RemoteTag}");
        m.Add("Call-ID", c.CallId);
        m.Add("CSeq", $"{cseq ?? ++c.LocalCseq} {method}");
        if (method == "INVITE") { m.Add("Contact", Contact); m.Add("Allow", Allow); }
        m.Add("User-Agent", UserAgent);
        return m;
    }

    private IPEndPoint DestOf(Call c) =>
        (c.RouteSet.Count > 0 ? NameAddr.Resolve(NameAddr.Uri(c.RouteSet[0])) : NameAddr.Resolve(c.RemoteTarget)) ?? c.Source;

    private (Socket Socket, int Port)? AllocateMedia()
    {
        int span = (_o.MediaPortMax - _o.MediaPortMin) / 2 + 1;
        int start = Random.Shared.Next(span);
        for (int i = 0; i < span; i++)
        {
            int port = _o.MediaPortMin + ((start + i) % span) * 2;
            if (port > _o.MediaPortMax || _usedPorts.Contains(port)) continue;
            var s = new Socket(_o.Listen.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                if (OperatingSystem.IsWindows()) s.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, [0, 0, 0, 0], null);
                s.Bind(new IPEndPoint(_o.Listen.Address, port));
                _usedPorts.Add(port);
                return (s, port);
            }
            catch (SocketException) { s.Dispose(); }
        }
        return null;
    }

    private MediaSession NewMedia(Call c, Socket s, int port, string? tx, string? rx, string ident)
    {
        var m = new MediaSession(s, port, !c.Uas, tx, rx, ident, _o, msg => Log($"{c.Id}: {msg}"));
        m.Finished += _ => Task.Run(() => { lock (_lock) { if (!c.ByeReceived) SendBye(c); EndCall(c, "fax session ended"); } });
        return m;
    }

    private int? PickAudio(SdpMedia m) => _o.AudioPayloadTypes.Cast<int?>().FirstOrDefault(pt => m.Formats.Contains(pt!.Value.ToString()));

    // ------------------------------------------------------------------ inbound

    private void OnNewInvite(SipMessage req, IPEndPoint src, FaxPeer peer)
    {
        var info = BuildInfo(req, src, peer);
        var c = new Call
        {
            CallId = req.CallId, Peer = peer, Source = src, Uas = true, Invite = req, Info = info,
            RemoteTag = req.FromTag, RemoteAddr = StripTag(req.Get("From") ?? ""), LocalAddr = StripTag(req.Get("To") ?? ""),
            RemoteTarget = req.Get("Contact") is { } ct ? NameAddr.Uri(ct) : NameAddr.Uri(req.Get("From") ?? ""),
            RouteSet = req.GetAll("Record-Route").ToList(), RemoteCseq = req.CSeq.Number,
        };
        _calls[c.CallId] = c;
        Log($"{c.Id}: INVITE for '{info.DialedUser}' from {info.CallerNumber ?? "?"} via {peer.Name} ({src})");
        Respond(req, src, 100, "Trying", c);

        var offer = Sdp.Parse(req.Body);
        var t38 = _o.EnableT38 ? offer?.Media.FirstOrDefault(m => m.IsT38 && m.Port > 0) : null;
        var audio = offer?.Media.FirstOrDefault(m => m.IsAudio && m.Port > 0 && PickAudio(m) is not null);
        if (offer is null || (t38 is null && audio is null))
        {
            Respond(req, src, 488, "Not Acceptable Here", c);
            EndCall(c, offer is null ? "no SDP offer" : "no acceptable media");
            return;
        }
        var alloc = AllocateMedia();
        if (alloc is null)
        {
            Respond(req, src, 503, "Service Unavailable", c, extra: [("Retry-After", "5")]);
            EndCall(c, "no media port");
            return;
        }
        var (sock, port) = alloc.Value;
        c.RxFile = Path.Combine(_o.ReceiveDirectory, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Sanitize(c.CallId)}.tif");
        c.Media = NewMedia(c, sock, port, null, c.RxFile, _o.LocalIdent);
        var chosen = t38 ?? audio!;
        var answer = new Sdp();
        T38Params? tp = null;
        int pt = 0;
        foreach (var m in offer.Media)
        {
            if (m != chosen) { answer.Media.Add(Sdp.Rejected(m)); continue; }
            if (m.IsT38) { tp = OurT38.Answer(T38Params.FromMedia(m)); answer.Media.Add(Sdp.T38Media(port, tp)); }
            else { pt = PickAudio(m)!.Value; answer.Media.Add(Sdp.AudioMedia(port, [pt])); }
        }
        c.LocalSdp = answer;
        Respond(req, src, 180, "Ringing", c);
        var remote = offer.EndPointOf(chosen);
        _ = Task.Run(async () =>
        {
            if (_o.AnswerDelay > TimeSpan.Zero) await Task.Delay(_o.AnswerDelay);
            lock (_lock)
            {
                if (c.Ended) return;
                if (remote is null) { Respond(req, src, 488, "Not Acceptable Here", c); EndCall(c, "no media address"); return; }
                Respond(req, src, 200, "OK", c, answer.Build(_adv));
                c.Answered = true; c.AnsweredAt = DateTime.UtcNow;
                if (tp is not null) c.Media.StartT38(remote, tp);
                else { c.Media.StartAudio(remote, pt); ScheduleOwnReinvite(c); }
                Log($"{c.Id}: answered ({(tp is not null ? "T.38" : pt == 8 ? "PCMA" : "PCMU")}, media :{port})");
            }
        });
    }

    private static string Sanitize(string s) => new(s.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').Take(40).ToArray());

    private static InboundCallInfo BuildInfo(SipMessage req, IPEndPoint src, FaxPeer peer)
    {
        var from = req.Get("From") ?? "";
        var pai = req.GetAll("P-Asserted-Identity").FirstOrDefault();
        string? original = null;
        if (req.GetAll("Diversion").LastOrDefault() is { } div) original = NameAddr.User(NameAddr.Uri(div));
        else if (req.GetAll("History-Info").ToList() is { Count: > 1 } hi) original = NameAddr.User(NameAddr.Uri(hi[0]));
        return new InboundCallInfo(
            req.CallId,
            NameAddr.User(req.RequestUri ?? "") ?? NameAddr.User(NameAddr.Uri(req.Get("To") ?? "")) ?? "",
            NameAddr.User(NameAddr.Uri(req.Get("To") ?? "")),
            from,
            pai is not null ? NameAddr.User(NameAddr.Uri(pai)) : NameAddr.User(NameAddr.Uri(from)),
            (pai is not null ? NameAddr.Display(pai) : null) ?? NameAddr.Display(from),
            original,
            src,
            peer.Name);
    }

    private void OnReinvite(SipMessage req, IPEndPoint src)
    {
        if (!_calls.TryGetValue(req.CallId, out var c) || c.Ended || c.Media is null) { Respond(req, src, 481, "Call/Transaction Does Not Exist"); return; }
        if (req.CSeq.Number <= c.RemoteCseq) { Respond(req, src, 500, "Server Internal Error", c, extra: [("Retry-After", "1")]); return; }
        c.RemoteCseq = req.CSeq.Number;
        if (c.ReinvitePending) { Respond(req, src, 491, "Request Pending", c); return; }
        if (req.Get("Contact") is { } contact) c.RemoteTarget = NameAddr.Uri(contact);
        var offer = Sdp.Parse(req.Body);
        if (offer is null) { Respond(req, src, 488, "Not Acceptable Here", c); return; }
        var t38 = offer.Media.FirstOrDefault(m => m.IsT38 && m.Port > 0);
        var answer = new Sdp { SessionId = c.LocalSdp?.SessionId ?? 1, Version = (c.LocalSdp?.Version ?? 1) + 1 };
        if (t38 is not null)
        {
            if (!_o.EnableT38) { Respond(req, src, 488, "Not Acceptable Here", c); Log($"{c.Id}: declined T.38 re-INVITE (T.38 disabled)"); return; }
            var tp = OurT38.Answer(T38Params.FromMedia(t38));
            foreach (var m in offer.Media) answer.Media.Add(m == t38 ? Sdp.T38Media(c.Media.Port, tp) : Sdp.Rejected(m));
            c.LocalSdp = answer;
            c.PeerReinvited = true;
            Respond(req, src, 200, "OK", c, answer.Build(_adv));
            if (offer.EndPointOf(t38) is { } ep) c.Media.SwitchToT38(ep, tp);
            Log($"{c.Id}: accepted T.38 re-INVITE from peer");
            return;
        }
        var audio = offer.Media.FirstOrDefault(m => m.IsAudio && m.Port > 0 && PickAudio(m) is not null);
        if (audio is null || c.Media.IsT38) { Respond(req, src, 488, "Not Acceptable Here", c); return; }
        foreach (var m in offer.Media) answer.Media.Add(m == audio ? Sdp.AudioMedia(c.Media.Port, [PickAudio(m)!.Value]) : Sdp.Rejected(m));
        c.LocalSdp = answer;
        Respond(req, src, 200, "OK", c, answer.Build(_adv)); // session refresh / hold: keep the audio fax running
    }

    private void ScheduleOwnReinvite(Call c)
    {
        if (!_o.EnableT38 || _o.T38ReinviteAfter is not { } after) return;
        _ = Task.Run(async () => { await Task.Delay(after); await SendT38Reinvite(c, retry: true); });
    }

    private async Task SendT38Reinvite(Call c, bool retry)
    {
        Task<SipMessage> t;
        SipMessage req;
        lock (_lock)
        {
            if (c.Ended || c.Media is null || c.Media.IsT38 || c.PeerReinvited || c.ReinvitePending || c.ByeSent) return;
            c.ReinvitePending = true;
            var sdp = new Sdp { SessionId = c.LocalSdp?.SessionId ?? 1, Version = (c.LocalSdp?.Version ?? 1) + 1 };
            sdp.Media.Add(Sdp.T38Media(c.Media.Port, OurT38));
            c.LocalSdp = sdp;
            req = NewInDialog(c, "INVITE");
            req.Add("Content-Type", "application/sdp");
            req.Body = sdp.Build(_adv);
            Log($"{c.Id}: no T.38 re-INVITE from peer, sending ours");
            t = SendRequest(req, DestOf(c));
        }
        var rsp = await t;
        lock (_lock)
        {
            c.ReinvitePending = false;
            if (rsp.Status is >= 200 and < 300)
            {
                var ack = NewInDialog(c, "ACK", req.CSeq.Number);
                c.AckBytes = ack.ToBytes(); c.AckDest = DestOf(c);
                SendRaw(c.AckBytes, c.AckDest);
                if (rsp.Get("Contact") is { } contact) c.RemoteTarget = NameAddr.Uri(contact);
                var ans = Sdp.Parse(rsp.Body);
                var m = ans?.Media.FirstOrDefault(x => x.IsT38 && x.Port > 0);
                if (m is not null && ans!.EndPointOf(m) is { } ep && !c.Ended) c.Media!.SwitchToT38(ep, T38Params.FromMedia(m) with { MaxBitRate = Math.Min(_o.T38MaxBitRate, T38Params.FromMedia(m).MaxBitRate) });
                else Log($"{c.Id}: re-INVITE answered without T.38; staying on audio");
                return;
            }
            Log($"{c.Id}: T.38 re-INVITE rejected ({rsp.Status} {rsp.Reason}); staying on audio");
        }
        if (rsp.Status == 491 && retry)
        {
            await Task.Delay(Random.Shared.Next(500, 1500));
            await SendT38Reinvite(c, retry: false);
        }
    }

    // ------------------------------------------------------------------ outbound

    /// <summary>
    /// Place a fax call to <paramref name="peerName"/>: INVITE sip:<paramref name="dialUser"/>@peer, then send
    /// <paramref name="tiffPath"/> (TIFF-F). Completes when the call has ended.
    /// </summary>
    public async Task<SendResult> SendFaxAsync(string peerName, string dialUser, string tiffPath,
        string? callerId = null, string? localIdent = null, CancellationToken ct = default)
    {
        var peer = _o.Peers.FirstOrDefault(p => p.Name.Equals(peerName, StringComparison.OrdinalIgnoreCase))
                   ?? throw new ArgumentException($"Unknown peer '{peerName}'", nameof(peerName));
        if (!File.Exists(tiffPath)) throw new FileNotFoundException("Fax document not found", tiffPath);
        var dest = new IPEndPoint(peer.Address, peer.Port);
        var host = peer.Host ?? (peer.Address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{peer.Address}]" : peer.Address.ToString());
        Call c;
        Task<SipMessage> inviteTask;
        var started = DateTime.UtcNow;
        lock (_lock)
        {
            if (_sip is null) throw new InvalidOperationException("Endpoint not started");
            var alloc = AllocateMedia();
            if (alloc is null) return new SendResult(false, true, null, "no free media port", 0, null, null, TimeSpan.Zero, false);
            var (sock, port) = alloc.Value;
            c = new Call
            {
                CallId = $"{NewTag()}{NewTag()}@{_adv}", Peer = peer, Source = dest,
                LocalAddr = callerId is not null ? $"\"{callerId}\" <sip:{Uri.EscapeDataString(callerId)}@{HostPort}>" : $"<sip:faxrouter@{HostPort}>",
                RemoteAddr = $"<sip:{dialUser}@{host}:{peer.Port}>", RemoteTarget = $"sip:{dialUser}@{host}:{peer.Port}",
            };
            c.Media = NewMedia(c, sock, port, tiffPath, null, localIdent ?? callerId ?? _o.LocalIdent);
            var offer = new Sdp();
            offer.Media.Add(_o.EnableT38 && _o.OfferT38Initially ? Sdp.T38Media(port, OurT38) : Sdp.AudioMedia(port, _o.AudioPayloadTypes));
            c.LocalSdp = offer;
            var inv = NewInDialog(c, "INVITE");
            if (callerId is not null) inv.Add("P-Asserted-Identity", $"\"{callerId}\" <sip:{Uri.EscapeDataString(callerId)}@{HostPort}>");
            inv.Add("Content-Type", "application/sdp");
            inv.Body = offer.Build(_adv);
            c.Invite = inv;
            _calls[c.CallId] = c;
            Log($"{c.Id}: calling '{dialUser}' at {peer.Name} ({dest})");
            inviteTask = SendRequest(inv, dest);
        }

        using var ring = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ring.CancelAfter(_o.RingTimeout);
        var first = await Task.WhenAny(inviteTask, Task.Delay(Timeout.Infinite, ring.Token)).ConfigureAwait(false);
        if (first != inviteTask)
        {
            lock (_lock)
            {
                c.Cancelled = true;
                var inv = c.Invite!;
                var cancel = new SipMessage { Method = "CANCEL", RequestUri = inv.RequestUri };
                cancel.Add("Via", inv.GetAll("Via").First());
                cancel.Add("Max-Forwards", "70");
                cancel.Add("From", inv.Get("From")!);
                cancel.Add("To", inv.Get("To")!);
                cancel.Add("Call-ID", inv.CallId);
                cancel.Add("CSeq", $"{inv.CSeq.Number} CANCEL");
                _ = SendRequest(cancel, dest);
                Log($"{c.Id}: {(ct.IsCancellationRequested ? "cancelled" : "no answer")}, sending CANCEL");
            }
            await Task.WhenAny(inviteTask, Task.Delay(_o.T1 * 64)).ConfigureAwait(false);
        }
        var rsp = inviteTask.IsCompleted ? inviteTask.Result : new SipMessage { Status = 408, Reason = "No final response" };

        if (rsp.Status is >= 200 and < 300)
        {
            lock (_lock)
            {
                c.RemoteTag = rsp.ToTag;
                if (rsp.Get("Contact") is { } contact) c.RemoteTarget = NameAddr.Uri(contact);
                c.RouteSet = rsp.GetAll("Record-Route").Reverse().ToList();
                var ack = NewInDialog(c, "ACK", c.Invite!.CSeq.Number);
                c.AckBytes = ack.ToBytes(); c.AckDest = DestOf(c);
                SendRaw(c.AckBytes, c.AckDest);
                c.Answered = true; c.AnsweredAt = DateTime.UtcNow;
                var answer = Sdp.Parse(rsp.Body);
                var t38 = answer?.Media.FirstOrDefault(m => m.IsT38 && m.Port > 0);
                var audio = answer?.Media.FirstOrDefault(m => m.IsAudio && m.Port > 0 && PickAudio(m) is not null);
                IPEndPoint? ep = t38 is not null ? answer!.EndPointOf(t38) : audio is not null ? answer!.EndPointOf(audio) : null;
                if (c.Cancelled || ep is null)
                {
                    Log($"{c.Id}: answered but {(c.Cancelled ? "already cancelled" : "no usable media in answer")}; hanging up");
                    SendBye(c);
                    EndCall(c, c.Cancelled ? "cancelled" : "no usable media");
                    return new SendResult(false, !c.Cancelled, rsp.Status, c.EndReason, 0, null, null, TimeSpan.Zero, false);
                }
                if (t38 is not null) c.Media!.StartT38(ep, T38Params.FromMedia(t38) with { MaxBitRate = Math.Min(_o.T38MaxBitRate, T38Params.FromMedia(t38).MaxBitRate) });
                else { c.Media!.StartAudio(ep, PickAudio(audio!)!.Value); ScheduleOwnReinvite(c); }
                Log($"{c.Id}: answered ({(t38 is not null ? "T.38" : "audio")})");
            }
            using (ct.Register(() => { lock (_lock) Hangup(c, "cancelled by caller"); }))
                await c.Done.Task.ConfigureAwait(false);
            var r = c.Media!.Result;
            var stats = c.Media.Stats;
            bool ok = r?.Success == true;
            return new SendResult(ok, !ok && (r?.Retryable ?? true), rsp.Status,
                r?.ResultText ?? $"call ended before the fax completed ({c.EndReason})",
                r?.PagesTransferred ?? stats.Tx, r?.ResultCode, r?.RemoteIdent, c.EndedAt - c.AnsweredAt, c.Media.EverT38);
        }

        lock (_lock) EndCall(c, $"{rsp.Status} {rsp.Reason}");
        Log($"{c.Id}: call failed: {rsp.Status} {rsp.Reason}");
        return new SendResult(false, SendResult.IsRetryableSip(rsp.Status) || c.Cancelled && !ct.IsCancellationRequested,
            rsp.Status, rsp.Reason, 0, null, null, DateTime.UtcNow - started, false);
    }

    // ------------------------------------------------------------------ teardown

    private void SendBye(Call c)
    {
        if (c.ByeSent || c.ByeReceived || !c.Answered) return;
        c.ByeSent = true;
        _ = SendRequest(NewInDialog(c, "BYE"), DestOf(c));
    }

    private void Hangup(Call c, string reason)
    {
        if (c.Ended) return;
        if (!c.Answered)
        {
            if (c.Uas && c.Invite is not null) { Respond(c.Invite, c.Source, 480, "Temporarily Unavailable", c); EndCall(c, reason); }
            return; // UAC: the ring timeout/cancellation path sends CANCEL
        }
        SendBye(c);
        if (c.Media is not null) c.Media.RemoteHangup(); else EndCall(c, reason);
    }

    private void EndCall(Call c, string reason)
    {
        if (c.Ended) return;
        c.Ended = true; c.EndedAt = DateTime.UtcNow; c.EndReason = reason;
        var media = c.Media;
        _ = Task.Run(() =>
        {
            media?.Dispose();
            lock (_lock) if (media is not null) _usedPorts.Remove(media.Port);
            if (c.Uas && c.Info is not null)
            {
                var r = media?.Result;
                var st = media?.Stats ?? default;
                bool ok = r?.Success == true;
                int pages = r?.PagesTransferred ?? st.Rx;
                var result = new ReceiveResult(ok, !ok && pages > 0, pages, r?.ResultCode ?? -1, r?.ResultText ?? reason,
                    r?.RemoteIdent, c.Answered ? c.EndedAt - c.AnsweredAt : TimeSpan.Zero, r?.BitRate ?? st.Rate,
                    r?.Ecm ?? st.Ecm, media?.EverT38 ?? false, c.RxFile ?? "");
                Log($"{c.Id}: inbound fax ended: {(ok ? "OK" : "FAILED")} {result.ResultText}, {pages} pages");
                try { IncomingFaxCompleted?.Invoke(c.Info, result); } catch (Exception ex) { Log($"IncomingFaxCompleted handler threw: {ex.Message}"); }
            }
            c.Done.TrySetResult();
        });
    }
}
