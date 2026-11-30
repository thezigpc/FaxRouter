# FaxRouter.WinFax

Sends and receives faxes through the Windows fax service, using its Extended COM API (`FaxComEx.*` in
`fxscomex.dll`) through late binding. It has the same transport shape as the other backends: `StartAsync`/`StopAsync`,
`IncomingFaxCompleted`, `SendFaxAsync`. It is a first step for modem fax. The preferred long-term path is
`FaxRouter.Modem`, which drives the modem directly.

```csharp
var ep = new WinFaxEndpoint(new WinFaxEndpointOptions
{
    Lines = { ["modem1"] = "<FaxDevice.DeviceName>" },   // empty: every device, named by its device name
    ReceiveDirectory = @"C:\FaxRouter\rx",
});
ep.IncomingFaxCompleted += (WinFaxCallInfo call, WinFaxReceiveResult r) => { /* r.TiffPath, call.CallerId */ };
await ep.StartAsync();        // throws WinFaxUnavailableException (with .Remedy) if the service/device is missing
WinFaxSendResult s = await ep.SendFaxAsync("modem1", "555-0100", "doc.tif", localIdent: "FAXROUTER");
```

## Result types

- `WinFaxSendResult(Success, Retryable, ExtendedStatus, Reason, Pages, RemoteIdent, Duration, JobId)`.
  - `ExtendedStatus` is the service's `FAX_JOB_EXTENDED_STATUS` name: BUSY, NO_ANSWER, NO_DIAL_TONE, and so on.
  - BAD_ADDRESS, CALL_BLACKLISTED and cancelled jobs are not retryable. All other failures are.
- `WinFaxReceiveResult(Success, Partial, Pages, ResultText, RemoteIdent, Duration, TiffPath)`.
- `WinFaxCallInfo(Line, DeviceName, CallerId, RemoteIdent, MessageId, Started)`.

## Behaviour

**Single attempt.** The service retries failed sends on its own schedule. By default (`LetServiceRetry = false`),
the first failed attempt cancels the job and is reported as a retryable failure, so the caller owns retries as
with the other backends.

**Polling, not events.**
- Outgoing jobs are followed in the outgoing queue. A finished job moves to the outgoing archive under the same ID.
- Received faxes are picked up from the incoming archive. Failed receptions are picked up from the incoming queue.
- `ListenToServerEvents` would need a COM connection-point sink for `_IFaxServerNotify2`, which late binding can't
  provide.
- Polling (`PollInterval`, 2 s) is simple and survives restarts of the fax service.

**Threading.** All COM calls run on one STA thread.

**Device setup.** `ConfigureDevices = true` sets the mapped devices to auto-answer (`RingsBeforeAnswer`) with
sending enabled. This needs the fax "manage configuration" right, which normally means an administrator.
Otherwise, configure the device in Fax Settings.

## Availability

Call `WinFaxAvailability.Check()`, which `StartAsync` also runs. It reports what is missing and how to fix it:

- **Windows 10/11:** the "Windows Fax and Scan" optional feature (capability `Print.Fax.Scan~~~~0.0.1.0`).
  - It is not preinstalled after Windows 11 22H2.
  - Install it from Settings > System > Optional features, or as administrator with
    `DISM /Online /Add-Capability /CapabilityName:Print.Fax.Scan~~~~0.0.1.0`.
  - Source: [Features on Demand](https://learn.microsoft.com/en-us/windows-hardware/manufacture/desktop/features-on-demand-non-language-fod).
- **Windows Server:** the Fax Server role, installed from Server Manager. It needs the Desktop Experience, not
  Server Core. Source: [Fax Server overview](https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-server-2012-r2-and-2012/jj134193(v=ws.11)).
- **Other checks:** the Fax service must not be disabled, and the service needs at least one fax device. A modem
  shows up as a device once Windows has installed its driver.

## Limits on client Windows

- **No device choice per job.** On client SKUs the service picks the sending device. Outbound routing groups and
  rules are not supported there (`FAX_ERR_NOT_SUPPORTED_ON_THIS_SKU`, per the
  [MS-FAX spec](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-fax/056171e7-80bc-45ff-8107-66ba3abb2023)).
  - `line` on `SendFaxAsync` is validated but can't steer the call.
  - With several devices, enable sending on one only.
  - Fax Server can target a device with an
    [outbound routing rule](https://learn.microsoft.com/en-us/previous-versions/windows/desktop/fax/-mfax-outbound-routing).
- **One device by default.** The device limit comes from the policy `Microsoft-Windows-Fax-Common-DeviceLimit`,
  which defaults to 1 (same MS-FAX source). The actual limit on Windows 10/11 is not documented.
- **One manual-answer device.** Only one device can be in manual-answer mode at a time
  ([ReceiveMode](https://learn.microsoft.com/en-us/windows/win32/api/faxcomex/nf-faxcomex-ifaxdevice-put_receivemode)).
- **Caller ID is set by the line.** The outbound caller ID comes from the line, so `callerId` is ignored.
- **Fax printer required.** Submitting needs the fax printer installed on the local machine.

## Deprecation status (checked 2026-11-29)

None of these Microsoft lists mention Windows Fax and Scan, the Fax service or the Fax Server role:

- [Windows client deprecated features](https://learn.microsoft.com/en-us/windows/whats-new/deprecated-features)
- [Windows client removed features](https://learn.microsoft.com/en-us/windows/whats-new/removed-features)
- [Windows Server removed and deprecated features](https://learn.microsoft.com/en-us/windows-server/get-started/removed-deprecated-features-windows-server)
  (2016 through 2025, and the 2028 preview)

The only related change is that Windows Fax and Scan stopped being preinstalled after Windows 11 22H2.

## Test

`dotnet run -c Release` in `FaxRouter.WinFax.Tests`. The output depends on the machine:

| Machine | What the run does |
|---|---|
| No fax service | Checks that `StartAsync` reports the missing service with the right remedy |
| Fax service installed | Connects and lists devices |
| Fax service and a device | `-- send <number> <file.tif> [line]` sends one fax |
