using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>
/// Memory that programs have for the thread that runs them: their thread-local variables, and what a C library knows
/// about a thread. It is the thread's until it has ended, and is given back after that.
/// </summary>
public static unsafe class ThreadMemory
{
    // Nothing tells of a thread's end but the garbage collector, which finds that nobody has its static variables any
    // more, and what only they refer to
    [ThreadStatic]
    private static List<Area>? t_areas;

    /// <summary>Allocates zeroed memory for the thread that asks.</summary>
    /// <param name="alignment">What the address is to be a multiple of, a power of two.</param>
    public static void* AllocateZeroed(nuint size, nuint alignment)
    {
        // (a list with a place for it: once there is memory, nothing fails any more)
        var areas = t_areas ??= [];
        areas.EnsureCapacity(areas.Count + 1);
        var area = new Area(size, alignment);
        areas.Add(area);
        return area.Address;
    }

    private sealed class Area
    {
        private readonly nuint _size;

        public Area(nuint size, nuint alignment)
        {
            Address = NativeMemory.AlignedAlloc(size, Math.Max(alignment, 16));
            NativeMemory.Clear(Address, size);

            // The collector sees none of it, and would wait with a collection for as long as what it does see is small
            _size = Math.Max(size, 1);
            GC.AddMemoryPressure((long)_size);
        }

        ~Area()
        {
            // (one whose memory could not be allocated is found here as well)
            if (Address is not null)
            {
                NativeMemory.AlignedFree(Address);
                GC.RemoveMemoryPressure((long)_size);
            }
        }

        public void* Address { get; }
    }
}
