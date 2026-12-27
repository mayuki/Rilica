using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rilica.Runtime;

/// <summary>
/// The stack that code which was machine code has in each thread, where the program's pointers are addresses of the host.
/// Such code moves a stack pointer as it likes and hands on to other functions what is beside it, for which the variables
/// of a method are of no use. (A program with a memory of its own has its stack in that.)
/// </summary>
/// <remarks>
/// A function that C calls begins with <see cref="Enter"/> and leaves the position as it was, however it is left. What it
/// calls takes the memory below the position that it has set.
/// </remarks>
public static unsafe class MachineStack
{
    /// <summary>The bytes that a thread has: what machine code keeps there is registers, and rows of a picture at most.</summary>
    public const int Size = 1 << 20;

    // (no access is allowed to what is below: more than this at once nobody takes. A multiple of any platform's page)
    private const int Guard = 1 << 16;

    [ThreadStatic]
    private static long t_position;

    // The memory is the thread's until it has ended, which only the garbage collector tells
    [ThreadStatic]
    private static Area? t_area;

    /// <summary>Where the stack is used up to, in the thread that asks: what is above is in use, what is below is free.</summary>
    public static long Position
    {
        get => t_position;
        set => t_position = value;
    }

    /// <summary>The position, after the memory was allocated if it is the first time that the thread asks.</summary>
    public static long Enter()
    {
        long position = t_position;
        return position != 0 ? position : Begin();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Begin()
    {
        var area = t_area = new Area();
        return t_position = (long)area.Address + Size;
    }

    private sealed class Area
    {
        private readonly byte* _reserved;

        public Area()
        {
            byte* reserved = VirtualMemory.Reserve(Guard + Size);
            if (reserved is not null && !VirtualMemory.Commit(reserved + Guard, Size))
            {
                VirtualMemory.Release(reserved, Guard + Size);
                reserved = null;
            }

            // (a platform may have no memory without access: nothing tells of a stack that is too small there)
            _reserved = reserved;
            Address = reserved is not null ? reserved + Guard : (byte*)NativeMemory.AlignedAlloc(Size, 16);

            // The collector sees none of it
            GC.AddMemoryPressure(Size);
        }

        ~Area()
        {
            if (Address is null)
            {
                return;
            }

            if (_reserved is null)
            {
                NativeMemory.AlignedFree(Address);
            }
            else
            {
                VirtualMemory.Release(_reserved, Guard + Size);
            }

            GC.RemoveMemoryPressure(Size);
        }

        public byte* Address { get; }
    }
}
