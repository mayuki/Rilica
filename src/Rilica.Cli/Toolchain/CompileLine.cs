using Rilica.Compiler;

namespace Rilica.Cli.Toolchain;

/// <summary>The command line of <c>rilica compile</c> that does what another command does, to be told and to be changed.</summary>
internal static class CompileLine
{
    /// <param name="request">The inputs, and what is made public.</param>
    /// <param name="options">How it is compiled.</param>
    /// <param name="kind">The options that say what is made of the program.</param>
    /// <param name="output">The assembly.</param>
    public static IEnumerable<string> Of(LinkRequest request, CompilerOptions options, IEnumerable<string> kind, string output) =>
    [
        "rilica", "compile",
        .. request.Inputs.SelectMany(static input => input is { IsArchive: true, WholeArchive: true } ? (string[])["--whole-archive", input.Path] : [input.Path]),
        .. request.Exports.SelectMany(static name => (string[])["--export", name]),
        .. kind,
        .. options.AssemblyName != Path.GetFileNameWithoutExtension(output) ? ["--assembly-name", options.AssemblyName] : (string[])[],
        .. options.Namespace != options.AssemblyName ? ["--namespace", options.Namespace!] : (string[])[],
        .. request.LinkedPasses is not null ? ["--lto"] : (string[])[],
        .. options.DebugInformation != DebugInformation.None ? ["--debug", options.DebugInformation == DebugInformation.Portable ? "portable" : "embedded"] : (string[])[],
        "-o", output,
    ];
}
