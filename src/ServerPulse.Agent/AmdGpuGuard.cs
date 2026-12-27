using System.Reflection;
using LibreHardwareMonitor.Hardware;

namespace ServerPulse.Agent;

/// <summary>
/// Makes LibreHardwareMonitor 0.9.6 safe with AMD cards. It reads them from memory that the graphics driver shares and takes back
/// when it restarts, and asks for the frame rate of a session the driver may have dropped. Either ends the whole process with an
/// AccessViolationException, which .NET cannot catch. With both turned off the library asks the driver for a copy of the same
/// readings (ADL2_New_QueryPMLogData_Get).
/// </summary>
internal static class AmdGpuGuard
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly Assembly Library = typeof(Computer).Assembly;
    private static readonly Type? Gpu = Library.GetType("LibreHardwareMonitor.Hardware.Gpu.AmdGpu");
    private static readonly Type? Adl = Library.GetType("LibreHardwareMonitor.Interop.AtiAdlxx");
    private static readonly FieldInfo? LogStarted = Gpu?.GetField("_pmLogStarted", Hidden);
    private static readonly FieldInfo? FramesStarted = Gpu?.GetField("_frameMetricsStarted", Hidden);
    private static readonly FieldInfo? Answered = Gpu?.GetField("_overdrive8LogExists", Hidden);
    private static readonly FieldInfo? Context = Gpu?.GetField("_context", Hidden);
    private static readonly FieldInfo? Device = Gpu?.GetField("_device", Hidden);
    private static readonly FieldInfo? Adapter = Gpu?.GetField("_adapterInfo", Hidden);
    private static readonly FieldInfo? Index = Adapter?.FieldType.GetField("AdapterIndex", Hidden);
    private static readonly MethodInfo? StopLog = Adl?.GetMethod("ADL2_Adapter_PMLog_Stop", Hidden);
    private static readonly MethodInfo? StopFrames = Adl?.GetMethod("ADL2_Adapter_FrameMetrics_Stop", Hidden);

    /// <summary>False when another version of the library has different internals; a test checks this.</summary>
    public static bool Fits =>
        LogStarted?.FieldType == typeof(bool) && FramesStarted?.FieldType == typeof(bool) && Answered?.FieldType == typeof(bool) &&
        Context != null && Device != null && Index != null && StopLog?.GetParameters().Length == 3 && StopFrames?.GetParameters().Length == 3;

    /// <summary>Call once for every device after Computer.Open and before its first Update.</summary>
    /// <returns>False if the card must not be read at all, because it cannot be done safely.</returns>
    public static bool Apply(IHardware hardware)
    {
        if (hardware.HardwareType != HardwareType.GpuAmd) return true;
        if (!Fits || hardware.GetType() != Gpu) return false;
        object? context = Context!.GetValue(hardware), index = Index!.GetValue(Adapter!.GetValue(hardware));
        // The flag first: from then on the library never touches the shared memory, whatever the driver answers.
        if (LogStarted!.GetValue(hardware) is true)
        {
            LogStarted.SetValue(hardware, false);
            StopLog!.Invoke(null, [context, index, Device!.GetValue(hardware)]);
        }
        if (FramesStarted!.GetValue(hardware) is true)
        {
            FramesStarted.SetValue(hardware, false);
            StopFrames!.Invoke(null, [context, index, 0]);
        }
        return true;
    }

    /// <summary>After an Update: whether the driver answered. The library keeps the old numbers when it does not, so they would freeze.</summary>
    public static bool HasAnswer(IHardware hardware) => hardware.GetType() != Gpu || Answered?.GetValue(hardware) is true;
}
