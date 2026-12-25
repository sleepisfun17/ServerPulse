namespace ServerPulse.Agent;

internal sealed class AgentSettings
{
    public string HubUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    /// <summary>SHA-256 fingerprint (hex) of the Hub certificate. When set, only that exact certificate is trusted for HTTPS.</summary>
    public string HubCertificateSha256 { get; set; } = "";
    public string NodeRole { get; set; } = "General";
    public int SampleIntervalSeconds { get; set; } = 5;
    public int RoleIntervalSeconds { get; set; } = 20;
    public bool EnableHyperV { get; set; }
    public bool EnableSqlMetrics { get; set; }
    public bool EnableFileServerMetrics { get; set; }
    public bool EnableThermalMetrics { get; set; }
    /// <summary>Graphics adapter usage and memory (any brand). On by default; it costs one small WMI query per sample.</summary>
    public bool EnableGpuMetrics { get; set; } = true;
    /// <summary>Health, temperature and wear of physical drives. On by default; read every five minutes.</summary>
    public bool EnablePhysicalDiskMetrics { get; set; } = true;
    /// <summary>CPU temperature and GPU temperature, power and fan through LibreHardwareMonitor. CPU temperature needs the PawnIO driver.</summary>
    public bool EnableHardwareSensors { get; set; } = true;
    /// <summary>When false, this Agent never asks the Hub for updates and never applies one. The Hub cannot change it.</summary>
    public bool AllowRemoteUpdates { get; set; } = true;
    public string SqlInstanceName { get; set; } = "MSSQLSERVER";
    public string[] Services { get; set; } = [];

    /// <summary>The pinned Hub certificate hash, or null when no valid pin is configured (pins ignore case, colons and spaces).</summary>
    public byte[]? CertificatePin
    {
        get
        {
            var hex = new string((HubCertificateSha256 ?? "").Where(c => c is not (':' or ' ' or '-')).ToArray());
            return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? Convert.FromHexString(hex) : null;
        }
    }

    public HubEndpoints ValidateAndGetHubEndpoints()
    {
        if (!Uri.TryCreate(HubUrl, UriKind.Absolute, out var hub) || hub.UserInfo.Length > 0 ||
            hub.Query.Length > 0 || hub.Fragment.Length > 0 ||
            (hub.Scheme != Uri.UriSchemeHttps && (hub.Scheme != Uri.UriSchemeHttp || !hub.IsLoopback)))
        {
            throw new InvalidOperationException("Agent:HubUrl must use HTTPS, or HTTP on loopback for local testing.");
        }

        if (CertificatePin is null && !string.IsNullOrWhiteSpace(HubCertificateSha256))
            throw new InvalidOperationException("Agent:HubCertificateSha256 must be a 64-digit hexadecimal SHA-256 fingerprint.");

        if (string.IsNullOrWhiteSpace(ApiKey) || ApiKey.Any(character => character is < '!' or > '~'))
            throw new InvalidOperationException("Agent:ApiKey must contain printable ASCII characters without spaces.");

        if (string.IsNullOrWhiteSpace(NodeRole) || NodeRole.Length > 128)
            throw new InvalidOperationException("Agent:NodeRole must contain 1–128 characters.");

        if (SampleIntervalSeconds is < 1 or >= 15)
            throw new InvalidOperationException("Agent:SampleIntervalSeconds must be 1–14 seconds for the Hub's 15-second offline threshold.");

        if (RoleIntervalSeconds is < 15 or > 30)
            throw new InvalidOperationException("Agent:RoleIntervalSeconds must be 15–30 seconds.");

        if (EnableSqlMetrics && (string.IsNullOrWhiteSpace(SqlInstanceName) || SqlInstanceName.Length > 128 ||
            SqlInstanceName.IndexOfAny(['\\', '(', ')', '*', '/', ':', '#']) >= 0))
        {
            throw new InvalidOperationException("Agent:SqlInstanceName must be a local SQL Server instance name.");
        }

        if (Services is null || Services.Any(name => string.IsNullOrWhiteSpace(name) || name.Trim().Length > 256))
            throw new InvalidOperationException("Each Agent:Services name must contain 1–256 characters.");

        var baseUri = new Uri(hub.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        return new HubEndpoints(new Uri(baseUri, "api/ingest"), new Uri(baseUri, "api/agent/check"));
    }
}

internal sealed record HubEndpoints(Uri IngestUrl, Uri CheckUrl);
