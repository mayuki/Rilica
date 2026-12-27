using System.Runtime.InteropServices;
using LLVMSharp.Interop;
using Rilica.Llvm;

namespace Rilica.AArch64.Tests;

/// <summary>LLVM's disassembler of A64 with every extension it knows: what the decoder is compared with.</summary>
internal static unsafe class LlvmDisassembler
{
    private const int MostText = 256;

    static LlvmDisassembler()
    {
        // (the loader of modules finds the library where it is not beside the program)
        _ = ModuleLoader.LlvmVersion;
        LLVM.InitializeAArch64TargetInfo();
        LLVM.InitializeAArch64TargetMC();
        LLVM.InitializeAArch64Disassembler();
    }

    /// <summary>The first word of what LLVM prints for each of the instructions; null for one that it takes for none.</summary>
    public static string?[] MnemonicsOf(uint[] words) => Disassemble(words, onlyMnemonics: true);

    /// <summary>All that LLVM prints for each of the instructions; null for one that it takes for none.</summary>
    public static string?[] TextsOf(uint[] words) => Disassemble(words, onlyMnemonics: false);

    private static string?[] Disassemble(uint[] words, bool onlyMnemonics)
    {
        const int least = 1 << 14;
        var texts = new string?[words.Length];
        int parts = Math.Max(1, words.Length / least);
        Parallel.For(0, parts, part =>
        {
            int start = (int)((long)words.Length * part / parts), end = (int)((long)words.Length * (part + 1) / parts);
            Disassemble(words.AsSpan(start..end), texts.AsSpan(start..end), onlyMnemonics);
        });
        return texts;
    }

    private static void Disassemble(ReadOnlySpan<uint> words, Span<string?> texts, bool onlyMnemonics)
    {
        nint triple = Marshal.StringToCoTaskMemUTF8("aarch64-unknown-linux-musl"), processor = Marshal.StringToCoTaskMemUTF8("generic"), features = Marshal.StringToCoTaskMemUTF8("+all");
        void* disassembler = LLVM.CreateDisasmCPUFeatures((sbyte*)triple, (sbyte*)processor, (sbyte*)features, null, 0, null, null);
        Assert.True(disassembler is not null);
        try
        {
            sbyte* text = stackalloc sbyte[MostText];
            for (int i = 0; i < words.Length; i++)
            {
                uint word = words[i];
                if (LLVM.DisasmInstruction(disassembler, (byte*)&word, sizeof(uint), 0, text, MostText) != 0)
                {
                    var line = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)text).TrimStart("\t "u8);
                    int length = onlyMnemonics ? line.IndexOfAny("\t "u8) : -1;
                    texts[i] = System.Text.Encoding.ASCII.GetString(length < 0 ? line : line[..length]);
                }
            }
        }
        finally
        {
            LLVM.DisasmDispose(disassembler);
            Marshal.FreeCoTaskMem(triple);
            Marshal.FreeCoTaskMem(processor);
            Marshal.FreeCoTaskMem(features);
        }
    }
}
