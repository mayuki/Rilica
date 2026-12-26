using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

/// <summary>What the process is to the system: its user, and the terminal that it is in.</summary>
internal static unsafe partial class HostKernel
{
    /// <summary>Whether the system has numbers for users, and tells whose a file is.</summary>
    public static bool HasUsers => (s_isLinux || s_isMacOS) && HasStatus;

    /// <summary>The numbers of the process's user and group, and of those by whose rights it runs.</summary>
    public static (uint User, uint EffectiveUser, uint Group, uint EffectiveGroup) GetUser() => (getuid(), geteuid(), getgid(), getegid());

    /// <summary>Gives the further groups of the user: how many there are, or an error.</summary>
    /// <param name="groups">Where to put them. Nothing, to be told how many there are.</param>
    public static long GetGroups(Span<uint> groups)
    {
        fixed (uint* start = groups)
        {
            return Answer(getgroups(groups.Length, start));
        }
    }

    /// <summary>The size of the terminal of one of the process's standard descriptors, or zeros where it is not known.</summary>
    public static (ushort Rows, ushort Columns) GetWindowSize(int descriptor)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return ((ushort)Console.WindowHeight, (ushort)Console.WindowWidth);
            }
            catch (IOException)
            {
                // The process has no console but for this descriptor
                return default;
            }
        }

        // (not by .NET, which takes hold of a terminal when it is asked for its size, and writes to it)
        const uint OnLinux = 0x5413, OnMacOS = 0x40087468;
        WindowSize size = default;
        int result = s_isLinux ? ioctl(descriptor, OnLinux, &size)
            : !s_isMacOS ? -1
            : RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? ioctl(descriptor, OnMacOS, 0, 0, 0, 0, 0, 0, &size)
            : ioctl(descriptor, OnMacOS, &size);
        return result == -1 ? default : (size.Rows, size.Columns);
    }

    /// <summary><c>struct winsize</c>, the same on Linux and on macOS.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowSize
    {
        public ushort Rows, Columns, Width, Height;
    }

#pragma warning disable IDE1006 // The names are the C library's
    [LibraryImport("libc")]
    private static partial uint getuid();

    [LibraryImport("libc")]
    private static partial uint geteuid();

    [LibraryImport("libc")]
    private static partial uint getgid();

    [LibraryImport("libc")]
    private static partial uint getegid();

    [LibraryImport("libc", SetLastError = true)]
    private static partial int getgroups(int count, uint* groups);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(int descriptor, nuint request, void* argument);

    // (what a function takes without naming it is on the stack on Apple's Arm64, behind the registers for what it names)
    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(int descriptor, nuint request, nint c, nint d, nint e, nint f, nint g, nint h, void* argument);
#pragma warning restore IDE1006
}
