using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using SpanDsp.Interop;

namespace FaxRouter.Sip;

/// <summary>
/// Media for one call: a UDP socket shared by RTP (G.711 audio fax) and UDPTL (T.38), and one dedicated thread
/// that owns the spandsp state and drives it on a 20 ms clock. Other threads talk to it only through <see cref="Post"/>.
/// </summary>
internal sealed class MediaSession : IDisposable
{
    private const int Frame = 160; // 20 ms at 8 kHz
    private readonly Socket _socket;
    private readonly ConcurrentQueue<Action> _commands = new();
    private readonly bool _callingParty;
    private readonly string? _txFile, _rxFile;
    private readonly string _ident;
    private readonly FaxEndpointOptions _o;
    private readonly Action<string> _log;
    private Thread? _thread;
    private volatile bool _stop;

    private FaxSession? _engine;
    private UdptlSession? _udptl;
    private IPEndPoint? _remote;
    private int _payloadType;
    private ushort _rtpSeq = (ushort)Random.Shared.Next();
    private uint _rtpTs = (uint)Random.Shared.Next(), _ssrc = (uint)Random.Shared.Next();
    private DateTime? _hangupAt, _completedAt;
    private FaxCompletion? _lastResult;
    private (int Tx, int Rx, int Rate, bool Ecm) _lastStats;

    public int Port { get; }
    public bool IsT38 { get; private set; }
    public bool EverT38 { get; private set; }
    public event Action<MediaSession>? Finished;
    public FaxCompletion? Result => _lastResult;
    public (int Tx, int Rx, int Rate, bool Ecm) Stats => _lastStats;

    public MediaSession(Socket socket, int port, bool callingParty, string? txFile, string? rxFile, string ident,
        FaxEndpointOptions options, Action<string> log)
    {
        _socket = socket; Port = port; _callingParty = callingParty; _txFile = txFile; _rxFile = rxFile;
        _ident = ident; _o = options; _log = log;
    }

    public void StartAudio(IPEndPoint remote, int payloadType)
    {
        _remote = remote; _payloadType = payloadType;
        var a = new AudioFaxTerminal(_callingParty, _ident);
        Configure(a);
        _engine = a;
        Run();
    }

    public void StartT38(IPEndPoint remote, T38Params p) { _remote = remote; BecomeT38(p); Run(); }

    /// <summary>Switch to T.38 (after a re-INVITE). spandsp restarts T.30 on the new transport.</summary>
    public void SwitchToT38(IPEndPoint remote, T38Params p) => Post(() => { if (!IsT38) { _remote = remote; BecomeT38(p); } });

    public void RemoteHangup() => Post(() => _hangupAt ??= DateTime.UtcNow);

    public void Post(Action a) => _commands.Enqueue(a);

    public void Stop()
    {
        _stop = true;
        if (_thread is not null && _thread != Thread.CurrentThread) _thread.Join(2000);
    }

    private void Configure(FaxSession s)
    {
        if (_txFile is not null) s.SetTransmitDocument(_txFile);
        if (_rxFile is not null) s.SetReceiveDocument(_rxFile);
        s.SetEcm(_o.Ecm);
        if (_o.SpanDspLogLevel != 0) s.SetLogLevel(_o.SpanDspLogLevel);
        s.Completed += (_, r) => { _lastResult = r; _completedAt ??= DateTime.UtcNow; };
    }

    private void BecomeT38(T38Params p)
    {
        _engine?.Dispose();
        var t = new T38Terminal(_callingParty, _ident);
        Configure(t);
        t.SetT38Version(p.Version);
        t.SetTransferredTcf(p.TransferredTcf);
        t.SetMaxDatagramSize(Math.Max(100, p.MaxDatagram));
        t.SetFastestImageDataRate(p.MaxBitRate);
        _udptl = new UdptlSession
        {
            MaxDatagram = Math.Max(100, p.MaxDatagram),
            Redundancy = p.ErrorCorrection == T38ErrorCorrection.None ? 0 : _o.UdptlRedundancy,
        };
        t.PacketToSend = SendIfp;
        _engine = t;
        IsT38 = EverT38 = true;
        _log($"media :{Port} -> T.38 (v{p.Version}, {p.MaxBitRate} bps, datagram {p.MaxDatagram}, EC {p.ErrorCorrection})");
    }

