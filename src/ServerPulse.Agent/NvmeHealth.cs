using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ServerPulse.Agent;

/// <summary>What an NVMe drive says about itself in its SMART / Health log page.</summary>
internal sealed record NvmeHealthLog(double? TemperatureCelsius, double WearPercent, long? PowerOnHours);

/// <summary>
/// Reads the NVMe health log through the Windows storage driver. Windows' own reliability counters often leave the wear and
/// hours of NVMe drives empty or at 0. The request only reads and needs no write access to the drive.
/// </summary>
internal static class NvmeHealth
{
    internal const int LogLength = 512;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int QueryHeader = 8; // PropertyId and QueryType, or Version and Size in the answer.
    private const int ProtocolData = 40; // STORAGE_PROTOCOL_SPECIFIC_DATA

    public static NvmeHealthLog? Read(string diskNumber)
    {
        if (!uint.TryParse(diskNumber, out var number))
            return null;
        using var handle = CreateFile($@"\\.\PhysicalDrive{number}", 0, FileShare.ReadWrite, 0, FileMode.Open, 0, 0);
        if (handle.IsInvalid)
            return null;

        var buffer = new byte[QueryHeader + ProtocolData + LogLength];
        WriteUInt32(buffer, 0, 50); // StorageDeviceProtocolSpecificProperty
        WriteUInt32(buffer, 4, 0); // PropertyStandardQuery
        WriteUInt32(buffer, 8, 3); // ProtocolTypeNvme
        WriteUInt32(buffer, 12, 2); // NVMeDataTypeLogPage
        WriteUInt32(buffer, 16, 2); // SMART / Health Information
        WriteUInt32(buffer, 24, ProtocolData); // ProtocolDataOffset
        WriteUInt32(buffer, 28, LogLength); // ProtocolDataLength
        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, buffer, (uint)buffer.Length, buffer, (uint)buffer.Length, out var returned, 0))
            return null;

        var offset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(24));
        var length = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(28));
        return offset == ProtocolData && length >= LogLength && returned >= buffer.Length
            ? Parse(buffer.AsSpan(QueryHeader + ProtocolData, LogLength))
            : null;
    }

    /// <summary>Null when the page is empty, which some drivers return instead of an error.</summary>
    internal static NvmeHealthLog? Parse(ReadOnlySpan<byte> log)
    {
        if (log.Length < LogLength || !log.ContainsAnyExcept((byte)0))
            return null;
        var kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log[1..]);
        var hours = BinaryPrimitives.ReadUInt64LittleEndian(log[128..]);
        return new NvmeHealthLog(
            kelvin is > 273 and < 528 ? kelvin - 273 : null,
            // The drive may count past 100 once its rated life is over.
            Math.Min((int)log[5], 100),
            hours <= 10_000_000 ? (long)hours : null);
    }

    private static void WriteUInt32(byte[] buffer, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), value);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, [In] byte[] input, uint inputSize, [Out] byte[] output, uint outputSize, out uint returned, nint overlapped);
}
