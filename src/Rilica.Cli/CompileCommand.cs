using Microsoft.Extensions.Logging;
using Rilica.Compiler;
using Rilica.Linker;
using Rilica.Linker.Script;

namespace Rilica.Cli;

internal static class CompileCommand
{
    public static int Run(LinkRequest request, CompilerOptions options, string output, ILogger logger)
    {
        try
        {
            var program = request.Link(logger);
            using var stream = new MemoryStream();

            // A Portable PDB of its own is beside the assembly, under the name by which the assembly names it
            using var symbols = options.DebugInformation == DebugInformation.Portable ? new MemoryStream() : null;
            string symbolsPath = Path.ChangeExtension(output, ".pdb");
            options.SymbolsFileName ??= Path.GetFileName(symbolsPath);
            Compiler.Compiler.Compile(program, options, stream, symbols, logger);
            File.WriteAllBytes(output, stream.ToArray());
            logger.LogInformation("Wrote {Output} ({Bytes} bytes)", output, stream.Length);
            if (symbols is not null)
            {
                File.WriteAllBytes(symbolsPath, symbols.ToArray());
                logger.LogInformation("Wrote {Output} ({Bytes} bytes)", symbolsPath, symbols.Length);
            }

            return 0;
        }
        catch (Exception e) when (e is LinkException or CompileException or ScriptException or Llvm.ModuleLoadException or Wasm.WasmObjectException)
        {
            Console.Error.WriteLine($"rilica: error: {e.Message}");
            return 1;
        }
    }
}
