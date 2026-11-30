# FaxRouter.Modem

Fax over analog modems on serial ports, Class 1 (ITU-T T.31). SpanDSP's T.30 engine runs the fax protocol; this
project drives the modem with AT commands. It has the same transport shape as `FaxRouter.Sip`'s `FaxEndpoint`
(`StartAsync`/`StopAsync`, `IncomingFaxCompleted`, `SendFaxAsync`). It has no queue, routing or retries.

## Public API

```csharp
var ep = new ModemFaxEndpoint(new ModemFaxEndpointOptions
{
    Lines = [new ModemLineOptions { Name = "modem1", PortName = "COM3" }],
    ReceiveDirectory = @"C:\FaxRouter\rx",
});
ep.IncomingFaxCompleted += (ModemCallInfo call, ModemReceiveResult r) => { /* r.TiffPath, call.CallerNumber */ };
await ep.StartAsync();                       // opens + initialises every modem; throws ModemException if one fails
ModemSendResult s = await ep.SendFaxAsync("modem1", "555-0100", "doc.tif", callerId: null, localIdent: "FAXROUTER");
await ep.StopAsync();
```

- `ModemSendResult(Success, Retryable, DialResult, Reason, Pages, T30ResultCode, RemoteIdent, Duration)`.
  `DialResult` holds the modem's answer when the call did not connect: BUSY, NO ANSWER, NO CARRIER,
  NO DIALTONE, or LINE BUSY if the line was already in a call. All of those are retryable.
- `ModemReceiveResult(Success, Partial, Pages, ResultCode, ResultText, RemoteIdent, Duration, BitRate, Ecm, TiffPath)`.
- `ModemCallInfo(Line, CallerNumber, CallerName, CallerIdFields, Answered)` carries the caller ID from
  `AT+VCID=1`, or `AT#CID=1` if the first is rejected. It only appears when the line sends caller ID between rings.
- `ModemDiscovery.ListPorts()` lists serial ports, each with Windows' modem name where one is installed.
- `ModemDiscovery.Probe("COM3")` reports identity (`+FMI/+FMM/+FMR`, falling back to `ATI0/ATI3`), fax classes
  (`+FCLASS=?`), Class 1 modulations (`+FTM=?`) and which caller ID command worked.
- `ModemLineOptions`:
  - Commands: `InitCommands`, `FlowControlCommand` (`AT+IFC=2,2`), `CallerIdCommands`, `DialPrefix`/`DialSuffix`.
  - Answering: `AnswerIncoming`, `RingsBeforeAnswer` (2, so caller ID can arrive).
  - Timing: `DialTimeout`, `SwitchingCommand` (`AT+FRS=7`), `TransmitGapCommand` (`AT+FTS=8`).
  - Port and speed: `MaxBitRate`, `BaudRate`, `HardwareFlowControl`.
  - `PortFactory`, a test hook.
- `callerId` on `SendFaxAsync` is ignored, because an analog line sets its own caller ID.

## How Class 1 is driven

