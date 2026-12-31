using Microsoft.Extensions.Logging;

namespace Rilica.Cli.Toolchain;

/// <summary>Which functions a library has for others that is linked with <c>-shared</c>.</summary>
internal static class LibraryExports
{
    /// <summary>
    /// The functions that the command line names, or else those that a linker for ELF would make public: what the objects of the
    /// command line define and do not hide, without what a version script hides.
    /// </summary>
    /// <remarks>
    /// There may be none. Scripts that configure a build find out with such a library whether there can be shared ones.
    /// </remarks>
    /// <exception cref="ToolchainException">A file of names or a script cannot be read.</exception>
    public static List<string> Of(GnuLdArguments arguments, GnuLdInputs inputs, ILogger logger)
    {
        if (arguments.Exports.Count + arguments.ExportFiles.Count > 0)
        {
            return [.. arguments.Exports.Concat(arguments.ExportFiles.SelectMany(ExportNames.ReadFile)).Distinct(StringComparer.Ordinal)];
        }

        // Of an archive, a member that is linked because it is needed is the library's own matter
        var candidates = ExportCandidates.Of([.. inputs.Own.Where(source => !source.IsArchive || (source.WholeArchive && !IsExcluded(source, arguments.ExcludedLibraries)))]);
        var script = VersionScript.Read(arguments.VersionScripts);
        var names = candidates.Names.Where(candidate => !script.Hides(candidate.Name)).ToList();
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Public functions ({Count}): {Names}", names.Count, string.Join(' ', names.Select(static name => name.IsAlias ? $"{name.Name} (alias)" : name.Name)));
            var reasons = candidates.LeftOut.Select(static reason => $"{reason.Value} {reason.Key}").ToList();
            if (names.Count < candidates.Names.Count)
            {
                reasons.Add($"{candidates.Names.Count - names.Count} by a version script");
            }

            if (reasons.Count > 0)
            {
                logger.LogInformation("Not public: {Reasons}", string.Join(", ", reasons));
            }

            string[] missing = [.. script.PublicNames.Except(candidates.Names.Select(static candidate => candidate.Name))];
            if (missing.Length > 0)
            {
                logger.LogInformation("The version script has these names, which are no functions that can be public: {Names}", string.Join(' ', missing));
            }
        }

        return [.. names.Select(static name => name.Name)];
    }

    private static bool IsExcluded(InputSource archive, List<string> excluded) => excluded.Contains("ALL") || excluded.Contains(Path.GetFileName(archive.Path));
}