    private void SendIfp(ReadOnlySpan<byte> ifp, int repeat)
    {
        var pkt = _udptl!.Encode(ifp);
        if (_o.UdptlTxLossRate > 0 && Random.Shared.NextDouble() < _o.UdptlTxLossRate) return;
        if (_remote is not null) _socket.SendTo(pkt, _remote);
    }

    private void Run()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = $"fax-media-{Port}" };
        _thread.Start();
    }

    private void Loop()
    {
        var sw = Stopwatch.StartNew();
        long ticks = 0;
        var buf = new byte[4096];
        var pcm = new short[Frame];
        var rtp = new byte[12 + Frame];
        EndPoint from = new IPEndPoint(_socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        try
        {
            while (!_stop)
            {
                while (_commands.TryDequeue(out var c)) c();
                if (_socket.Poll(2000, SelectMode.SelectRead))
                    while (_socket.Available > 0)
                    {
                        int n;
                        try { n = _socket.ReceiveFrom(buf, ref from); } catch (SocketException) { break; }
                        var src = (IPEndPoint)from;
                        if (_remote is not null && !src.Address.Equals(_remote.Address)) continue; // media only from the peer
                        OnPacket(buf.AsSpan(0, n), pcm);
                    }
                long due = sw.ElapsedMilliseconds / 20;
                while (ticks < due && _engine is not null)
                {
                    ticks++;
                    if (_engine is AudioFaxTerminal a)
                    {
                        a.Transmit(pcm);
                        BinaryPrimitives.WriteUInt16BigEndian(rtp.AsSpan(2), _rtpSeq++);
                        BinaryPrimitives.WriteUInt32BigEndian(rtp.AsSpan(4), _rtpTs); _rtpTs += Frame;
                        BinaryPrimitives.WriteUInt32BigEndian(rtp.AsSpan(8), _ssrc);
                        rtp[0] = 0x80; rtp[1] = (byte)_payloadType;
                        G711.Encode(_payloadType, pcm, rtp.AsSpan(12));
                        if (_remote is not null) _socket.SendTo(rtp, _remote);
                    }
                    else if (_engine is T38Terminal t) t.Tick(Frame);
                }
                if (_engine is not null) _lastStats = _engine.GetStatistics();
                var now = DateTime.UtcNow;
                if (_completedAt is { } done && now - done > TimeSpan.FromMilliseconds(600)) break;   // let the last packets go
                if (_hangupAt is { } h && (_completedAt is not null || now - h > TimeSpan.FromMilliseconds(1500))) break;
                if (sw.Elapsed > _o.MaxCallDuration) { _log($"media :{Port} max call duration reached"); break; }
            }
        }
        catch (Exception ex) { _log($"media :{Port} error: {ex.Message}"); }
        finally
        {
            _lastResult ??= _engine?.Result;
            Finished?.Invoke(this);
        }
    }

    private void OnPacket(ReadOnlySpan<byte> p, short[] pcm)
    {
        if (_engine is AudioFaxTerminal a)
        {
            if (p.Length < 12 || (p[0] >> 6) != 2) return;
            int pt = p[1] & 0x7F;
            if (pt is not (0 or 8)) return; // ignore telephone-event, comfort noise, ...
            int off = 12 + 4 * (p[0] & 0x0F);
            if ((p[0] & 0x10) != 0 && p.Length >= off + 4) off += 4 + 4 * BinaryPrimitives.ReadUInt16BigEndian(p[(off + 2)..]);
            int len = p.Length - off;
            if ((p[0] & 0x20) != 0 && len > 0) len -= p[^1];
            if (len <= 0) return;
            for (int i = 0; i < len; i += Frame)
            {
                int k = Math.Min(Frame, len - i);
                G711.Decode(pt, p.Slice(off + i, k), pcm);
                a.Receive(pcm.AsSpan(0, k));
            }
        }
        else if (_engine is T38Terminal t && _udptl is not null)
        {
            // Late G.711 packets after the switch look nothing like UDPTL; skip them so they can't poison sequencing.
            if (p.Length == 12 + Frame && p[0] == 0x80 && (p[1] & 0x7F) is 0 or 8) return;
            _udptl.Decode(p, (ifp, seq) => t.ReceivePacket(ifp, seq));
        }
    }

    public void Dispose()
    {
        Stop();
        _engine?.Dispose();
        _socket.Dispose();
    }
}