| T.30 wants | AT |
|---|---|
| V.21 control frames out / in | `+FTH=3` / `+FRH=3`, one DLE-framed frame at a time (the modem does HDLC and FCS) |
| TCF and non-ECM image data | `+FTM=<mod>` / `+FRM=<mod>` bit stream |
| ECM image frames | `+FTM` / `+FRM` bit stream, with HDLC (flags, bit stuffing, FCS) done in software (`Hdlc.cs`) |
| Pause | `+FTS=<n>` |
| Answer / call | `ATA` (the modem sends CED, then V.21 flags) / `ATD` (CNG, returns CONNECT on the answerer's V.21) |

- Class 1 modems generally offer HDLC only on V.21 (`+FTH=3`), so ECM frames travel inside the bit stream.
- Before every transmission there is a 75 ms gap. After receiving, `AT+FRS=7` waits for the far end's carrier
  to stop. After our own carrier (for example DCS then TCF), `AT+FTS=8` adds the gap.
- T.30 runs on the line's thread. Its timers advance while the driver waits on the modem.
- `CAN` aborts a pending receive when T.30 times out or has something to send.
- Hardware flow control (RTS/CTS) paces the image data. Without it a fast serial link overruns the modem.

**Class 2/2.0 later.** `ModemFaxClass` and `ModemLine` keep line handling separate from the protocol: init,
rings, caller ID, `ATA`/`ATD` and hang-up. In Class 2 the modem runs T.30 itself, so a `Class2Call` driving
`+FDT`/`+FDR`/`+FET` would replace `Class1Call` plus `T30Engine`. The `ModemLine` paths that answer and dial
would choose it from `FaxClass`.

## Build and test without hardware

```powershell
cd native; .\build\build.ps1                          # libspandsp.dll (once)
$env:TIFFCP = "$PWD\out\deps\bin\tiffcp.exe"          # optional: pixel comparison of received pages
cd dotnet\FaxRouter.Modem.Tests
dotnet run -c Release                                  # all scenarios in parallel, about 1 minute
dotnet run -c Release -- receive-ecm-callerid -v       # one scenario with the AT dialogue (-vv adds T.30/T.31 logs)
```

**How the simulation works:**
- The driver talks to SpanDSP's own T.31 soft modem (`T31SoftModem`) through a simulated serial port with CTS
  flow control.
- The soft modem sends real 8 kHz fax audio over a simulated phone line, which rings, answers, signals busy and
  hangs up.
- At the far end is either a SpanDSP audio fax machine or a second soft modem driven by a second endpoint.
- The simulation runs in real time.

**Scenarios:**

| Scenario | What it checks |
|---|---|
| `send-ecm`, `send-non-ecm` | Send to a fax machine |
| `receive-ecm-callerid`, `receive-non-ecm` | Receive from a fax machine, with caller ID; a send during the call returns LINE BUSY |
| `modem-to-modem` | Both ends are this driver |
| `dial-busy`, `dial-no-answer` | Retryable dial failures, and the line works again afterwards |
| `probe` | Modem probing |
| `hdlc-roundtrip` | The software HDLC framer |

## Real-hardware test plan: modem on an HT813 FXS port (no phone line)

The HT813's FXS (phone) port acts as a small exchange for the modem. It provides dial tone and ring voltage,
sends caller ID, and turns the modem's call into SIP/T.38 toward FaxRouter.Sip. That makes a full
fax test possible without a phone line.

```
FaxRouter.Sip (192.0.2.10:5060) ⇄ SIP + T.38 ⇄ HT813 (192.0.2.20) FXS ⇄ RJ-11 ⇄ modem (USB, COMn) ⇄ FaxRouter.Modem
```

The modem's line number is **555-0101**. The SIP side's number is **555-0100**. Both endpoints can run on the same PC.

### HT813: FXS port profile

Setting names follow Grandstream's HT813 administration guide. Items marked *(verify)* are not confirmed in the
guide and are checked by the tests below.

- [ ] **Local SIP Port**: 5060, the FXS default (the FXO port defaults to 5062). It must match the FaxRouter.Sip
      peer port.
- [ ] **SIP Registration**: No.
- [ ] **Primary SIP Server**: 192.0.2.10. Outbound Proxy left empty. *(verify: calls the modem dials are sent there
      without registering)*
- [ ] **SIP User ID**: 5550101.
- [ ] **Allow Incoming SIP Messages from SIP Proxy Only**: No.
- [ ] **Check SIP User ID for Incoming INVITE**: No. With both of these at No, an INVITE straight to
      192.0.2.20:5060 rings the FXS port.
- [ ] **Fax Mode**: T.38 (Auto Detect).
- [ ] **Re-INVITE After Fax Tone Detected**: Enabled.
- [ ] **Preferred Vocoder**: PCMU, then PCMA. Pass-through fax needs G.711.
- [ ] **Caller ID Scheme**: Bellcore/Telcordia (FSK), for North-American modems. *(verify the default)*
- [ ] **Dial Plan**: `{x+}`, the default.
- [ ] **Use # as Dial Key**: Yes. Set the modem line's `DialSuffix = "#"` so the call goes out at once instead of
      after the 4 s No Key Entry Timeout.
- [ ] Turn off call waiting on the FXS port if offered. A call-waiting tone during a fax breaks the page.

### FaxRouter configuration

- [ ] FaxRouter.Sip: `FaxPeer("ht813", IPAddress.Parse("192.0.2.20"), 5060)`, `EnableT38 = true`,
      `Listen` = 192.0.2.10:5060.
- [ ] FaxRouter.Modem: `ModemLineOptions { Name = "modem1", PortName = <from ListPorts>, DialSuffix = "#" }`.
- [ ] First run `ModemDiscovery.Probe(port)` and record its result:
  - Fax classes should include `1`.
  - `+FTM=?` should include 145/146 (V.17 14400).
  - Note which caller ID command worked.
  - If `AT+IFC=2,2` is rejected, look up the modem's own RTS/CTS command (often `AT&K3`) and put it in
    `FlowControlCommand`.
- [ ] Nothing else may hold the COM port. In particular, Windows Fax and Scan must not be using the same modem.

### Tests

Record the result, pages, bit rate, ECM, duration and T.38 use, and keep the `-v` log of any failure.

1. [ ] **Probe**: the identity, classes, modulations and caller ID command are as expected.
2. [ ] **SIP → modem, T.38**: `FaxEndpoint.SendFaxAsync("ht813", "5550101", tiff, callerId: "5550100")`.
   - The modem rings and answers after 2 rings.
   - `IncomingFaxCompleted` reports Success, all pages, and `CallerNumber = 5550100` if the HT813 passes the
     SIP caller ID to FSK.
   - The pages are pixel-identical to the original (TIFFCP).
   - `SendResult.UsedT38 = true`.
3. [ ] **Modem → SIP**: `ModemFaxEndpoint.SendFaxAsync("modem1", "5550100", tiff)`.
   - FaxRouter.Sip receives it with `DialedUser = 5550100` and `PeerName = ht813`, and T.38 is used.
4. [ ] Repeat 2 and 3 with `Ecm = false` on the modem side.
5. [ ] **Pass-through**: HT813 Fax Mode set to Pass-Through. Repeat 2 and 3; they should complete as G.711.
6. [ ] **Long document**: 10 or more pages at 14400 in both directions. There must be no "image data timed out" in
   the log and no short pages; this checks flow control.
7. [ ] **Busy**: while test 2 is running, send a second call from the SIP side. Expect a retryable 486 or similar.
8. [ ] **No answer**: set `AnswerIncoming = false` and send from the SIP side. Expect a retryable result after
   `RingTimeout`.
9. [ ] **Unreachable**: stop FaxRouter.Sip and send from the modem. Expect a retryable NO CARRIER or BUSY, and the
   line must be usable afterwards.
10. [ ] **Caller hangs up mid-ring**: the line returns to idle with "caller gave up" in the log.

**What only hardware can show:**
- The real modem's timing for `+FRH`/`+FRM` after CONNECT.
- Its handling of `+FRS`, `+FTS` and `CAN`.
- Its caller ID format and flow-control behaviour.
- Whether the HT813 detects CED and CNG and switches to T.38 with an analog modem on its FXS port.
