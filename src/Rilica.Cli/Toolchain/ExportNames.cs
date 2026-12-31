namespace Rilica.Cli.Toolchain;

/// <summary>A file of the names of functions.</summary>
internal static class ExportNames
{
    /// <summary>Reads one name of each line; what follows a <c>#</c> is a comment.</summary>
    /// <exception cref="ToolchainException">The file cannot be read, or a line has several words.</exception>
    public static List<string> ReadFile(string path)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ToolchainException($"cannot read the names of functions: {e.Message}");
        }

        var names = new List<string>();
        for (int i = 0; i < lines.Length; i++)
        {
            string name = lines[i].Split('#')[0].Trim();
            if (name.Any(char.IsWhiteSpace))
            {
                throw new ToolchainException($"{path}:{i + 1}: one name is expected in a line, not '{name}'");
            }

            if (name.Length > 0)
            {
                names.Add(name);
            }
        }

        return names;
    }
}
