// A simulated analog phone line for testing the Class 1 driver without hardware. Each end is either spandsp's T.31
// soft modem (reached through SimulatedPort, as a real modem would be through a serial port) or a spandsp audio fax
// terminal acting as a fax machine. One thread runs everything on the line in 20 ms blocks of 8 kHz audio.
using System.Diagnostics;
using System.Runtime.InteropServices;
using FaxRouter.Modem;
using SpanDsp.Interop;

/// <summary>In-memory serial port: DTE side for the driver, modem side for the line thread, with CTS flow control.</summary>
sealed class SimulatedPort(string name) : IModemPort
{
    private readonly object _g = new();
    private readonly Queue<byte> _toModem = new(), _toDte = new();
    private bool _cts = true, _closed;
    private const int Window = 2048;

    public string Name => name;

    public void Write(ReadOnlySpan<byte> data)
    {
        var a = data.ToArray();
        int i = 0;
        lock (_g)
            while (i < a.Length)
            {
                while ((!_cts || _toModem.Count >= Window) && !_closed) Monitor.Wait(_g, 50);
                if (_closed) throw new IOException("port closed");
                while (i < a.Length && _toModem.Count < Window) _toModem.Enqueue(a[i++]);
            }
    }

    public int Read(Span<byte> buffer, TimeSpan timeout)
    {
        var end = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        lock (_g)
        {
            while (_toDte.Count == 0)
            {
                if (_closed) return 0;
                var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), end);
                if (left <= TimeSpan.Zero) return 0;
                Monitor.Wait(_g, left);
            }
            int n = 0;
            while (n < buffer.Length && _toDte.Count > 0) buffer[n++] = _toDte.Dequeue();
            return n;
        }
    }

    public int TakeForModem(Span<byte> buffer)
    {
        lock (_g)
        {
            int n = 0;
            while (n < buffer.Length && _toModem.Count > 0) buffer[n++] = _toModem.Dequeue();
            if (n > 0) Monitor.PulseAll(_g);
            return n;
        }
    }

    public void PutFromModem(ReadOnlySpan<byte> data)
    {
        lock (_g) { foreach (var b in data) _toDte.Enqueue(b); Monitor.PulseAll(_g); }
    }

    public void SetCts(bool on) { lock (_g) { _cts = on; Monitor.PulseAll(_g); } }

    public void Dispose() { lock (_g) { _closed = true; Monitor.PulseAll(_g); } }
}

abstract class LineEnd
{
    public PhoneLine Line = null!;
    public string Number = "";
    public string? CallerName;
    public abstract void Tick();
    public abstract void Tx(Span<short> buf);
    public abstract void Rx(ReadOnlySpan<short> buf);
    public virtual void OnRing(string callerNumber, string? callerName) { }
    public virtual void OnAnswered() { }
    public virtual void OnHangup() { }
    public virtual void OnBusy() { }
    public virtual void OnNoAnswer() { }
}

/// <summary>Exchange plus wire between ends. Special numbers: <see cref="BusyNumber"/> is always busy,
/// <see cref="NoAnswerNumber"/> rings without answer.</summary>
sealed class PhoneLine : IDisposable
{
    public const string BusyNumber = "5550111", NoAnswerNumber = "5550112";
    public static readonly TimeSpan RingPeriod = TimeSpan.FromSeconds(2);
    private const int MaxRings = 4;

    private readonly List<LineEnd> _ends = [];
    private readonly Thread _thread;
    private volatile bool _stop;
    private LineEnd? _caller, _callee;
    private bool _connected;
    private int _ringsSent;
    private long _nextRing;
    private readonly Queue<Action> _later = new();
    public Exception? Error;

    public PhoneLine(params LineEnd[] ends)
    {
        foreach (var e in ends) { e.Line = this; _ends.Add(e); }
        _thread = new Thread(Run) { IsBackground = true, Name = "phone line" };
    }

    public void Start() => _thread.Start();

