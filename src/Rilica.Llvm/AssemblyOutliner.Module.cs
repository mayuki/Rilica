using LLVMSharp.Interop;

namespace Rilica.Llvm;

/// <summary>What the module has in the place of its assembly, and the assembly between its functions.</summary>
internal sealed unsafe partial class AssemblyOutliner
{
    /// <summary>The assembly between the functions that is to be assembled, or null; and what of it stays in the module.</summary>
    private string? _moduleAssembly;
    private string _keptAssembly = "";

    // ---- The IR ----

    /// <summary>
    /// Has the calls of a piece call its function. They are made anew and not only given another callee: what stays in the
    /// function is no argument, and what follows it is another argument than before.
    /// </summary>
    private void ReplaceCalls(Piece piece)
    {
        var context = _module.Context;
        var type = FunctionTypeOf(piece.Site);
        var function = _module.AddFunction(piece.Name, type);
        function.Visibility = LLVMVisibility.LLVMHiddenVisibility;
        using var builder = context.CreateBuilder();

        // What says that memory changes says it of the place, and not of what is in the function: .NET's JIT has that in place of the call, and may see that
        // it stores nothing. So the word stays there, with nothing else.
        var nothing = LLVMTypeRef.CreateFunction(context.VoidType, []);
        var barrier = CalledValue(piece.Site).InlineAsmConstraintString.Split(',').Contains("~{memory}")
            ? LLVMValueRef.CreateConstInlineAsm(nothing, "", "~{memory}", HasSideEffects: true, IsAlignStack: false)
            : default;
        foreach (var call in piece.Calls)
        {
            bool[] stays = StayingOperands(call);
            LLVMValueRef[] arguments = [.. Enumerable.Range(0, stays.Length).Where(i => !stays[i]).Select(i => call.GetOperand((uint)i))];

            // (what is built is from the line that the call is from, too)
            builder.PositionBefore(call);
            var result = builder.BuildCall2(type, function, arguments);
            if (barrier.Handle != 0)
            {
                builder.BuildCall2(nothing, barrier, []);
            }

            bool isVoid = call.TypeOf.Kind == LLVMTypeKind.LLVMVoidTypeKind;
            if (call.InstructionOpcode == LLVMOpcode.LLVMCallBr)
            {
                var place = isVoid ? result : builder.BuildExtractValue(result, 0);
                result = isVoid ? result : builder.BuildExtractValue(result, 1);

                // (as many ways lead from here to each block as before, which is what the phis there go by)
                uint others = LLVM.GetCallBrNumIndirectDests(call);
                var choice = builder.BuildSwitch(place, LLVM.GetCallBrDefaultDest(call), others);
                for (uint i = 0; i < others; i++)
                {
                    choice.AddCase(LLVMValueRef.CreateConstInt(context.Int32Type, i + 1), LLVM.GetCallBrIndirectDest(call, i));
                }
            }

            if (!isVoid)
            {
                call.ReplaceAllUsesWith(result);
            }

            call.InstructionEraseFromParent();
        }
    }

    /// <summary>Leaves only the declaration of a function whose content is in the machine code.</summary>
    private static void TakeContentOut(LLVMValueRef function)
    {
        while (function.FirstBasicBlock is { Handle: not 0 } block)
        {
            block.Delete();
        }

        LLVM.SetComdat(function, null);
        function.Linkage = LLVMLinkage.LLVMExternalLinkage;
    }

    // ---- The assembly between functions ----

    /// <summary>Replaces the assembly of a module, and what processor it is for.</summary>
    internal static void SetModuleAssembly(LLVMModuleRef module, string text)
    {
        using var marshaled = new MarshaledString(text);
        LLVM.SetModuleInlineAsm2(module, marshaled, (nuint)marshaled.Length);
    }

    /// <summary>
    /// Finds what is to be assembled of the assembly between the functions. What the linker reads itself stays: other
    /// names for what the module has (<c>.set</c>), of which an assembler could make nothing as they are not in its object,
    /// and notes. So do the versions of a shared library's functions (<c>.symver</c>), which mean nothing in a program that is
    /// linked as a whole. What only says something of a name (<c>.globl</c>) goes where the name goes.
    /// </summary>
    private void FindModuleAssembly()
    {
        string text = _module.InlineAsm ?? "";
        if (!_options.HasModuleLevel || text.Length == 0)
        {
            return;
        }

        // (a line may have several statements, of which a version is to stay alone; in a string or a comment nothing ends one)
        string[] lines = [.. text.Split('\n').SelectMany(static line =>
            line.Contains(".symver", StringComparison.Ordinal) && !line.Contains('"') && !line.Contains("//", StringComparison.Ordinal) && !line.Contains("/*", StringComparison.Ordinal)
                ? line.Split(';')
                : [line])];
        string[][] words = [.. lines.Select(static line => line.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries))];
        var aliases = words
            .Where(words => words is [".set", _, var target] && (_module.GetNamedFunction(target).Handle != 0 || _module.GetNamedGlobal(target).Handle != 0))
            .Select(static words => words[1])
            .ToHashSet(StringComparer.Ordinal);
        bool IsKept(string[] line) => line switch
        {
            [".ident" or ".symver", ..] => true,
            [".set" or ".weak" or ".globl" or ".global" or ".hidden" or ".type" or ".size", ..] => line.Length > 1 && aliases.Contains(line[1]),
            _ => false,
        };

        bool[] isKept = [.. words.Select(IsKept)];
        if (!words.Where((line, i) => !isKept[i] && line is not ([] or [".weak" or ".globl" or ".global" or ".hidden" or ".type" or ".size" or ".text", ..])).Any())
        {
            return;
        }

        _keptAssembly = string.Join('\n', lines.Where((_, i) => isKept[i]));
        _moduleAssembly = string.Join('\n', lines.Where((_, i) => !isKept[i])) + "\n";
    }
}
