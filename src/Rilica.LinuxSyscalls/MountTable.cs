namespace Rilica.LinuxSyscalls;

/// <summary>Which places of a program are in which file system (<see cref="ProgramOptions.Mounts"/>). It is made before the program begins, and does not change.</summary>
internal sealed class MountTable
{
    /// <summary>A place that is not the system's own.</summary>
    /// <param name="Names">The names from the root down, without a link among them.</param>
    /// <param name="Files">What is there, or null for what the program finds there without any mounts.</param>
    /// <param name="Number">Which one of the table it is.</param>
    public sealed record Mount(string[] Names, ProgramFileSystem? Files, int Number)
    {
        /// <summary>How each name is told from others: as the file system does that it is in.</summary>
        public required StringComparison[] Comparisons { get; init; }

        /// <summary>Whether the first names of a path are this place's, as far as either has names.</summary>
        public bool IsOnWay(ReadOnlySpan<string> names)
        {
            for (int i = 0; i < Math.Min(names.Length, Names.Length); i++)
            {
                if (!names[i].Equals(Names[i], Comparisons[i]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private readonly List<Mount> _mounts = [];

    public Mount this[int number] => _mounts[number];

    /// <summary>Adds a place. One that is there already has the new file system from then on.</summary>
    public void Add(string[] names, ProgramFileSystem? files)
    {
        if (_mounts.FindIndex(mount => mount.Names.AsSpan().SequenceEqual(names)) is >= 0 and var same)
        {
            _mounts[same] = _mounts[same] with { Files = files };
            return;
        }

        var comparisons = new StringComparison[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            // (the files of Windows and of macOS are most often found by names in capitals too)
            bool isOfSystem = Find(names.AsSpan(0, i))?.Files is null or DirectoryFileSystem;
            comparisons[i] = isOfSystem && !OperatingSystem.IsLinux() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        }

        _mounts.Add(new(names, files, _mounts.Count) { Comparisons = comparisons });
    }

    /// <summary>The place that a path is in, or null where it is among the system's own files.</summary>
    public Mount? Find(ReadOnlySpan<string> names)
    {
        Mount? found = null;
        foreach (var mount in _mounts)
        {
            if (mount.Names.Length <= names.Length && (found is null || mount.Names.Length > found.Names.Length) && mount.IsOnWay(names))
            {
                found = mount;
            }
        }

        return found;
    }

    /// <summary>The path that the program has for one of the system's which is in a directory that is mounted, or null for any other.</summary>
    public string? PathOf(string hostPath)
    {
        string? path = null;
        int longest = 0;
        foreach (var mount in _mounts)
        {
            if (mount.Files is DirectoryFileSystem directory && directory.NamesOf(hostPath) is { } names && directory.FullName.Length > longest)
            {
                (path, longest) = ("/" + string.Join('/', [.. mount.Names, .. names]), directory.FullName.Length);
            }
        }

        return path;
    }

    /// <summary>Whether something is mounted at a path or below it.</summary>
    public bool IsOnWay(string[] names) => _mounts.Exists(mount => mount.Names.Length >= names.Length && mount.IsOnWay(names));

    /// <summary>The places in a directory itself, each with its name there.</summary>
    public IEnumerable<string> NamesIn(string[] directory) =>
        _mounts.Where(mount => mount.Names.Length == directory.Length + 1 && mount.IsOnWay(directory)).Select(static mount => mount.Names[^1]);
}
