namespace FaxRouter.WinFax;

public sealed class WinFaxEndpointOptions
{
    /// <summary>Fax server to connect to; null or empty for this machine.</summary>
    public string? Server { get; set; }

    /// <summary>Line name → fax device name (FaxDevice.DeviceName). Empty: every device, named by its device name.</summary>
    public Dictionary<string, string> Lines { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Set the mapped devices to auto-answer after <see cref="RingsBeforeAnswer"/> rings with sending enabled.
    /// Needs the "manage configuration" fax right (normally administrators). Off: use the devices as configured.</summary>
    public bool ConfigureDevices { get; set; }

    public int RingsBeforeAnswer { get; set; } = 2;

    /// <summary>Directory received TIFFs are copied to.</summary>
    public string ReceiveDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "FaxRouter", "rx");

    /// <summary>Delete received faxes from the service's inbox archive once copied.</summary>
    public bool DeleteFromArchive { get; set; }

    /// <summary>The fax service retries failed sends on its own schedule. False (default): the first failed attempt
    /// cancels the job and is reported as a retryable failure, so the caller owns retries as with the other backends.</summary>
    public bool LetServiceRetry { get; set; }

    /// <summary>How often the queues and archives are checked.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Give up waiting for a send (the job is cancelled) after this long.</summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromMinutes(30);

    public Action<string>? Log { get; set; }
}

/// <summary>A received fax as the fax service recorded it. <see cref="CallerId"/> is the line's caller ID,
/// <see cref="RemoteIdent"/> the sender's TSID.</summary>
public sealed record WinFaxCallInfo(
    string Line,
    string DeviceName,
    string? CallerId,
    string? RemoteIdent,
    string MessageId,
    DateTimeOffset? Started);

public sealed record WinFaxReceiveResult(
    bool Success,
    bool Partial,
    int Pages,
    string ResultText,
    string? RemoteIdent,
    TimeSpan Duration,
    string? TiffPath);

/// <summary>Outcome of one send. <see cref="ExtendedStatus"/> is the service's FAX_JOB_EXTENDED_STATUS name
/// (BUSY, NO_ANSWER, ...) when the job failed.</summary>
public sealed record WinFaxSendResult(
    bool Success,
    bool Retryable,
    string? ExtendedStatus,
    string Reason,
    int Pages,
    string? RemoteIdent,
    TimeSpan Duration,
    string? JobId);

/// <summary>A fax device known to the service.</summary>
public sealed record WinFaxDevice(int Id, string DeviceName, string? ProviderUniqueName, int ReceiveMode, bool SendEnabled, string? Line);

/// <summary>The fax service or its COM API is missing or unusable. <see cref="Remedy"/> says how to fix it.</summary>
public sealed class WinFaxUnavailableException(string message, string remedy) : Exception($"{message} {remedy}")
{
    public string Remedy { get; } = remedy;
}
