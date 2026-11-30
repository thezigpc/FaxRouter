// Checks for FaxRouter.WinFax. Without the fax service this verifies the "not installed" report; with it, it connects
// and lists devices. With a device and a number:  FaxRouter.WinFax.Tests send <number> <file.tif> [line]
using FaxRouter.WinFax;

var problem = WinFaxAvailability.Check();
if (problem is not null)
{
    Console.WriteLine($"fax service unavailable: {problem.Message}");
    // StartAsync must fail with the same clear error rather than a COM exception.
    await using var ep0 = new WinFaxEndpoint(new WinFaxEndpointOptions());
    try { await ep0.StartAsync(); Console.WriteLine("FAIL  StartAsync succeeded without the service"); return 1; }
    catch (WinFaxUnavailableException ex) when (ex.Remedy == problem.Remedy) { Console.WriteLine("PASS  StartAsync reports the missing service"); }
    return 0;
}

await using var ep = new WinFaxEndpoint(new WinFaxEndpointOptions { Log = Console.WriteLine });
ep.IncomingFaxCompleted += (i, r) => Console.WriteLine($"received on {i.Line} from {i.CallerId ?? "?"} / {i.RemoteIdent ?? "?"}: {r.ResultText}, {r.Pages} pages -> {r.TiffPath}");
try { await ep.StartAsync(); }
catch (WinFaxUnavailableException ex) { Console.WriteLine($"unavailable: {ex.Message}"); return 0; }
foreach (var d in ep.Devices) Console.WriteLine($"device {d.Id}: {d.DeviceName} (line {d.Line}, receive mode {d.ReceiveMode}, send {d.SendEnabled})");
if (args is ["send", var number, var file, ..])
{
    var r = await ep.SendFaxAsync(args.Length > 3 ? args[3] : null, number, file);
    Console.WriteLine($"send: {(r.Success ? "OK" : "FAILED")} {r.Reason} ext={r.ExtendedStatus} retryable={r.Retryable} pages={r.Pages} remote={r.RemoteIdent} job={r.JobId}");
    return r.Success ? 0 : 1;
}
Console.WriteLine("PASS  connected");
return 0;
