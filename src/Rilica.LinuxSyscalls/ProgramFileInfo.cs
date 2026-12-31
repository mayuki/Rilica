namespace Rilica.LinuxSyscalls;

/// <summary>What programs are told of a file or a directory of a <see cref="CustomFileSystem"/> (<c>stat</c>).</summary>
public readonly record struct ProgramFileInfo
{
    /// <summary>Whether it is a directory.</summary>
    public bool IsDirectory { get; init; }

    /// <summary>How many bytes are in the file.</summary>
    public long Length { get; init; }

    /// <summary>When it was changed last. It is the beginning of 1970 where it is not set.</summary>
    public DateTimeOffset LastWriteTime { get; init; }

    /// <summary>What may be done with it, or null for the usual: <c>0755</c> for a directory, and <c>0644</c> for a file.</summary>
    public UnixFileMode? Mode { get; init; }

    /// <summary>What a symbolic link leads to, from the directory that it is in or from the program's root, or null for anything but a link.</summary>
    public string? LinkTarget { get; init; }
}
