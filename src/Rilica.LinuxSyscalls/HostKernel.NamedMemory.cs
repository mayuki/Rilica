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
        private const int OnlyForTheUser = 0b111_000_000;

        // (where all users have one directory for temporary files, as macOS' "/tmp", each has one of these)
        private static readonly string s_directory =
            Path.Join(TemporaryDirectory, OperatingSystem.IsWindows() ? "rilica-shm" : $"rilica-shm-{geteuid()}");

        private static readonly string s_aside = s_directory + "-removed";

        static NamedMemory()
        {
            // What programs have left there that ended with it in their memory. Of what is in another's yet nothing is deleted
            if (OperatingSystem.IsWindows() && Directory.Exists(s_aside))
            {
                foreach (string file in Directory.GetFiles(s_aside))
                {
                    HostKernel.Delete(file);
                }
            }
        }

        public static string? MakeDirectory()
        {
            // (each time: whoever tidies up temporary files may take it away while a program runs)
            HostKernel.MakeDirectory(s_directory, OnlyForTheUser);
            if (OperatingSystem.IsWindows())
            {
                return s_directory;
            }

            // Its name can be known beforehand, and somebody else may have made it, or a link to a place of the user's
            const int NoFollow = 0x100, Kind = 0xf000, IsDirectory = 0x4000, OfOthers = 0b111_111;
            return GetStatus(s_directory, NoFollow, out var status) == 0
                && status.User == geteuid() && (status.Mode & (Kind | OfOthers)) == IsDirectory ? s_directory : null;
        }

        public static long Delete(string path)
        {
            long result = HostKernel.Delete(path);
            if (!s_isWindows || result is not (-(long)LinuxErrno.Access or -(long)LinuxErrno.Busy))
            {
                return result;
            }

            // Windows deletes no file that is in the memory of a process, which "sem_open" asks for each time that it makes a
            // semaphore. It does let the file have another name
            HostKernel.MakeDirectory(s_aside, OnlyForTheUser);
            string aside = Path.Join(s_aside, Path.GetRandomFileName());
            if (!TryRename(path, aside))
            {
                return result;
            }

            lock (s_setAside)
            {
                s_setAside.Add(aside);
            }

            return 0;
        }
    }

    /// <summary>
    /// Files that this process has unlinked while they were in somebody's memory, by the names that they have since
    /// (<see cref="NamedMemory.Delete"/>), and at once the lock of the list.
    /// </summary>
    private static readonly List<string> s_setAside = [];

    /// <summary>Deletes those of them that are in no memory any more.</summary>
    private static void DeleteSetAside()
    {
        lock (s_setAside)
        {
            s_setAside.RemoveAll(static file => Delete(file) is 0 or -(long)LinuxErrno.NoEntry);
        }
    }

    /// <summary>
    /// Makes the directory of memory that has a name, unless it is there: its path, or null where somebody else has made it
    /// (<see cref="NamedMemory"/>).
    /// </summary>
    public static string? MakeDirectoryOfNamedMemory() => NamedMemory.MakeDirectory();

    /// <summary>Takes away the name of a file in that directory, also of one that is in the memory of a process: 0, or an error.</summary>
    public static long DeleteNamedMemory(string path) => NamedMemory.Delete(path);
}
