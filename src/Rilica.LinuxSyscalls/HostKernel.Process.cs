using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Rilica.LinuxSyscalls;

/// <summary>What the process is to the system: its user.</summary>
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

    /// <summary>What macOS knows of a user (<c>struct passwd</c>).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct UserOfMacOS
    {
        public byte* Name, Password;
        public uint User, Group;
        public long Change;
        public byte* Class, FullName, Directory, Shell;
        public long End;
    }

    /// <summary>
    /// The line that Linux has in <c>/etc/passwd</c> for a user, or null for one that macOS does not know. Its own file has only the users of its
    /// services: all others are known by its directory service, which a C library for Linux does not ask.
    /// </summary>
    public static string? LineOfUserOfMacOS(uint user)
    {
        const int Room = 4096;
        byte* buffer = stackalloc byte[Room];
        UserOfMacOS found;
        UserOfMacOS* result = null;
        return getpwuid_r(user, &found, buffer, Room, &result) != 0 || result == null ? null
            : string.Join(':', Text(found.Name), "*", user, found.Group, Text(found.FullName), Text(found.Directory), Text(found.Shell));

        static string Text(byte* text) => (Marshal.PtrToStringUTF8((nint)text) ?? "").Replace(':', ' ').Replace('\n', ' ');
    }

    /// <summary>Fills a span with random bytes of the system's generator, which are fit for keys.</summary>
    /// <remarks>
    /// <see cref="RandomNumberGenerator"/> gives the same, but loads OpenSSL on Linux for it, which takes 2 to 3 ms at the start of every program and library.
    /// </remarks>
    public static void FillWithRandom(Span<byte> bytes)
    {
        if (OperatingSystem.IsMacOS())
        {
            fixed (byte* start = bytes)
            {
                arc4random_buf(start, (nuint)bytes.Length);
            }

            return;
        }

        if (!OperatingSystem.IsLinux())
        {
            FillWithRandomOfDotNet(bytes);
            return;
        }

        while (!bytes.IsEmpty)
        {
            nint given;
            fixed (byte* start = bytes)
            {
                given = getrandom(start, (nuint)bytes.Length, flags: 0);
            }

            if (given >= 0)
            {
                bytes = bytes[(int)given..];
            }
            else if (Marshal.GetLastPInvokeError() != Interrupted)
            {
                // (it has another way or says why there is none: where no call of the process is let through, as in some sandboxes, OpenSSL fails too)
                FillWithRandomOfDotNet(bytes);
                return;
            }
        }
    }

    /// <summary>(By itself, since the JIT loads what a method uses before it runs.)</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FillWithRandomOfDotNet(Span<byte> bytes) => RandomNumberGenerator.Fill(bytes);

#pragma warning disable IDE1006 // The names are the C library's
    [LibraryImport("libc", SetLastError = true)]
    private static partial nint getrandom(byte* bytes, nuint count, uint flags);

    [LibraryImport("libc")]
    private static partial void arc4random_buf(byte* bytes, nuint count);

    [LibraryImport("libc")]
    private static partial int getpwuid_r(uint user, UserOfMacOS* found, byte* buffer, nuint size, UserOfMacOS** result);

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
