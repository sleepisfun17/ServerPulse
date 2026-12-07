using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ServerPulse.Agent;

internal enum CounterKind { Integer, ByteRate, Percent, PercentRate }

internal sealed class PdhQuery(ILogger logger) : IDisposable
{
    private readonly List<PdhCounter> counters = [];
    private SafePdhQueryHandle? queryHandle;
    private long openRetryAfter;
    private bool openFailed;

    public PdhCounter Add(string path, CounterKind kind)
    {
        var counter = new PdhCounter(path, kind, logger);
        counters.Add(counter);
        return counter;
    }

    public void Remove(PdhCounter counter)
    {
        counter.Unbind();
        counters.Remove(counter);
    }

    public void Collect()
    {
        if (counters.Count == 0)
            return;

        if (queryHandle is null)
        {
            if (Environment.TickCount64 < openRetryAfter)
                return;

            var status = PdhNative.OpenQuery(null, 0, out var handle);
            if (status != 0 || handle.IsInvalid)
            {
                handle.Dispose();
                if (!openFailed)
                    logger.LogWarning("Could not open performance counter query (0x{Status:X8}).", status);
                openFailed = true;
                foreach (var counter in counters)
                    counter.RecordQueryFailure(status);
                openRetryAfter = Environment.TickCount64 + 30_000;
                return;
            }

            queryHandle = handle;
            if (openFailed)
                logger.LogInformation("Performance counter query recovered.");
            openFailed = false;
        }

        var anyBound = false;
        var now = Environment.TickCount64;
        foreach (var counter in counters)
            anyBound |= counter.TryBind(queryHandle, now);

        if (!anyBound)
            return;

        var queryStatus = PdhNative.CollectQueryData(queryHandle);
        var timestamp = Stopwatch.GetTimestamp();
        foreach (var counter in counters)
            counter.Read(queryStatus, timestamp, now);
    }

    public void Dispose() => queryHandle?.Dispose();
}

internal sealed class PdhCounter(string path, CounterKind kind, ILogger logger)
{
    private IntPtr handle;
    private long retryAfter;
    private int retryDelay = 5_000;
    private uint? errorStatus;
    private PdhNative.RawValue? previous;
    private long previousTimestamp;

    public double? Value { get; private set; }
    public long? Integer { get; private set; }
    public string? MissingReason { get; private set; } = DiagnosticReasons.WarmingUp;

    public void RecordQueryFailure(uint status) => MissingReason = DiagnosticReasons.FromPdh(status);

    public bool TryBind(SafePdhQueryHandle query, long now)
    {
        if (handle != IntPtr.Zero)
            return true;
        if (now < retryAfter)
            return false;

        var status = PdhNative.AddEnglishCounter(query, path, 0, out var counter);
        if (status != 0)
        {
            MarkUnavailable(status, now);
            return false;
        }

        handle = counter;
        return true;
    }

    public void Read(uint queryStatus, long timestamp, long now)
    {
        if (handle == IntPtr.Zero)
            return;

        if (queryStatus != 0)
        {
            MarkUnavailable(queryStatus, now);
            return;
        }

        var status = PdhNative.GetRawCounterValue(handle, out _, out var raw);
        if (status != 0 || !PdhNative.IsUsable(raw.Status))
        {
            MarkUnavailable(status != 0 ? status : raw.Status, now);
            return;
        }

        var old = previous;
        var oldTimestamp = previousTimestamp;
        previous = raw;
        previousTimestamp = timestamp;
        Value = null;
        Integer = null;

        switch (kind)
        {
            case CounterKind.Integer:
                if (raw.FirstValue >= 0)
                    Integer = raw.FirstValue;
                break;
            case CounterKind.ByteRate:
                if (old is { } before && raw.FirstValue >= before.FirstValue && raw.FirstValue >= 0 &&
                    before.FirstValue >= 0 && timestamp > oldTimestamp)
                {
                    Value = (raw.FirstValue - before.FirstValue) /
                        Stopwatch.GetElapsedTime(oldTimestamp, timestamp).TotalSeconds / 1_000_000;
                }
                break;
            case CounterKind.Percent:
                Value = ReadPercent(out var result);
                if (result != 0)
                {
                    MarkUnavailable(result, now);
                    return;
                }
                break;
            case CounterKind.PercentRate:
                if (old is { } previousRaw && raw.FirstValue >= previousRaw.FirstValue &&
                    raw.SecondValue > previousRaw.SecondValue)
                {
                    Value = ReadPercent(out var rateResult);
                    if (rateResult != 0)
                    {
                        MarkUnavailable(rateResult, now);
                        return;
                    }
                }
                break;
        }

        if (errorStatus is not null)
            logger.LogInformation("Performance counter recovered {CounterPath}.", path);
        MissingReason = Value is not null || Integer is not null ? null :
            kind is CounterKind.ByteRate or CounterKind.PercentRate ? DiagnosticReasons.WarmingUp : DiagnosticReasons.ReadFailed;
        errorStatus = null;
        retryDelay = 5_000;
    }