    /// <summary>Run on the line thread after the current block (avoids re-entering spandsp from its callbacks).</summary>
    public void Later(Action a) => _later.Enqueue(a);

    public void Dial(LineEnd from, string number)
    {
        number = new string(number.Where(char.IsDigit).ToArray());
        if (_caller is not null) { Later(from.OnBusy); return; }
        if (number == BusyNumber) { Later(from.OnBusy); return; }
        var to = _ends.FirstOrDefault(e => e != from && e.Number == number);
        _caller = from;
        _callee = to; // null: rings out with no answer
        _ringsSent = 0;
        _nextRing = Stopwatch.GetTimestamp() + Stopwatch.Frequency; // first ring after 1 s
    }

    public void Answer(LineEnd who)
    {
        if (who != _callee || _connected || _caller is null) return;
        _connected = true;
        var c = _caller;
        Later(c.OnAnswered);
    }

    public void Hangup(LineEnd who)
    {
        if (who != _caller && who != _callee) return;
        var other = who == _caller ? _callee : _caller;
        bool wasConnected = _connected;
        _caller = _callee = null;
        _connected = false;
        if (other is not null && wasConnected) Later(other.OnHangup);
    }

    private void Run()
    {
        try
        {
            var a = new short[160]; var b = new short[160]; var silence = new short[160];
            var clock = Stopwatch.StartNew();
            long block = 0;
            while (!_stop)
            {
                while (_later.TryDequeue(out var act)) act();
                foreach (var e in _ends) e.Tick();
                if (_caller is not null && !_connected && Stopwatch.GetTimestamp() >= _nextRing)
                {
                    _nextRing += (long)(RingPeriod.TotalSeconds * Stopwatch.Frequency);
                    if (++_ringsSent > MaxRings && _callee is null || _ringsSent > MaxRings * 3)
                    {
                        var c = _caller; _caller = _callee = null; Later(c.OnNoAnswer);
                    }
                    else _callee?.OnRing(_caller.Number, _caller.CallerName);
                }
                if (_connected && _caller is not null && _callee is not null)
                {
                    _caller.Tx(a); _callee.Tx(b);
                    _caller.Rx(b); _callee.Rx(a);
                    foreach (var e in _ends) if (e != _caller && e != _callee) { e.Tx(a); e.Rx(silence); }
                }
                else foreach (var e in _ends) { e.Tx(a); e.Rx(silence); }
                block++;
                var due = TimeSpan.FromMilliseconds(block * 20) - clock.Elapsed;
                if (due > TimeSpan.Zero) Thread.Sleep(due);
            }
        }
        catch (Exception ex) { Error = ex; }
    }

    public void Dispose() { _stop = true; _thread.Join(); }
}

/// <summary>A fax modem: spandsp T.31 behind a simulated serial port.</summary>
sealed class SoftModemEnd : LineEnd, IDisposable
{
    public readonly SimulatedPort Port;
    private readonly T31SoftModem _m = new();
    private readonly byte[] _rx = new byte[512];
    private bool _ringing;

    public SoftModemEnd(string number, string portName, int logLevel = 0)
    {
        Number = number;
        Port = new SimulatedPort(portName);
        if (logLevel != 0) _m.SetLogLevel(logLevel);
        _m.AtTx = d => Port.PutFromModem(d);
        _m.ModemControl = (op, num) =>
        {
            switch (op)
            {
                case AtModemControl.Call:
                    var n = Marshal.PtrToStringUTF8(num) ?? "";
                    Line.Later(() => Line.Dial(this, n));
                    break;
                case AtModemControl.Answer:
                    Line.Later(() => { _ringing = false; Line.Answer(this); _m.CallEvent(AtCallEvent.Answered); });
                    break;
                case AtModemControl.Hangup or AtModemControl.OnHook:
                    Line.Later(() => { _ringing = false; Line.Hangup(this); });
                    break;
                case AtModemControl.Cts:
                    Port.SetCts(num != 0);
                    break;
            }
            return 0;
        };
    }

