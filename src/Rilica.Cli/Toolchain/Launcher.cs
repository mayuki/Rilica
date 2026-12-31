using System.Text;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// The file that a build asked for when it linked a program: a script that starts the assembly beside it, so that the build
/// can run what it has made.
/// </summary>
internal static class Launcher
{
    /// <summary>What tells such a script from others, and from the inputs of a link.</summary>
    private const string Beginning = "#!/bin/sh\n# Made by rilica: ";

    /// <summary>Whether a file is one.</summary>
    public static bool IsOne(ReadOnlySpan<byte> data) => data.StartsWith(Encoding.UTF8.GetBytes(Beginning));

    /// <summary>The script for a program.</summary>
    /// <remarks>
    /// <para>
    /// The assembly is beside the script, or beside what it is a symbolic link to, and is looked for nowhere else: a path of the
    /// build in the script would start an old program after the directory was copied.
    /// </para>
    /// <para>
    /// Builds also link to a name of their own and rename the file. An assembly under the new name may then be of an earlier
    /// link, and one under the old name of a later one, so the script knows its own by what <c>cksum</c> says of it. A script
    /// that has its name yet does not look: the linker writes both at once.
    /// </para>
    /// </remarks>
    /// <param name="name">The name of the assembly's file without <c>.dll</c>.</param>
    /// <param name="checksum">What <see cref="ChecksumOf"/> says of the assembly.</param>
    public static string TextFor(string name, string checksum) =>
        $$"""
        {{Beginning}}starts the .NET assembly beside this file
        n='{{name.Replace("'", @"'\''", StringComparison.Ordinal)}}'
        c='{{checksum}}'
        beside() {
            p=$1.dll
            [ "${1##*/}" != "$n" ] || { [ -f "$p" ]; return; }
            [ -f "$p" ] && [ "$(cksum < "$p")" = "$c" ] && return
            p=${1%/*}/$n.dll
            [ "$p" != "$1/$n.dll" ] || p=$n.dll
            [ -f "$p" ] && [ "$(cksum < "$p")" = "$c" ]
        }
        if ! beside "$0" && ! { [ -L "$0" ] && beside "$(readlink -f -- "$0")"; }; then
            echo "$0: $n.dll of the link that made this launcher is not beside it: copy it and its .runtimeconfig.json together with this file" >&2
            exit 127
        fi
        d=dotnet
        command -v dotnet >/dev/null 2>&1 || d=${DOTNET_ROOT:+$DOTNET_ROOT/dotnet}
        [ -n "$d" ] || { echo "$0: dotnet is not on PATH and DOTNET_ROOT is not set" >&2; exit 127; }
        exec "$d" "$p" "$@"

        """;

    /// <summary>What the command <c>cksum</c> of POSIX says of data that it reads from its input: a CRC, and how many bytes there are.</summary>
    internal static string ChecksumOf(ReadOnlySpan<byte> data)
    {
        const uint polynomial = 0x04C11DB7;
        Span<uint> table = stackalloc uint[256];
        for (int i = 0; i < table.Length; i++)
        {
            uint remainder = (uint)i << 24;
            for (int bit = 0; bit < 8; bit++)
            {
                remainder = (remainder << 1) ^ (remainder >> 31 != 0 ? polynomial : 0);
            }

            table[i] = remainder;
        }

        uint crc = 0;
        foreach (byte value in data)
        {
            crc = (crc << 8) ^ table[(int)(crc >> 24) ^ value];
        }

        // (the length is part of it, the lowest byte first)
        for (int length = data.Length; length != 0; length >>= 8)
        {
            crc = (crc << 8) ^ table[(int)(crc >> 24) ^ (length & 0xFF)];
        }

        return $"{~crc} {data.Length}";
    }

    /// <summary>Writes the script for a program, as a file that may be run by whom the user lets run new programs.</summary>
    /// <param name="path">The script.</param>
    /// <param name="assembly">The assembly, which is there.</param>
    public static void Write(string path, string assembly)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode run = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            const UnixFileMode readAndWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
            options.UnixCreateMode = run | readAndWrite; // (the system takes from it what the umask has)
        }

        using var stream = new FileStream(path, options);
        stream.Write(Encoding.UTF8.GetBytes(TextFor(Path.GetFileNameWithoutExtension(assembly), ChecksumOf(File.ReadAllBytes(assembly)))));
    }
}
