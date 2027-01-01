using System.Runtime.InteropServices;

namespace ServerPulse.Agent;

/// <summary>One performance counter for all of its instances, whose names are not known in advance.</summary>
internal sealed class WildcardCounter(string path)
{
    private const int MaxBufferSize = 256 * 1024;
    private IntPtr counter;
    private uint bindingStatus;

    public bool TryBind(SafePdhQueryHandle query)
    {
        if (counter != IntPtr.Zero)
            return true;

        bindingStatus = PdhNative.AddEnglishCounter(query, path, 0, out var handle);
        if (bindingStatus == 0)
            counter = handle;

        return counter != IntPtr.Zero;
    }

    public unsafe CounterRows Read()
    {
        if (counter == IntPtr.Zero)
            return Failed(bindingStatus);

        // PDH requests a fresh size probe if instances change between the two calls.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            uint size = 0;
            var status = PdhNative.GetRawCounterArray(counter, ref size, out _, IntPtr.Zero);
            if (status != PdhNative.MoreData)
                return Failed(status == 0 ? PdhNative.NoInstance : status);
            if (size == 0 || size > MaxBufferSize)
                return Failed(PdhNative.InvalidData);

            var capacity = size;
            var memory = Marshal.AllocHGlobal((int)size);
            try
            {
                status = PdhNative.GetRawCounterArray(counter, ref size, out var count, memory);
                if (status == PdhNative.MoreData)
                    continue;
                if (status != 0)
                    return Failed(status);
                if (count > capacity / sizeof(PdhNative.RawCounterItem))
                    return Failed(PdhNative.InvalidData);

                var result = new Dictionary<string, PdhNative.RawValue>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in new ReadOnlySpan<PdhNative.RawCounterItem>(memory.ToPointer(), (int)count))
                {
                    var name = Marshal.PtrToStringUni(row.Name);
                    if (!string.IsNullOrWhiteSpace(name) && name.Length <= 256)
                        result.TryAdd(name, row.Value);
                }

                return result.Count == 0 ? Failed(PdhNative.NoInstance) : new CounterRows(result, null);
            }
            finally
            {
                Marshal.FreeHGlobal(memory);
            }
        }

        return Failed(PdhNative.MoreData);
    }

    public void Clear() => counter = IntPtr.Zero;

    private static CounterRows Failed(uint status) => new([], DiagnosticReasons.FromPdh(status));
}

internal sealed record CounterRows(Dictionary<string, PdhNative.RawValue> Values, string? Failure);