    public override void Tick()
    {
        int free = Math.Min(_m.AtRxFreeSpace, _rx.Length);
        if (free <= 0) return;
        int n = Port.TakeForModem(_rx.AsSpan(0, free));
        if (n > 0) _m.AtRx(_rx.AsSpan(0, n));
    }

    public override void Tx(Span<short> buf) { int n = _m.Tx(buf); buf[n..].Clear(); }
    public override void Rx(ReadOnlySpan<short> buf) => _m.Rx(buf);

    public override void OnRing(string callerNumber, string? callerName)
    {
        if (!_ringing)
        {
            _ringing = true;
            _m.SetCallerId(("DATE", "1129"), ("TIME", "1200"), ("NMBR", callerNumber), ("NAME", callerName ?? "O"));
        }
        _m.CallEvent(AtCallEvent.Alerting);
    }

    public override void OnAnswered() => _m.CallEvent(AtCallEvent.Connected);
    public override void OnHangup() { _ringing = false; _m.CallEvent(AtCallEvent.Hangup); }
    public override void OnBusy() => _m.CallEvent(AtCallEvent.Busy);
    public override void OnNoAnswer() => _m.CallEvent(AtCallEvent.NoAnswer);

    public void Dispose() { Port.Dispose(); _m.Dispose(); }
}

/// <summary>A fax machine: spandsp's audio fax terminal. Either dials <see cref="Target"/> and sends, or answers
/// after <see cref="AnswerAfterRings"/> and receives.</summary>
sealed class FaxMachineEnd : LineEnd, IDisposable
{
    public string? Target;
    public string? SendTiff;
    public string? ReceiveTiff;
    public bool Ecm = true;
    public int AnswerAfterRings = 2;
    public volatile bool Go = true; // callers dial once this is set
    public string Ident = "FAX MACHINE";
    public int LogLevel;
    public readonly TaskCompletionSource<FaxCompletion?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private AudioFaxTerminal? _fax;
    private int _rings;
    private bool _dialled;
    private long _hangupAt;

    public override void Tick()
    {
        if (Target is not null && !_dialled && Go) { _dialled = true; Line.Dial(this, Target); }
        if (_fax?.IsComplete == true && _hangupAt == 0) _hangupAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
        if (_hangupAt != 0 && Stopwatch.GetTimestamp() >= _hangupAt && !Done.Task.IsCompleted)
        {
            Line.Hangup(this);
            Done.TrySetResult(_fax?.Result);
        }
    }

    private void Start(bool calling)
    {
        _fax = new AudioFaxTerminal(calling, Ident);
        _fax.SetEcm(Ecm);
        if (LogLevel != 0) _fax.SetLogLevel(LogLevel);
        _fax.SetSupportedCompressions(FaxCompression.T4_1D | FaxCompression.T4_2D | FaxCompression.T6);
        if (SendTiff is not null) _fax.SetTransmitDocument(SendTiff);
        if (ReceiveTiff is not null) _fax.SetReceiveDocument(ReceiveTiff);
    }

    public override void Tx(Span<short> buf)
    {
        if (_fax is null || _fax.IsComplete) { buf.Clear(); return; }
        int n = _fax.Transmit(buf);
        buf[n..].Clear();
    }

    public override void Rx(ReadOnlySpan<short> buf) { if (_fax is { IsComplete: false }) _fax.Receive(buf); }

    public override void OnRing(string callerNumber, string? callerName)
    {
        if (++_rings >= AnswerAfterRings) { Line.Answer(this); Start(calling: false); }
    }

    public override void OnAnswered() => Start(calling: true);
    public override void OnHangup() { if (_fax is null || !_fax.IsComplete) _hangupAt = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency; }
    public override void OnBusy() => Done.TrySetResult(null);
    public override void OnNoAnswer() => Done.TrySetResult(null);

    public void Dispose() => _fax?.Dispose();
}
