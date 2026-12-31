namespace Rilica.LinuxSyscalls;

internal static unsafe partial class HostKernel
{
    /// <summary>
    /// The directory of memory that has a name (<c>shm_open</c>, <c>sem_open</c>), which Linux has at <c>/dev/shm</c>, for the systems
    /// that have none: one among the temporary files, which the programs of one user have in common. What is in it is kept until
    /// a program unlinks it.
    /// </summary>
    private static class NamedMemory
    {
        // (where all users have one directory for temporary files, as macOS' "/tmp", each has one of these)
        public static readonly string Directory = Path.Join(TemporaryDirectory, OperatingSystem.IsWindows() ? "rilica-shm" : $"rilica-shm-{geteuid()}");
    }

    /// <summary>
    /// Makes that directory, unless it is there: its path, or null where it is somebody else's. It is made anew where somebody has
    /// tidied up the temporary files while the program runs.
    /// </summary>
    public static string? MakeDirectoryOfNamedMemory() => MakeDirectoryOfTheUser(NamedMemory.Directory);

    /// <summary>Makes a directory for the user alone, unless it is there: its path, or null where others may use it.</summary>
    internal static string? MakeDirectoryOfTheUser(string directory)
    {
        const int OnlyForTheUser = 0b111_000_000, NoFollow = 0x100, Kind = 0xf000, IsDirectory = 0x4000, OfOthers = 0b111_111;
        MakeDirectory(directory, OnlyForTheUser);
        if (OperatingSystem.IsWindows())
        {
            return directory;
        }

        // Its name can be known beforehand, and somebody else may have made it, or a link to a place of the user's
        return GetStatus(directory, NoFollow, out var status) == 0
            && status.User == geteuid() && (status.Mode & (Kind | OfOthers)) == IsDirectory ? directory : null;
    }
}
