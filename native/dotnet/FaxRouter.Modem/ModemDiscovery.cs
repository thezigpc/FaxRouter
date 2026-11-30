using System.IO.Ports;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace FaxRouter.Modem;

/// <summary>A serial port, with the name Windows' modem (Unimodem/TAPI) driver gives the device on it, if any.</summary>
public sealed record ModemPortInfo(string PortName, string? ModemName);

/// <summary>What a port answered to identification and capability queries.</summary>
public sealed record ModemProbeResult(
    string Port,
    bool Responds,
    IReadOnlyList<string> Identity,
    IReadOnlyList<string> FaxClasses,
    IReadOnlyList<int> Class1Modulations,
    string? CallerIdCommand,
    string? Error)
{
    public bool SupportsClass1 => FaxClasses.Contains("1");
}

public static partial class ModemDiscovery
{
    private const string ModemClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4D36E96D-E325-11CE-BFC1-08002BE10318}";

    /// <summary>Serial ports on this machine, each with the installed modem's friendly name where Windows has one.</summary>
    public static IReadOnlyList<ModemPortInfo> ListPorts()
    {
        var names = OperatingSystem.IsWindows() ? InstalledModems() : new Dictionary<string, string>();
        return SerialPort.GetPortNames().Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)
            .Select(p => new ModemPortInfo(p, names.GetValueOrDefault(p))).ToList();
    }

    [SupportedOSPlatform("windows")]
    private static Dictionary<string, string> InstalledModems()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(ModemClassKey);
            if (cls is null) return map;
            foreach (var sub in cls.GetSubKeyNames())
            {
                using var k = cls.OpenSubKey(sub);
                if (k?.GetValue("AttachedTo") is string port && (k.GetValue("FriendlyName") ?? k.GetValue("DriverDesc")) is string name)
                    map[port] = name;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { }
        return map;
    }

    /// <summary>Open <paramref name="portName"/> and ask the modem who it is and which fax classes and Class 1
    /// modulations it supports. Leaves the modem reset (ATZ).</summary>
    public static ModemProbeResult Probe(string portName, int baudRate = 115200, bool hardwareFlowControl = true, Action<string>? log = null)
    {
        try
        {
            using var port = new SerialModemPort(portName, baudRate, hardwareFlowControl);
            return Probe(port, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return new ModemProbeResult(portName, false, [], [], [], null, ex.Message);
        }
    }

    public static ModemProbeResult Probe(IModemPort port, Action<string>? log = null)
    {
        var at = new AtChannel(port, log);
        try
        {
            if (!Wake(at)) return new ModemProbeResult(port.Name, false, [], [], [], null, "no response to AT");
            at.Command("ATE0V1Q0", TimeSpan.FromSeconds(3));
            var identity = Identify(at);
            var classes = FaxClasses(at);
            IReadOnlyList<int> mods = [];
            string? cid = null;
            if (classes.Contains("1") && at.Command("AT+FCLASS=1", TimeSpan.FromSeconds(3)) == "OK")
            {
                mods = Class1Modulations(at);
                cid = EnableCallerId(at, ["AT+VCID=1", "AT#CID=1"]);
            }
            at.Command("ATZ", TimeSpan.FromSeconds(5));
            return new ModemProbeResult(port.Name, true, identity, classes, mods, cid, null);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ModemException)
        {
            return new ModemProbeResult(port.Name, false, [], [], [], null, ex.Message);
        }
    }

    internal static bool Wake(AtChannel at)
    {
        at.Drain(TimeSpan.FromMilliseconds(100));
        for (int i = 0; i < 3; i++)
            if (at.Command("AT", TimeSpan.FromSeconds(2)) == "OK") return true;
        return false;
    }

    /// <summary>T.31 +FMI?/+FMM?/+FMR? where supported, otherwise ATI0/ATI3 text.</summary>
    internal static List<string> Identify(AtChannel at)
    {
        var id = new List<string>();
        foreach (var q in new[] { "AT+FMI?", "AT+FMM?", "AT+FMR?" })
        {
            var info = new List<string>();
            if (at.Command(q, TimeSpan.FromSeconds(3), info) == "OK") id.AddRange(info.Select(StripPrefix));
        }
        if (id.Count == 0)
            foreach (var q in new[] { "ATI0", "ATI3" })
            {
                var info = new List<string>();
                if (at.Command(q, TimeSpan.FromSeconds(3), info) == "OK") id.AddRange(info);
            }
        return id.Where(s => s.Length > 0).Distinct().ToList();
    }

    /// <summary>+FCLASS=? as a list of class names ("0", "1", "1.0", "2", "2.0", "8", ...); ranges are expanded.</summary>
    internal static List<string> FaxClasses(AtChannel at)
    {
        var info = new List<string>();
        if (at.Command("AT+FCLASS=?", TimeSpan.FromSeconds(3), info) != "OK") return [];
        var result = new List<string>();
        foreach (var tok in string.Join(",", info.Select(StripPrefix)).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var t = tok.Trim('(', ')', ' ');
            var range = t.Split('-');
            if (range.Length == 2 && int.TryParse(range[0], out var a) && int.TryParse(range[1], out var b))
                for (int i = a; i <= b; i++) result.Add(i.ToString());
            else if (t.Length > 0) result.Add(t);
        }
        return result.Distinct().ToList();
    }

    /// <summary>+FTM=? (the modulations the modem can transmit in Class 1).</summary>
    internal static List<int> Class1Modulations(AtChannel at)
    {
        var info = new List<string>();
        if (at.Command("AT+FTM=?", TimeSpan.FromSeconds(3), info) != "OK") return [];
        return Numbers().Matches(string.Join(",", info.Select(StripPrefix))).Select(m => int.Parse(m.Value)).Distinct().ToList();
    }

    internal static string? EnableCallerId(AtChannel at, IEnumerable<string>? commands)
    {
        foreach (var c in commands ?? [])
            if (at.Command(c, TimeSpan.FromSeconds(3)) == "OK") return c;
        return null;
    }

    private static string StripPrefix(string line) => line.StartsWith('+') && line.IndexOf(':') is var i and > 0 ? line[(i + 1)..].Trim() : line.Trim().Trim('"');

    [GeneratedRegex(@"\d+")]
    private static partial Regex Numbers();
}
