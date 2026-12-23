using Microsoft.Extensions.Logging.Abstractions;
using Rilica.Linker;
using Rilica.Linker.Script;

namespace Rilica.Cli;

/// <summary>
/// The map of a link: what <c>rilica ld -Map=FILE</c> writes beside its output, and what <c>rilica map</c> prints
/// of a link that was kept, by linking it again. It is for looking into a layout, and for comparing one with what
/// another linker made of the same program: <c>--compare FILE</c> reads the other linker's map (wasm-ld's has the
/// same columns) and says whether every piece of data and every symbol is where the other has it.
/// </summary>
internal static class MapCommand
{
    public static int Run(string bundlePath, string? mapPath, string? imagePath, TextWriter output, string? comparePath = null)
    {
        try
        {
            if (!File.Exists(bundlePath) || !LinkBundle.IsBundle(bundlePath))
            {
                Console.Error.WriteLine($"rilica: error: {bundlePath} is no link bundle (what `rilica ld` writes)");
                return 1;
            }

            var program = LinkBundle.Read(bundlePath).Link(NullLogger.Instance);
            if (mapPath is not null)
            {
                WriteMap(program, mapPath);
            }
            else if (comparePath is null)
            {
                LinkMap.Write(program, output);
            }

            if (imagePath is not null)
            {
                File.WriteAllBytes(imagePath, Image(program));
            }

            if (comparePath is null)
            {
                return 0;
            }

            // The map as its file has it, so that both are read the same way
            var text = new StringWriter();
            LinkMap.Write(program, text);
            ReadMap other;
            using (var reader = new StreamReader(comparePath))
            {
                other = ReadMap.Read(reader);
            }

            var comparison = LinkMapComparison.Compare(ReadMap.Read(new StringReader(text.ToString())), other);
            comparison.Write(output);
            return comparison.Agrees ? 0 : 1;
        }
        catch (Exception e) when (e is LinkException or ScriptException or Llvm.ModuleLoadException or Wasm.WasmObjectException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"rilica: error: {e.Message}");
            return 1;
        }
    }

    public static void WriteMap(LinkedProgram program, string path)
    {
        using var writer = new StreamWriter(path, append: false, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        LinkMap.Write(program, writer);
    }

    /// <summary>The program's memory before it runs, from address 0 to the end of what the layout placed.</summary>
    private static byte[] Image(LinkedProgram program)
    {
        var image = new byte[program.MemoryEnd];
        foreach (var segment in program.DataSegments)
        {
            segment.Bytes.CopyTo(image.AsSpan((int)segment.Address));
        }

        return image;
    }
}
