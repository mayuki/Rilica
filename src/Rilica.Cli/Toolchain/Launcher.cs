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
    /// The assembly is looked for under the name of the script, and then under the name that the program was linked with: builds
    /// link to a name of their own and rename the file. Both are looked for beside the script, or beside what it is a symbolic
    /// link to, and nowhere else: a path of the build in it would start an old program after the directory was copied.
    /// </remarks>
    /// <param name="name">The name of the assembly's file without <c>.dll</c>.</param>
    public static string TextFor(string name) =>
        $$"""
        {{Beginning}}starts the .NET assembly beside this file
        n='{{name.Replace("'", @"'\''", StringComparison.Ordinal)}}'
        p=$0
        [ -f "$p.dll" ] || p=${0%/*}/$n
        [ "$p" = "$0/$n" ] && p=$n
        if [ ! -f "$p.dll" ] && [ -L "$0" ]; then
            p=$(readlink -f -- "$0") || exit 127
            [ -f "$p.dll" ] || p=${p%/*}/$n
        fi
        if [ ! -f "$p.dll" ]; then
            echo "$0: $n.dll is not beside this launcher: copy it and its .runtimeconfig.json together with this file" >&2
            exit 127
        fi
        d=dotnet
        command -v dotnet >/dev/null 2>&1 || d=${DOTNET_ROOT:+$DOTNET_ROOT/dotnet}
        [ -n "$d" ] || { echo "$0: dotnet is not on PATH and DOTNET_ROOT is not set" >&2; exit 127; }
        exec "$d" "$p.dll" "$@"

        """;

    /// <summary>Writes the script for a program, as a file that may be run by whom the user lets run new programs.</summary>
    public static void Write(string path, string name)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode run = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            const UnixFileMode readAndWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
            options.UnixCreateMode = run | readAndWrite; // (the system takes from it what the umask has)
        }

        using var stream = new FileStream(path, options);
        stream.Write(Encoding.UTF8.GetBytes(TextFor(name)));
    }
}
