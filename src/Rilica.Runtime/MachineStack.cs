using System.Globalization;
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
/// <para>The setting <see cref="SettingName"/> of the process says how many bytes a thread has. (In <c>runtimeconfig.json</c>
/// it is one of <c>configProperties</c>.) It counts from the first use on.</para>
/// </remarks>
public static unsafe class MachineStack
{
    /// <summary>The name of the setting for <see cref="Size"/>, as <see cref="AppContext"/> has it.</summary>
    public const string SettingName = "Rilica.MachineStackSize";

    // (a multiple of any platform's page)
    private const int Unit = 1 << 16;

    // No access is allowed to what is below and above. A function that takes more than is left of the stack goes past its
    // end in one step, and what it stores there first may be at the other end of what it took: below, there is more than
    // functions take at once. It is only addresses, and no memory
    internal const int GuardBelow = 1 << 26;
    private const int GuardAbove = 1 << 20;

    // What is above the first position. On a processor the frame of the caller is there, and some code reads of it without
    // use for it: more arguments than it was given, or as many bytes as a register has
    private const int Above = 1 << 12;

    [ThreadStatic]
    private static long t_position;

    // The memory is the thread's until it has ended, which only the garbage collector tells
    [ThreadStatic]
    private static Area? t_area;

    /// <summary>
    /// The bytes that a thread has. What is there of a function is little mostly: registers, and rows of a picture. On Linux and
    /// macOS they are as many as a thread of Linux has for all its functions, since the system gives memory only for what is
    /// used. Windows counts all that a program may use as used, for each thread, so there they are fewer.
    /// </summary>
    public static int Size => Area.Size;

    /// <summary>The bytes that a setting asks for, in whole units.</summary>
    /// <param name="setting">What the process has for it, a text or a number; null for nothing.</param>
    internal static int SizeOf(object? setting, int otherwise)
    {
        const int Most = 1 << 30;
        if (setting is null)
        {
            return otherwise;
        }

        return int.TryParse(Convert.ToString(setting, CultureInfo.InvariantCulture), NumberStyles.None, CultureInfo.InvariantCulture, out int size) && size is > 0 and <= Most
            ? (size + Unit - 1) & -Unit
            : throw new InvalidOperationException($"The setting {SettingName} is '{setting}', and not a number of bytes from 1 to {Most}.");
    }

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
        // (not beside the position: the JIT would ask there each time whether this was computed)
        public static readonly int Size = SizeOf(AppContext.GetData(SettingName), otherwise: OperatingSystem.IsWindows() ? 1 << 20 : 1 << 23);

        private static readonly nuint s_committed = (nuint)Size + Above, s_reserved = GuardBelow + s_committed + GuardAbove;

        // (what a thread may be thought to have used, so that those of ended threads are not kept too long)
        private const int Pressure = 1 << 18;

        private readonly byte* _reserved;

        public Area()
        {
            byte* reserved = VirtualMemory.Reserve(s_reserved);
            if (reserved is not null && !VirtualMemory.Commit(reserved + GuardBelow, s_committed))
            {
                VirtualMemory.Release(reserved, s_reserved);
                reserved = null;
            }

            // (a platform may have no memory without access: nothing tells of a stack that is too small there)
            _reserved = reserved;
            Address = reserved is not null ? reserved + GuardBelow : (byte*)NativeMemory.AlignedAlloc(s_committed, 16);

            // The collector sees none of it
            GC.AddMemoryPressure(Pressure);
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
                VirtualMemory.Release(_reserved, s_reserved);
            }

            GC.RemoveMemoryPressure(Pressure);
        }

        public byte* Address { get; }
    }
}
