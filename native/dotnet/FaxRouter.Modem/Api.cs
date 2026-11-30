namespace FaxRouter.Modem;

/// <summary>Fax protocol spoken to the modem. Only Class 1 (ITU-T T.31) is implemented; Class 2/2.0 (T.32) would
/// add another driver behind the same line handling.</summary>
public enum ModemFaxClass { Class1 }

/// <summary>One fax modem on one phone line.</summary>
public sealed class ModemLineOptions
{
    /// <summary>Line name used by <see cref="ModemFaxEndpoint.SendFaxAsync"/> and reported with incoming calls.</summary>
    public required string Name { get; set; }

    /// <summary>Serial port, e.g. "COM3" (see <see cref="ModemDiscovery.ListPorts"/>).</summary>
    public string PortName { get; set; } = "";

    public int BaudRate { get; set; } = 115200;

    /// <summary>RTS/CTS on the serial port. Needed for reliable non-ECM transmission.</summary>
    public bool HardwareFlowControl { get; set; } = true;

    public ModemFaxClass FaxClass { get; set; } = ModemFaxClass.Class1;

    /// <summary>Sent in order at start-up and after each call; each must return OK. Default: reset, no echo,
    /// verbose result codes, no auto-answer.</summary>
    public List<string> InitCommands { get; set; } = ["ATZ", "ATE0V1Q0", "ATS0=0"];

    /// <summary>Selects RTS/CTS flow control in the modem. Optional: an ERROR is logged, not fatal.</summary>
    public string? FlowControlCommand { get; set; } = "AT+IFC=2,2";

    /// <summary>Tried in order until one returns OK; null/empty disables caller ID.</summary>
    public List<string> CallerIdCommands { get; set; } = ["AT+VCID=1", "AT#CID=1"];

    /// <summary>Answer incoming calls on this line.</summary>
    public bool AnswerIncoming { get; set; } = true;

    /// <summary>Rings before answering. Caller ID usually arrives between the first and second ring, so 2 is the
    /// minimum for capturing it.</summary>
    public int RingsBeforeAnswer { get; set; } = 2;

    /// <summary>Dial command prefix (tone dialling by default).</summary>
    public string DialPrefix { get; set; } = "ATDT";

    /// <summary>Appended to the number when dialling, e.g. "#" so an ATA's dial plan sends the call at once.</summary>
    public string DialSuffix { get; set; } = "";

    /// <summary>How long to wait for ATD to connect to a fax machine.</summary>
    public TimeSpan DialTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>Issued between receiving and transmitting so the far end's carrier has gone (T.30's 75 ms gap).
    /// Null disables it.</summary>
    public string? SwitchingCommand { get; set; } = "AT+FRS=7";

    /// <summary>Issued between two of our own transmissions (e.g. DCS then TCF) for the same 75 ms gap. Null disables it.</summary>
    public string? TransmitGapCommand { get; set; } = "AT+FTS=8";

    /// <summary>Highest image rate to negotiate (also limited by what the modem reports in +FTM=?).</summary>
    public int MaxBitRate { get; set; } = 14400;

    /// <summary>Test hook: supply the port instead of opening <see cref="PortName"/>.</summary>
    public Func<IModemPort>? PortFactory { get; set; }
}

public sealed class ModemFaxEndpointOptions
{
    public List<ModemLineOptions> Lines { get; set; } = [];

    /// <summary>Directory for received TIFF files.</summary>
    public string ReceiveDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "FaxRouter", "rx");

    public bool Ecm { get; set; } = true;

    /// <summary>Default local fax ident (TSI/CSI), max 20 characters.</summary>
    public string LocalIdent { get; set; } = "FaxRouter";

    /// <summary>Hard limit for one call once connected.</summary>
    public TimeSpan MaxCallDuration { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Diagnostic log sink (one line per event, including the AT dialogue). Null = silent.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>spandsp T.30 log level (0 = off); logs go to stderr.</summary>
    public int SpanDspLogLevel { get; set; }
}

/// <summary>An answered call. Caller ID comes from the modem (+VCID/#CID) and is only present if the line
/// delivers it and the modem reports it.</summary>
public sealed record ModemCallInfo(
    string Line,
    string? CallerNumber,
    string? CallerName,
    IReadOnlyDictionary<string, string> CallerIdFields,
    DateTimeOffset Answered);

public sealed record ModemReceiveResult(
    bool Success,
    bool Partial,
    int Pages,
    int ResultCode,
    string ResultText,
    string? RemoteIdent,
    TimeSpan Duration,
    int BitRate,
    bool Ecm,
    string TiffPath);

/// <summary>Outcome of one send attempt. <see cref="DialResult"/> is the modem's answer to ATD when the call did not
/// connect (BUSY, NO ANSWER, NO CARRIER, NO DIALTONE, ...), and "LINE BUSY" when the line was in use.</summary>
public sealed record ModemSendResult(
    bool Success,
    bool Retryable,
    string? DialResult,
    string Reason,
    int Pages,
    int? T30ResultCode,
    string? RemoteIdent,
    TimeSpan Duration);

/// <summary>What a line found at start-up.</summary>
public sealed record ModemLineStatus(
    string Line,
    string Port,
    string? Identity,
    IReadOnlyList<int> Class1Modulations,
    string? CallerIdCommand,
    bool Busy);
