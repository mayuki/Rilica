using System.Text;
using System.Text.RegularExpressions;

namespace Rilica.Cli.Toolchain;

/// <summary>
/// The file that a build asked for when it linked a program: a script that starts the assembly beside it, so that the build
/// can run what it has made.
/// </summary>
internal static partial class Launcher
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
    /// Builds also link to a name of their own and rename the file, or install the script alone. An assembly under the new name
    /// may then be of an earlier link, and one under the old name of a later one, so the script knows its own by what
    /// <c>cksum</c> says of it.
    /// </para>
    /// <para>
    /// Cargo links in a directory such as <c>deps</c>, and has the script alone under the program's own name above it. The copy of the assembly there
    /// (<see cref="CargoProgram"/>) is of the last link, and Cargo may go back to an earlier one without another.
    /// </para>
    /// </remarks>
    /// <param name="name">The name of the assembly's file without <c>.dll</c>.</param>
    /// <param name="ofCargo">The names that Cargo has for the program, or null if it is none of Cargo's.</param>
    /// <param name="checksum">What <see cref="ChecksumOf"/> says of the assembly.</param>
    /// <param name="marks">What <see cref="MarksIn"/> finds in the assembly.</param>
    public static string TextFor(string name, CargoProgram? ofCargo, string checksum, IEnumerable<string> marks)
    {
        return $$"""
        {{Beginning}}starts the .NET assembly beside this file
        n={{Quote(name)}}
        o={{Quote(ofCargo?.Name ?? name)}}
        i={{Quote(ofCargo?.Place ?? "deps/")}}
        c='{{checksum}}'
        its() {
            [ -f "$p" ] && [ "$(cksum < "$p")" = "$c" ]
        }
        beside() {
            d=${1%/*}/
            [ "$d" != "$1/" ] || d=
            for p in "$1.dll" "$d$o.dll" "$d$n.dll" "$d$i$n.dll"; do
                ! its || return 0
            done
            return 1
        }
        if ! beside "$0" && ! { [ -L "$0" ] && beside "$(readlink -f -- "$0")"; }; then
            echo "$0: the $o.dll of the link that made this launcher is not beside it: copy it and its .runtimeconfig.json together with this file" >&2
            exit 127
        fi
        d=dotnet
        command -v dotnet >/dev/null 2>&1 || d=${DOTNET_ROOT:+$DOTNET_ROOT/dotnet}
        [ -n "$d" ] || { echo "$0: dotnet is not on PATH and DOTNET_ROOT is not set" >&2; exit 127; }
        exec "$d" "$p" "$@"

        """ + string.Concat(marks.Select(static mark => $"# {mark}\n"));

        static string Quote(string text) => $"'{text.Replace("'", @"'\''", StringComparison.Ordinal)}'";
    }

    /// <summary>What CMake looks for in the file of a program, not by starting it: the size of a type, or the order of bytes.</summary>
    /// <remarks>It has a string of the form <c>INFO:size[0008]</c> compiled for that, and takes the size for unknown without it.</remarks>
    internal static IEnumerable<string> MarksIn(ReadOnlySpan<byte> assembly)
    {
        // (CMake reads no more than 32 of them)
        const int most = 32, longest = 200;
        var marks = new List<string>();
        for (int at; marks.Count < most && (at = assembly.IndexOf("INFO:"u8)) >= 0; assembly = assembly[(at + 1)..])
        {
            string text = Encoding.Latin1.GetString(assembly.Slice(at, Math.Min(longest, assembly.Length - at)));
            if (Mark.Match(text) is { Success: true } mark && !marks.Contains(mark.Value))
            {
                marks.Add(mark.Value);
            }
        }

        return marks;
    }

    [GeneratedRegex(@"^INFO:\w+\[[ -Z^-~]*\]", RegexOptions.ECMAScript)]
    private static partial Regex Mark { get; }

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

    /// <summary>Writes the script for a program.</summary>
    /// <param name="path">The script.</param>
    /// <param name="assembly">The assembly, which is there.</param>
    /// <param name="ofCargo">The names that Cargo has for the program, or null if it is none of Cargo's.</param>
    public static void Write(string path, string assembly, CargoProgram? ofCargo = null)
    {
        byte[] data = File.ReadAllBytes(assembly);
        FileSystem.WriteScript(path, TextFor(Path.GetFileNameWithoutExtension(assembly), ofCargo, ChecksumOf(data), MarksIn(data)));
    }
}