    public void Unbind()
    {
        if (handle != IntPtr.Zero)
            PdhNative.RemoveCounter(handle);
        handle = IntPtr.Zero;
        previous = null;
        Value = null;
        Integer = null;
    }

    private void MarkUnavailable(uint status, long now)
    {
        if (errorStatus != status)
            logger.LogWarning("Performance counter unavailable {CounterPath} (0x{Status:X8}).", path, status);
        errorStatus = status;
        Unbind();
        MissingReason = DiagnosticReasons.FromPdh(status);
        retryAfter = now + retryDelay;
        retryDelay = Math.Min(retryDelay * 2, 60_000);
    }

    private double? ReadPercent(out uint result)
    {
        const uint formatDouble = 0x00000200;
        const uint noScale = 0x00001000;
        result = PdhNative.GetFormattedCounterValue(handle, formatDouble | noScale, out _, out var sample);
        if (result == 0 && !PdhNative.IsUsable(sample.Status))
            result = sample.Status;
        return result == 0 && double.IsFinite(sample.Value) && sample.Value >= 0
            ? Math.Min(100, sample.Value)
            : null;
    }

}

internal sealed class SafePdhQueryHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private SafePdhQueryHandle() : base(ownsHandle: true) { }

    protected override bool ReleaseHandle() => PdhNative.CloseQuery(handle) == 0;
}

internal static class PdhNative
{
    internal const uint MoreData = 0x800007D2;
    internal const uint NoInstance = 0x800007D1;
    internal const uint InvalidHandle = 0xC0000BBC;
    internal const uint InvalidData = 0xC0000BC6;

    internal static bool IsUsable(uint status) => status is 0 or 1;

    [StructLayout(LayoutKind.Sequential)]
    internal struct RawValue
    {
        internal uint Status;
        internal uint FileTimeLow;
        internal uint FileTimeHigh;
        internal long FirstValue;
        internal long SecondValue;
        internal uint MultiCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FormattedValue
    {
        internal uint Status;
        internal double Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RawCounterItem
    {
        internal IntPtr Name;
        internal RawValue Value;
    }

    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    internal static extern uint OpenQuery(string? dataSource, nuint userData, out SafePdhQueryHandle query);

    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    internal static extern uint AddEnglishCounter(SafePdhQueryHandle query, string fullPath, nuint userData, out IntPtr counter);

    [DllImport("pdh.dll", EntryPoint = "PdhCollectQueryData", ExactSpelling = true)]
    internal static extern uint CollectQueryData(SafePdhQueryHandle query);

    [DllImport("pdh.dll", EntryPoint = "PdhGetRawCounterValue", ExactSpelling = true)]
    internal static extern uint GetRawCounterValue(IntPtr counter, out uint type, out RawValue value);

    [DllImport("pdh.dll", EntryPoint = "PdhGetRawCounterArrayW", ExactSpelling = true)]
    internal static extern uint GetRawCounterArray(IntPtr counter, ref uint bufferSize, out uint itemCount, IntPtr buffer);

    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterValue", ExactSpelling = true)]
    internal static extern uint GetFormattedCounterValue(IntPtr counter, uint format, out uint type, out FormattedValue value);

    [DllImport("pdh.dll", EntryPoint = "PdhRemoveCounter", ExactSpelling = true)]
    internal static extern uint RemoveCounter(IntPtr counter);

    [DllImport("pdh.dll", EntryPoint = "PdhCloseQuery", ExactSpelling = true)]
    internal static extern uint CloseQuery(IntPtr query);
}
