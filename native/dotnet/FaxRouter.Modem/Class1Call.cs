using System.Diagnostics;
using SpanDsp.Interop;

namespace FaxRouter.Modem;

/// <summary>
/// One fax call over an ITU-T T.31 (Class 1) modem. spandsp's T.30 engine decides what to send and receive; this
/// class turns its modem requests into AT commands:
/// <list type="bullet">
/// <item>V.21 control frames: +FTH=3 / +FRH=3, one DLE-framed frame at a time (the modem does HDLC).</item>
/// <item>Non-ECM image data and TCF: +FTM / +FRM bit stream.</item>
/// <item>ECM image frames: +FTM / +FRM bit stream with HDLC done here (<see cref="HdlcEncoder"/>), which is how
/// Class 1 modems carry high-speed HDLC.</item>
/// <item>Pauses: +FTS.</item>
/// </list>
/// T.30 callbacks only record what was asked; <see cref="Run"/> carries it out on the calling thread and keeps
/// T.30's timers running while it waits on the modem.
/// </summary>
internal sealed class Class1Call : IT30FrontEnd
{
    private enum Mode { Command, TxHdlc, RxConnected }

    private readonly AtChannel _at;
    private readonly string? _switchingCommand, _transmitGapCommand;
    private T30Engine _t30 = null!;
    private Mode _mode;
    private bool _carrierReported, _lastWasRx, _lastWasTx, _forceV21, _failed;
    private long _lastTick;

    // What T.30 currently wants
    private T30Modem _rxType, _txType;
    private int _rxRate, _txRate, _txShortOrMs, _rxGen, _txGen, _txHandled;
    private bool _rxShort, _rxHdlc, _txHdlc;
    private readonly Queue<byte[]?> _frames = new(); // null = end of HDLC transmission

    public Class1Call(AtChannel at, string? switchingCommand, string? transmitGapCommand)
    {
        _at = at;
        _switchingCommand = switchingCommand;
        _transmitGapCommand = transmitGapCommand;
    }

    /// <summary>Why the modem link failed, if it did.</summary>
    public string? LinkError { get; private set; }

    /// <summary>
    /// Run T.30 until it completes, the deadline passes or <paramref name="ct"/> fires. <paramref name="afterAnswer"/>:
    /// ATA has returned CONNECT, so the modem is already sending V.21 flags (as after +FTH=3).
    /// <paramref name="afterDial"/>: ATD returned CONNECT, so the modem is already receiving V.21 (as after +FRH=3).
    /// </summary>
    public void Run(T30Engine t30, bool afterAnswer, bool afterDial, TimeSpan maxDuration, CancellationToken ct)
    {
        _t30 = t30;
        _mode = afterAnswer ? Mode.TxHdlc : afterDial ? Mode.RxConnected : Mode.Command;
        _lastTick = Stopwatch.GetTimestamp();
        var deadline = _lastTick + (long)(maxDuration.TotalSeconds * Stopwatch.Frequency);
        _at.Idle = Tick;
        try
        {
            while (true)
            {
                Tick();
                if (_t30.IsComplete && _frames.Count == 0) break;
                if (ct.IsCancellationRequested || Stopwatch.GetTimestamp() > deadline || _failed)
                {
                    if (!_t30.IsComplete) { _at.Log(_failed ? "modem link failed: " + LinkError : "call aborted"); _t30.Terminate(); }
                    break;
                }
                if (_frames.Count > 0) { SendFrames(); continue; }
                if (_txGen != _txHandled) { _txHandled = _txGen; StartTransmit(); continue; }
                if (IsModem(_rxType)) { Receive(); continue; }
                _at.ReadLine(TimeSpan.FromMilliseconds(20)); // idle: log anything unsolicited
            }
        }
        finally
        {
            _at.Idle = null;
            try { ToCommandMode(); } catch (Exception ex) { _at.Log("cleanup: " + ex.Message); }
        }
    }

    private static bool IsModem(T30Modem t) => t is T30Modem.V21 or T30Modem.V27ter or T30Modem.V29 or T30Modem.V17;
    private static bool IsFast(T30Modem t) => t is T30Modem.V27ter or T30Modem.V29 or T30Modem.V17;

    private void Tick()
    {
        var now = Stopwatch.GetTimestamp();
        int samples = (int)((now - _lastTick) * FaxSession.SamplesPerSecond / Stopwatch.Frequency);
        if (samples <= 0) return;
        _lastTick += samples * Stopwatch.Frequency / FaxSession.SamplesPerSecond;
        _t30.TimerUpdate(samples);
    }

