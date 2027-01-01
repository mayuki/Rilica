namespace Rilica.Llvm;

/// <summary>Where Homebrew has the versions of LLVM on macOS, none of which is on the path.</summary>
public static class Homebrew
{
    /// <summary>The name that it has for a version.</summary>
    public static string FormulaOf(int majorVersion) => $"llvm@{majorVersion}";

    /// <summary>The directories that a version can be in: the one on Arm64, and the one on x64.</summary>
    public static IEnumerable<string> DirectoriesOf(int majorVersion) =>
        ((string[])["/opt/homebrew", "/usr/local"]).Select(prefix => $"{prefix}/opt/{FormulaOf(majorVersion)}");
}
