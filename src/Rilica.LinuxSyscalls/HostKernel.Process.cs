using System.Runtime.InteropServices;

namespace Rilica.LinuxSyscalls;

/// <summary>What the process is to the system: its user, and the window that it is in.</summary>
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

    /// <summary>The size of the console's window, or zeros where the process has none, and on a system whose terminals are not known.</summary>
    public static (ushort Rows, ushort Columns) GetWindowSize()
    {
        if (!OperatingSystem.IsWindows())
        {
            return default;
        }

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
#pragma warning restore IDE1006
}
