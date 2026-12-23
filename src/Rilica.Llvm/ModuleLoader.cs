using LLVMSharp.Interop;
using Rilica.IR;

namespace Rilica.Llvm;

/// <summary>Thrown when LLVM cannot read a module.</summary>
public sealed class ModuleLoadException(string message) : Exception(message);

/// <summary>
/// Reads an LLVM module (bitcode, or IR as text) into the toolkit's own model. libLLVM parses; nothing of LLVM is
/// kept once a module is read, and every call uses an LLVM context of its own, so modules can be read on several
/// threads at once.
/// </summary>
public static class ModuleLoader
{
    /// <summary>True when the data begins with the magic of LLVM bitcode (raw, or in its wrapper).</summary>
    public static bool IsBitcode(ReadOnlySpan<byte> data) =>
        data.Length >= 4 &&
        ((data[0] == (byte)'B' && data[1] == (byte)'C' && data[2] == 0xC0 && data[3] == 0xDE) ||
         (data[0] == 0xDE && data[1] == 0xC0 && data[2] == 0x17 && data[3] == 0x0B));

    /// <summary>The version of the LLVM that reads the modules, as "major.minor.patch".</summary>
    public static unsafe string LlvmVersion
    {
        get
        {
            uint major, minor, patch;
            LLVM.GetVersion(&major, &minor, &patch);
            return $"{major}.{minor}.{patch}";
        }
    }

    public static Module Load(string path) => Load(File.ReadAllBytes(path), path);

    /// <summary>Reads a module from bitcode or from IR as text.</summary>
    /// <param name="data">The file's content.</param>
    /// <param name="name">The name the module is known by in diagnostics.</param>
    public static unsafe Module Load(ReadOnlySpan<byte> data, string name)
    {
        var context = LLVMContextRef.Create();
        try
        {
            // The names of instructions and blocks are not read, and dropping them makes the parse cheaper. Not for
            // IR as text, which refers to its values by their names: its parser refuses such a context
            bool isBitcode = IsBitcode(data);
            LLVM.ContextSetDiscardValueNames(context, isBitcode ? 1 : 0);

            LLVMModuleRef module;
            string message;
            bool ok;
            var buffer = LLVMMemoryBufferRef.CreateWithMemoryRangeCopy(data, name);
            if (isBitcode)
            {
                ok = context.TryParseBitcode(buffer, out module, out message);

                // The bitcode parser leaves the buffer to its caller; the parser of text takes it
                LLVM.DisposeMemoryBuffer(buffer);
            }
            else
            {
                ok = context.TryParseIR(buffer, out module, out message);
            }

            if (!ok)
            {
                throw new ModuleLoadException($"{name}: {message}");
            }

            try
            {
                return new ModuleConverter(module, name).Convert();
            }
            finally
            {
                module.Dispose();
            }
        }
        finally
        {
            context.Dispose();
        }
    }
}
