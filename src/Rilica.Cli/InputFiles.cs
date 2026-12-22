using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.Wasm;

namespace Rilica.Cli;

/// <summary>An input of a link as the command line names it: a module, or an archive of modules.</summary>
internal sealed record LoadedInput(string Path, bool IsArchive, List<Module> Modules, List<string> Skipped);

/// <summary>Reads the files a command names: bitcode, IR as text, and archives of them.</summary>
internal static class InputFiles
{
    /// <summary>Reads the inputs, the members of all of them on several threads, in the order given.</summary>
    public static List<LoadedInput> Load(IReadOnlyList<string> paths)
    {
        // Every member first, so that all of them can be parsed at once: each parse has an LLVM context of its own
        var members = new List<(int Input, string Name, ReadOnlyMemory<byte> Data)>();
        var isArchive = new bool[paths.Count];
        for (int i = 0; i < paths.Count; i++)
        {
            byte[] data = File.ReadAllBytes(paths[i]);
            if (Archive.IsArchive(data))
            {
                isArchive[i] = true;
                foreach (var member in Archive.Read(data, paths[i]))
                {
                    members.Add((i, $"{paths[i]}({member.Name})", member.Data));
                }
            }
            else
            {
                members.Add((i, paths[i], data));
            }
        }

        var modules = new Module?[members.Count];
        Parallel.For(0, members.Count, n =>
        {
            var (_, name, data) = members[n];
            if (WasmObjectReader.IsWasm(data.Span))
            {
                // What the assembler made of a file of assembly
                modules[n] = WasmObjectReader.Read(data.Span, name);
            }
            else if (IsIR(data.Span))
            {
                modules[n] = ModuleLoader.Load(data.Span, name);
            }
        });

        var inputs = new List<LoadedInput>();
        for (int i = 0; i < paths.Count; i++)
        {
            inputs.Add(new LoadedInput(paths[i], isArchive[i], [], []));
        }

        for (int n = 0; n < members.Count; n++)
        {
            var input = inputs[members[n].Input];
            if (modules[n] is { } module)
            {
                input.Modules.Add(module);
            }
            else
            {
                input.Skipped.Add(members[n].Name);
            }
        }

        return inputs;
    }

    /// <summary>True for bitcode and for what looks like IR as text; false for an object of another format.</summary>
    private static bool IsIR(ReadOnlySpan<byte> data)
    {
        if (ModuleLoader.IsBitcode(data))
        {
            return true;
        }

        // An object file begins with a magic that is no text: ELF, Wasm, Mach-O, COFF
        return data.Length > 0 && data.Length >= 4 && !(data[0] == 0x7F || data[0] == 0 || data[0] >= 0xC0) && !data[..Math.Min(data.Length, 64)].Contains((byte)0);
    }
}