    private void Fail(string why)
    {
        LinkError ??= why;
        _failed = true;
        _frames.Clear();
    }

    // ---- IT30FrontEnd (called by T.30, possibly from inside our own calls into it) ----

    public void SetRxType(T30Modem type, int bitRate, bool shortTrain, bool hdlc)
    {
        _rxType = type; _rxRate = bitRate; _rxShort = shortTrain; _rxHdlc = hdlc;
        _rxGen++;
        _forceV21 = false;
    }

    public void SetTxType(T30Modem type, int bitRate, int shortTrainOrMs, bool hdlc)
    {
        if (type == _txType && bitRate == _txRate && hdlc == _txHdlc && type != T30Modem.Pause) return;
        _txType = type; _txRate = bitRate; _txShortOrMs = shortTrainOrMs; _txHdlc = hdlc;
        _txGen++;
    }

    public void SendHdlc(ReadOnlySpan<byte> frame) => _frames.Enqueue(frame.ToArray());
    public void EndHdlc() => _frames.Enqueue(null);
    public void FlushHdlc() => _frames.Clear();

    /// <summary>Class 1 modulation code for +FTH/+FRH/+FTM/+FRM.</summary>
    internal static int Modulation(T30Modem type, int rate, bool shortTrain) => type switch
    {
        T30Modem.V21 => 3,
        T30Modem.V27ter => rate >= 4800 ? 48 : 24,
        T30Modem.V29 => rate >= 9600 ? 96 : 72,
        T30Modem.V17 => (rate switch { >= 14400 => 145, >= 12000 => 121, >= 9600 => 97, _ => 73 }) + (shortTrain ? 1 : 0),
        _ => 3,
    };

    // ---- Transmit ----

    private void SendFrames()
    {
        if (IsFast(_txType) && _mode != Mode.TxHdlc && _frames.Peek() is not null) { SendEcmBlock(); return; }
        var frame = _frames.Dequeue();
        if (frame is null)
        {
            if (_mode == Mode.TxHdlc)
            {
                // No more frames: DLE ETX on its own drops the carrier.
                _at.WriteRaw([AtChannel.DLE, AtChannel.ETX]);
                var r = _at.WaitFinal(TimeSpan.FromSeconds(10));
                _mode = Mode.Command;
                _lastWasTx = true;
                if (r != "OK") { Fail($"end of HDLC transmission: {r ?? "no response"}"); return; }
            }
            _t30.SendStepComplete();
            return;
        }
        if (_mode != Mode.TxHdlc)
        {
            if (!StartCarrier("AT+FTH=3")) return;
            _mode = Mode.TxHdlc;
        }
        _at.WriteStuffed(frame, end: true);
        var resp = _at.WaitFinal(TimeSpan.FromSeconds(5) + TimeSpan.FromSeconds(frame.Length * 8.0 / 300));
        if (resp == "OK") { _mode = Mode.Command; _lastWasTx = true; } // final frame: the modem dropped the carrier
        else if (resp != "CONNECT") { _mode = Mode.Command; Fail($"HDLC frame: {resp ?? "no response"}"); return; }
        _t30.SendStepComplete();
    }

    /// <summary>One ECM transmission: flags, then each frame T.30 queues, until it ends the transmission.</summary>
    private void SendEcmBlock()
    {
        if (!StartCarrier($"AT+FTM={Modulation(_txType, _txRate, _txShortOrMs != 0)}")) return;
        int bytesPerSecond = Math.Max(300, _txRate) / 8;
        var enc = new HdlcEncoder();
        enc.Flags(bytesPerSecond / 5); // ~200 ms of flags before the first frame
        long idleSince = 0;
        while (!_failed)
        {
            if (_frames.Count == 0)
            {
                // Nothing queued yet: keep the carrier up with flags, but not forever.
                if (idleSince == 0) idleSince = Stopwatch.GetTimestamp();
                else if (Stopwatch.GetElapsedTime(idleSince) > TimeSpan.FromSeconds(5)) { _at.Log("ECM: T.30 stalled, ending carrier"); break; }
                enc.Flags(bytesPerSecond / 50);
                _at.WriteStuffed(enc.Take(), end: false);
                Tick();
                continue;
            }
            idleSince = 0;
            var f = _frames.Dequeue();
            if (f is null) break;
            enc.Frame(f);
            _at.WriteStuffed(enc.Take(), end: false);
            _t30.SendStepComplete();
            Tick();
        }
        enc.Flags(Math.Max(3, bytesPerSecond / 50));
        _at.WriteStuffed(enc.Take(), end: true);
        var r = _at.WaitFinal(TimeSpan.FromSeconds(60));
        _mode = Mode.Command;
        _lastWasRx = false;
        _lastWasTx = true;
        if (r != "OK") { Fail($"ECM data: {r ?? "no response"}"); return; }
        _t30.SendStepComplete();
    }

