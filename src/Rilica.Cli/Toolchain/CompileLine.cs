using Microsoft.Extensions.Logging;
using Rilica.Compiler;

namespace Rilica.Cli.Toolchain;

/// <summary>The command line of <c>rilica compile</c> that does what another command does, to be told and to be changed.</summary>
internal static class CompileLine
{
    /// <summary>Tells it to whoever wants to know what is done.</summary>
    /// <param name="request">The inputs, and what is made public.</param>
    /// <param name="options">How it is compiled.</param>
    /// <param name="kind">The options that say what is made of the program.</param>
    /// <param name="output">The assembly.</param>
    /// <param name="logger">Is told it.</param>
    public static void Tell(LinkRequest request, CompilerOptions options, IEnumerable<string> kind, string output, ILogger logger) =>

        // Of definitions that may replace each other (weak ones), the first counts
        logger.LogInformation(
            "This does the same{Exception}: {Command}",
            IsOrderOfCompile(request) ? " as" : ", except that it links the archives of --whole-archive before the other files",
            Shell.Line(Of(request, options, kind, output)));

    /// <summary>Whether <c>rilica compile</c> takes the inputs in the order that they have here. It takes whole archives first.</summary>
    /// <remarks>The place of the start file does not matter: it defines nothing that another file does.</remarks>
    private static bool IsOrderOfCompile(LinkRequest request) =>
        !request.Inputs.SkipWhile(static input => IsWholeArchive(input) || Path.GetFileName(input.Path).StartsWith("crt1", StringComparison.Ordinal)).Any(IsWholeArchive);

    private static bool IsWholeArchive(InputSource input) => input is { IsArchive: true, WholeArchive: true };

    private static IEnumerable<string> Of(LinkRequest request, CompilerOptions options, IEnumerable<string> kind, string output) =>
    [
        "rilica", "compile",
        .. request.Inputs.SelectMany(static input => IsWholeArchive(input) ? (string[])["--whole-archive", input.Path] : [input.Path]),
        .. request.Exports.SelectMany(static name => (string[])["--export", name]),
        .. kind,
        .. options.AssemblyName != Path.GetFileNameWithoutExtension(output) ? ["--assembly-name", options.AssemblyName] : (string[])[],
        .. options.Namespace is { } name && name != options.AssemblyName ? ["--namespace", name] : (string[])[],
        .. request.LinkedPasses is not null ? ["--lto"] : (string[])[],
        .. options.DebugInformation != DebugInformation.None ? ["--debug", options.DebugInformation == DebugInformation.Portable ? "portable" : "embedded"] : (string[])[],
        "-o", output,
    ];
}
