using System.ComponentModel;
using System.Management;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

internal sealed class CollectionDiagnostics
{
    private const int MaxEntries = 64;
    private readonly List<MetricDiagnostic> entries = [];

    public void Report(string metric, string? subject, string reason, DateTimeOffset observedAt)
    {
        if (entries.Count < MaxEntries)
            entries.Add(new MetricDiagnostic(metric, subject, reason, observedAt));
    }

    public void AddRange(IReadOnlyList<MetricDiagnostic> diagnostics)
    {
        for (var index = 0; index < diagnostics.Count && entries.Count < MaxEntries; index++)
            entries.Add(diagnostics[index]);
    }

    public MetricDiagnostic[] ToArray() => entries.ToArray();
}

internal static class DiagnosticReasons
{
    public const string WarmingUp = "warmingUp";
    public const string ProviderMissing = "providerMissing";
    public const string AccessDenied = "accessDenied";
    public const string ReadFailed = "readFailed";

    public static string FromPdh(uint status) => status switch
    {
        5 or 0x80070005 or 0xC0000BDB => AccessDenied,
        0x800007D1 or 0x800007D5 or 0xC0000BB8 or 0xC0000BB9 => ProviderMissing,
        _ => ReadFailed
    };

    public static string FromWin32(int error) => error switch
    {
        5 => AccessDenied,
        2 or 3 or 1060 => ProviderMissing,
        _ => ReadFailed
    };

    public static string FromException(Exception exception) => exception switch
    {
        UnauthorizedAccessException => AccessDenied,
        Win32Exception native => FromWin32(native.NativeErrorCode),
        ManagementException { ErrorCode: ManagementStatus.AccessDenied } => AccessDenied,
        ManagementException { ErrorCode: ManagementStatus.InvalidNamespace or ManagementStatus.InvalidClass
            or ManagementStatus.NotFound or ManagementStatus.ProviderNotFound } => ProviderMissing,
        { HResult: unchecked((int)0x80070005) } => AccessDenied,
        { InnerException: Win32Exception native } => FromWin32(native.NativeErrorCode),
        _ => ReadFailed
    };
}