    private void StartTransmit()
    {
        switch (_txType)
        {
            case T30Modem.Ced:
                // ATA already sent the answer tone.
                _t30.SendStepComplete();
                break;
            case T30Modem.Pause:
                ToCommandMode();
                var ms = Math.Clamp(_txShortOrMs, 10, 2550);
                _at.Command($"AT+FTS={ms / 10}", TimeSpan.FromMilliseconds(ms + 3000));
                _lastWasRx = _lastWasTx = false;
                _t30.SendStepComplete();
                break;
            case T30Modem.V27ter or T30Modem.V29 or T30Modem.V17 when !_txHdlc:
                SendNonEcm();
                break;
        }
    }

    private void SendNonEcm()
    {
        if (!StartCarrier($"AT+FTM={Modulation(_txType, _txRate, _txShortOrMs != 0)}")) return;
        var buf = new byte[256];
        while (true)
        {
            int n = Math.Max(0, _t30.NonEcmGet(buf));
            _at.WriteStuffed(buf.AsSpan(0, n), end: n < buf.Length);
            Tick();
            if (n < buf.Length) break;
        }
        var r = _at.WaitFinal(TimeSpan.FromSeconds(60));
        _mode = Mode.Command;
        _lastWasRx = false;
        _lastWasTx = true;
        if (r != "OK") { Fail($"image data: {r ?? "no response"}"); return; }
        _t30.SendStepComplete();
    }

    /// <summary>Switch to transmit: wait for the line to go quiet after receiving, then the command until CONNECT.</summary>
    private bool StartCarrier(string command)
    {
        ToCommandMode();
        // T.30 wants ~75 ms of silence between carriers: wait for the far end's to go, or pause after our own.
        if (_lastWasRx && _switchingCommand is not null) _at.Command(_switchingCommand, TimeSpan.FromSeconds(3));
        else if (_lastWasTx && _transmitGapCommand is not null) _at.Command(_transmitGapCommand, TimeSpan.FromSeconds(3));
        _lastWasRx = _lastWasTx = false;
        var r = _at.Command(command, TimeSpan.FromSeconds(5));
        if (r == "CONNECT") return true;
        Fail($"{command}: {r ?? "no response"}");
        return false;
    }

    // ---- Receive ----

    private void Receive()
    {
        int gen = _rxGen;
        bool v21 = _forceV21 || _rxType == T30Modem.V21;
        bool hdlc = v21 || _rxHdlc;
        if (_mode == Mode.TxHdlc) ToCommandMode();
        if (_mode != Mode.RxConnected)
        {
            var started = Stopwatch.GetTimestamp();
            _at.Send(v21 ? "AT+FRH=3" : $"AT+FRM={Modulation(_rxType, _rxRate, _rxShort)}");
            var r = _at.WaitFinal(TimeSpan.FromSeconds(30), abort: () => _rxGen != gen || _frames.Count > 0 || _txGen != _txHandled);
            if (r is null)
            {
                // T.30 changed its mind (timeout, or it has something to send): stop waiting.
                _at.Abort();
                CarrierDown(hdlc);
                return;
            }
            _lastWasRx = true;
            _lastWasTx = false;
            switch (r)
            {
                case "CONNECT": break;
                case "+FCERROR":
                    // A V.21 carrier instead of the high-speed one: the sender repeated a command. Read it as HDLC.
                    if (!v21) _forceV21 = true;
                    return;
                case "NO CARRIER":
                    CarrierDown(hdlc);
                    if (Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(100)) _at.ReadLine(TimeSpan.FromMilliseconds(50));
                    return;
                default:
                    _at.Log($"receive: {r}");
                    _at.ReadLine(TimeSpan.FromMilliseconds(100));
                    return;
            }
            _mode = Mode.RxConnected;
        }
        _lastWasRx = true;
        if (v21) ReceiveFrame(); else ReceiveData(gen, ecm: hdlc);
    }

    private void CarrierDown(bool hdlc)
    {
        if (!_carrierReported) return;
        _carrierReported = false;
        if (hdlc) _t30.HdlcStatus(SignalStatus.CarrierDown); else _t30.NonEcmStatus(SignalStatus.CarrierDown);
    }

    /// <summary>One V.21 frame after +FRH=3 CONNECT: data up to DLE ETX, then OK (good FCS) or ERROR.</summary>
    private void ReceiveFrame()
    {
        if (!_carrierReported)
        {
            _carrierReported = true;
            _t30.HdlcStatus(SignalStatus.CarrierUp);
            _t30.HdlcStatus(SignalStatus.FramingOk);
        }
        var frame = new List<byte>(64);
        var deadline = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
        bool dle = false, ended = false;
        while (Stopwatch.GetTimestamp() < deadline)
        {
            int b = _at.ReadByte(TimeSpan.FromMilliseconds(100));
            if (b < 0) continue;
            if (dle)
            {
                dle = false;
                if (b == AtChannel.ETX) { ended = true; break; }
                if (b == AtChannel.DLE) frame.Add(AtChannel.DLE);
                else if (b == AtChannel.SUB) { frame.Add(AtChannel.DLE); frame.Add(AtChannel.DLE); }
            }
            else if (b == AtChannel.DLE) dle = true;
            else if (frame.Count < 1024) frame.Add((byte)b);
        }
        _mode = Mode.Command;
        if (!ended) { _at.Log("HDLC frame timed out"); _at.Abort(); CarrierDown(true); return; }
        var r = _at.WaitFinal(TimeSpan.FromSeconds(10));
        // The modem passes the FCS through; T.30 wants the frame without it.
        var payload = frame.Count >= 2 ? frame.GetRange(0, frame.Count - 2).ToArray() : [];
        if (r == "OK" || r == "ERROR")
        {
            if (payload.Length >= 3) _t30.HdlcAccept(payload, r == "OK");
            // The final frame of a command/response ends the carrier as far as T.30 is concerned.
            if (r == "OK" && payload.Length >= 2 && (payload[1] & 0x10) != 0) CarrierDown(true);
        }
        else CarrierDown(true);
    }

    /// <summary>High-speed data after +FRM CONNECT until DLE ETX: non-ECM image/TCF, or ECM frames to deframe.</summary>
    private void ReceiveData(int gen, bool ecm)
    {
        bool framing = false;
        HdlcDecoder? dec = ecm ? new HdlcDecoder((f, ok) => { if (f.Length >= 3) _t30.HdlcAccept(f, ok); }) : null;
        if (!_carrierReported)
        {
            _carrierReported = true;
            if (ecm) { _t30.HdlcStatus(SignalStatus.TrainingSucceeded); _t30.HdlcStatus(SignalStatus.CarrierUp); }
            else _t30.NonEcmStatus(SignalStatus.TrainingSucceeded);
        }
        var buf = new byte[512];
        int n = 0;
        bool dle = false, ended = false;
        var lastData = Stopwatch.GetTimestamp();
        while (true)
        {
            if (_rxGen != gen) { Flush(); _mode = Mode.Command; _at.Abort(); CarrierDown(ecm); return; }
            int b = _at.ReadByte(TimeSpan.FromMilliseconds(20));
            if (b < 0)
            {
                Flush();
                if (Stopwatch.GetElapsedTime(lastData) > TimeSpan.FromSeconds(10)) break;
                continue;
            }
            lastData = Stopwatch.GetTimestamp();
            if (dle)
            {
                dle = false;
                if (b == AtChannel.ETX) { ended = true; break; }
                if (b == AtChannel.DLE) Put(AtChannel.DLE);
                else if (b == AtChannel.SUB) { Put(AtChannel.DLE); Put(AtChannel.DLE); }
            }
            else if (b == AtChannel.DLE) dle = true;
            else Put((byte)b);
        }
        Flush();
        _mode = Mode.Command;
        if (ended) _at.WaitFinal(TimeSpan.FromSeconds(5)); // NO CARRIER (or OK)
        else { _at.Log("image data timed out"); _at.Abort(); }
        CarrierDown(ecm);

        void Put(byte v) { buf[n++] = v; if (n == buf.Length) Flush(); }
        void Flush()
        {
            if (n == 0) return;
            if (dec is null) _t30.NonEcmPut(buf.AsSpan(0, n));
            else
            {
                dec.Put(buf.AsSpan(0, n));
                if (dec.FramingSeen && !framing) { framing = true; _t30.HdlcStatus(SignalStatus.FramingOk); }
            }
            n = 0;
        }
    }

    /// <summary>Get the modem back to command mode from whatever it is doing.</summary>
    private void ToCommandMode()
    {
        switch (_mode)
        {
            case Mode.TxHdlc:
                _at.WriteRaw([AtChannel.DLE, AtChannel.ETX]);
                _at.WaitFinal(TimeSpan.FromSeconds(10));
                break;
            case Mode.RxConnected:
                _at.Abort();
                break;
        }
        _mode = Mode.Command;
    }
}
