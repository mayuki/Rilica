using ILOpCode = System.Reflection.Metadata.ILOpCode;
using Rilica.Compiler.Emit;
using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

internal sealed partial class FunctionCompiler
{
    /// <summary>
    /// The intrinsics that are nothing once the code is CIL: hints to LLVM's own passes, and what a processor has to be
    /// told before it runs machine code that the program has written, which no program does here.
    /// </summary>
    private static readonly string[] s_ignoredIntrinsics =
    [
        "llvm.lifetime.", "llvm.dbg.", "llvm.experimental.noalias.scope.decl", "llvm.assume",
        "llvm.donothing", "llvm.invariant.", "llvm.va_end", "llvm.var.annotation", "llvm.codeview.annotation",
        "llvm.sideeffect", "llvm.pseudoprobe", "llvm.fake.use", "llvm.instrprof.", "llvm.clear_cache",
    ];

    internal static bool IsIgnoredIntrinsic(string name) => s_ignoredIntrinsics.Any(ignored => name.StartsWith(ignored, StringComparison.Ordinal));

    /// <summary>The size of the memory in bytes: asked of the memory, or the number a host keeps in the state.</summary>
    private void EmitMemorySize()
    {
        if (_module.MemoryObjectField is { } memory)
        {
            EmitLoadState(memory);
            _il.EmitToken(ILOpCode.Callvirt, _module.MemorySizeGetter, 1, 1);
        }
        else
        {
            EmitLoadState(_module.MemorySizeField!);
        }
    }

    private void EmitIntrinsic(CallInst call)
    {
        string name = call.IntrinsicName!;
        if (IsIgnoredIntrinsic(name))
        {
            return;
        }

        if (BaseName(name) is VectorIdioms.LoadPoints or VectorIdioms.StorePoints or VectorIdioms.StorePoint)
        {
            EmitPoints(call, BaseName(name));
            return;
        }

        if (IsVectorCall(call))
        {
            EmitVectorIntrinsic(call);
            return;
        }

        // A function of a C library: the program's own, as a target without an instruction for it would call it
        if (Libcalls.NameOf(name) is { } function)
        {
            if (function == Libcalls.ThreadPointer)
            {
                EmitThreadPointer($"the intrinsic '{name}'");
                StoreResult(call);
                return;
            }

            if (LibraryFunction(function, call.FunctionType) is { } target)
            {
                EmitDirectCall(call, target);
                return;
            }

            // Of the functions for a number of 128 bits the runtime has the one that is exact, and no other
            if (IsQuad(call.Type) && BaseName(name) != "ldexp")
            {
                throw new CompileException(
                    $"the intrinsic '{name}' is a call of '{function}' of a C library, and the program has no such function");
            }
        }

        var arguments = call.Operands;
        var type = call.Type.IsVoid || call.Type is StructType ? CilType.Void : CilTypes.Of(call.Type);
        int bits = call.Type.IntegerBits;

        // The name up to the types it is instantiated with ("llvm.umin.i32": "umin")
        switch (BaseName(name))
        {
            case "prefetch":
                // Only data cache hints refer to linear memory. Evaluating the pointer can itself have effects.
                if (arguments[3] is ConstantInt { ZExtValue: 1 } && arguments[2] is ConstantInt locality)
                {
                    EmitAddress(arguments[0]);
                    _il.LoadConstant((int)locality.ZExtValue);
                    Ops("Prefetch", CilType.Void, CilType.Ptr, CilType.I4);
                }
                else
                {
                    EmitDiscarded(arguments[0]);
                }

                return;

            // What __yield, __wfe and the others of arm_acle.h are: as inline assembly they are other instructions
            // (InlineAssembly). The rest of the hints is nothing on a processor that does not know them. The C compiler
            // takes no load across any
            case "aarch64.hint":
                if (arguments[0] is ConstantInt { ZExtValue: YieldHint or WaitForEventHint })
                {
                    Ops("Pause", CilType.Void);
                }
                else if (_module.KeepsCompilerBarriers)
                {
                    EmitCompilerBarrier();
                }

                return;

            case "aarch64.isb":
                Ops("Pause", CilType.Void);
                return;

            case "aarch64.dmb" or "aarch64.dsb":
                EmitFence();
                return;

            case "memcpy" or "memcpy.inline" or "memmove":
                EmitMemoryTransfer(call, mayOverlap: name.StartsWith("llvm.memmove", StringComparison.Ordinal));
                return;

            case "memset" or "memset.inline":
                EmitMemorySet(call);
                return;

            case "va_start":
                // The callee's last parameter is the address of the variadic arguments; a va_list is that address
                EmitAddress(arguments[0]);
                _il.LoadArgument(VarArgsParameter);
                _il.Emit(_module.PointerType == CilType.I4 ? ILOpCode.Stind_i4 : ILOpCode.Stind_i8);
                return;

            case "va_copy":
                EmitAddress(arguments[0]);
                EmitAddress(arguments[1]);
                _il.Emit(_module.PointerType == CilType.I4 ? ILOpCode.Ldind_i4 : ILOpCode.Ldind_i8);
                _il.Emit(_module.PointerType == CilType.I4 ? ILOpCode.Stind_i4 : ILOpCode.Stind_i8);
                return;

            case "trap" or "debugtrap" or "ubsantrap":
                EmitUnreachable();
                return;

            case "stacksave":
                if (_module.UsesHostAddresses)
                {
                    EmitRegionTop();
                }
                else
                {
                    EmitLoadState(_module.StackPointer.Field);
                }

                StoreResult(call);
                return;

            case "stackrestore" when _module.UsesHostAddresses:
                EmitRestoreRegion(arguments[0]);
                return;

            case "rilica.unwind.begin":
                EmitBeginLanding();
                return;

            case "rilica.unwind.landed":
                // (the branch on it is all that there is of it: EmitLanding)
                return;

            case "rilica.unwind.throw":
                EmitThrowLanguageException(arguments[0]);
                return;

            case "rilica.unwind.left":
                EmitAddress(arguments[0]);
                EmitThrow("UnwindLeft", SigType.NativeInt);
                return;

            case JumpTargets.Label:
                _il.LoadLocal(_jumpLabelLocal);
                break;

            case JumpTargets.Value:
                _il.LoadLocal(_jumpValueLocal);
                break;

            case JumpTargets.Save:
                EmitSaveJump(call);
                return;

            case JumpTargets.Restore:
                EmitRestoreAfterJump();
                return;

            case JumpTargets.Jump:
                EmitAddress(arguments[0]);
                EmitValue(arguments[1]);
                EmitThrow("LongJump", SigType.NativeInt, SigType.Int32);
                return;

            case JumpTargets.SetThroughPointer:
                EmitThrow("SetJumpThroughPointer");
                return;

            case "stackrestore":
                EmitValue(arguments[0]);
                EmitStoreState(_module.StackPointer.Field, _module.PointerType);
                return;

            case "expect" or "expect.with.probability" or "ssa.copy" or "threadlocal.address" or "launder.invariant.group"
                or "strip.invariant.group":
                EmitValue(arguments[0]);
                break;

            case "ptrmask":
                EmitValue(arguments[0]);
                EmitValue(arguments[1], Extension.Zero);
                EmitConvert(CilTypes.Of(arguments[1].Type), _module.PointerType, signed: false);
                _il.Emit(ILOpCode.And);
                break;

            case "is.constant":
                _il.LoadConstant(0);
                break;

            case "objectsize":
                // The size is not known: the largest value, or zero where the least is asked for
                EmitInteger(arguments[1] is ConstantInt { IsZero: false } ? UInt128.Zero : UInt128.MaxValue, type);
                break;

            case "frameaddress" when arguments[0] is ConstantInt { IsZero: true }:
                // A program compares it with the addresses of variables and of other frames, to end a recursion before the
                // stack does: it is a place on the stack that the program's variables are on
                // (it holds zero, as where a chain of frames ends: a program that follows one stops here)
                if (_module.UsesHostAddresses && IsSplit)
                {
                    // In the function's frame: the method of a part ends before the function does
                    EmitHandedAddress(FramePlace, CilType.I8);
                    _il.LoadConstant(0L);
                    EmitHand(CilType.I8);
                    EmitHandedAddress(FramePlace, CilType.I8);
                    _il.Emit(ILOpCode.Conv_u8);
                }
                else if (_module.UsesHostAddresses)
                {
                    int place = NewLocal(CilType.I8);
                    _il.LoadConstant(0L);
                    _il.StoreLocal(place);
                    EmitLocalAddress(place);
                    _il.Emit(ILOpCode.Conv_u8);
                }
                else
                {
                    EmitLoadState(_module.StackPointer.Field);
                }

                break;

            case "frameaddress" or "returnaddress" or "addressofreturnaddress":
                // (nothing is known of the functions that called this one, and null is where a chain of frames ends)
                EmitInteger(UInt128.Zero, type);
                break;

            case "bswap":
                EmitValue(arguments[0], Extension.Zero);
                if (bits == 16)
                {
                    Ops("ReverseEndianness16", type, type);
                }
                else
                {
                    // All bytes of the CIL type are turned: those of a number with fewer of them come to its upper end
                    int above = CilTypes.BitsOf(type) - bits;
                    Ops("ReverseEndianness" + CilTypes.BitsOf(type), type, type);
                    if (above != 0)
                    {
                        _il.LoadConstant(above);
                        if (type == CilType.I128)
                        {
                            Ops("ShiftRight128", type, type, CilType.I4);
                        }
                        else
                        {
                            _il.Emit(ILOpCode.Shr_un);
                        }
                    }
                }

                break;

            case "bitreverse" when type == CilType.I128:
                EmitValue(arguments[0]);
                _il.LoadConstant(bits);
                Ops("BitReverse128", type, type, CilType.I4);
                break;

            case "bitreverse":
                // (what the last bits are not of is above them, and is below them then)
                EmitValue(arguments[0]);
                Ops(type switch { CilType.I4 => "BitReverse32", CilType.I8 => "BitReverse64", _ => throw Unsupported(name) }, type, type);
                if (bits != CilTypes.BitsOf(type))
                {
                    _il.LoadConstant(CilTypes.BitsOf(type) - bits);
                    _il.Emit(ILOpCode.Shr_un);
                }

                break;

            case "ctpop":
                EmitValue(arguments[0], Extension.Zero);
                Ops("PopCount" + CilTypes.BitsOf(type), type, type);
                break;

            case "ctlz" or "cttz" when type == CilType.I128:
                EmitValue(arguments[0], Extension.Zero);
                _il.LoadConstant(bits);
                Ops(BaseName(name) == "ctlz" ? "LeadingZeroCount128" : "TrailingZeroCount128", type, type, CilType.I4);
                break;

            case "ctlz":
                EmitValue(arguments[0], Extension.Zero);
                if (type == CilType.I8)
                {
                    Ops("LeadingZeroCount64", type, type);
                    if (bits != 64)
                    {
                        _il.LoadConstant((long)(64 - bits));
                        _il.Emit(ILOpCode.Sub);
                    }
                }
                else
                {
                    Ops("LeadingZeroCount32", type, type);
                    if (bits != 32)
                    {
                        _il.LoadConstant(32 - bits);
                        _il.Emit(ILOpCode.Sub);
                    }
                }

                break;

            case "cttz":
                EmitValue(arguments[0]);
                if (bits != CilTypes.BitsOf(type))
                {
                    // A bit above the width stops the count at the width when the value is zero
                    EmitInteger(UInt128.One << bits, type);
                    _il.Emit(ILOpCode.Or);
                }

                Ops(type == CilType.I8 ? "TrailingZeroCount64" : "TrailingZeroCount32", type, type);
                break;

            case LowestBits.Name:
                EmitValue(arguments[0]);
                EmitValue(arguments[1]);
                EmitValue(arguments[2]);
                Ops("LowestBits", type, type, type, type);
                break;

            case LowestBits.OfTable:
                EmitValue(arguments[0]);
                EmitValue(arguments[1]);
                EmitPlaceOrTable(arguments[2]);
                EmitValue(arguments[3]);
                Ops("LowestBits", type, type, CilType.I8, CilType.Ptr, CilType.I4);
                break;

            case BitsOfFoundBytes.Turned or BitsOfFoundBytes.OneBit or BitsOfFoundBytes.First:
                EmitValue(arguments[0]);
                EmitValue(arguments[1]);
                Ops(BaseName(name) switch { BitsOfFoundBytes.Turned => "FoundBytesTurned", BitsOfFoundBytes.OneBit => "FoundBytesByOneBit", _ => "FirstFoundByte" }, type, type, type);
                break;

            case "umin" or "umax" or "smin" or "smax":
            {
                string operation = BaseName(name);
                var extension = operation[0] == 'u' ? Extension.Zero : Extension.Sign;
                bool least = operation.EndsWith("min", StringComparison.Ordinal);
                if (type is not (CilType.I4 or CilType.I8))
                {
                    EmitValue(arguments[0], extension);
                    EmitValue(arguments[1], extension);
                    Ops((operation[0] == 'u' ? "Unsigned" : "Signed") + (least ? "Min" : "Max") + (type == CilType.I128 ? "128" : Width(type, name)), type, type, type);
                    break;
                }

                if (bits <= 16)
                {
                    // Numbers so small are data (the points of an image, samples of a sound), of which no processor
                    // can tell the lesser beforehand, and a jump over a move is a jump in a loop (EmitSelect). Their
                    // difference is exact in 32 bits, and what is left of it by its own sign is what the first is
                    // less than the second: min = b + d, max = a - d
                    int first = RentScratch(type), other = RentScratch(type);
                    EmitValue(arguments[0], extension);
                    _il.StoreLocal(first);
                    EmitValue(arguments[1], extension);
                    _il.StoreLocal(other);

                    _il.LoadLocal(least ? other : first);
                    _il.LoadLocal(first);
                    _il.LoadLocal(other);
                    _il.Emit(ILOpCode.Sub);
                    _il.Emit(ILOpCode.Dup);
                    _il.LoadConstant(31);
                    _il.Emit(ILOpCode.Shr);
                    _il.Emit(ILOpCode.And);
                    _il.Emit(least ? ILOpCode.Add : ILOpCode.Sub);
                    ReturnScratch(type, first);
                    ReturnScratch(type, other);
                    break;
                }

                // The first, and the second in its place where that is the lesser (or the greater): no helper is
                // called for it, as for a select (EmitSelect)
                int result = RentScratch(type), second = -1;
                EmitValue(arguments[0], extension);
                _il.StoreLocal(result);
                if (IsInlined(arguments[1]))
                {
                    second = RentScratch(type);
                    EmitValue(arguments[1], extension);
                    _il.StoreLocal(second);
                }

                void LoadSecond()
                {
                    if (second >= 0)
                    {
                        _il.LoadLocal(second);
                    }
                    else
                    {
                        EmitValue(arguments[1], extension);
                    }
                }

                var end = _il.DefineLabel();
                LoadSecond();
                _il.LoadLocal(result);
                _il.Branch((operation[0] == 'u', least) switch
                {
                    (true, true) => ILOpCode.Bge_un,
                    (true, false) => ILOpCode.Ble_un,
                    (false, true) => ILOpCode.Bge,
                    (false, false) => ILOpCode.Ble,
                }, end);
                LoadSecond();
                _il.StoreLocal(result);
                _il.MarkLabel(end);
                _il.LoadLocal(result);
                ReturnScratch(type, result);
                if (second >= 0)
                {
                    ReturnScratch(type, second);
                }

                break;
            }

            case "abs":
                EmitValue(arguments[0], Extension.Sign);
                Ops("Abs" + (type == CilType.I128 ? "128" : Width(type, name)), type, type);
                break;

            case "fshl" or "fshr":
            {
                bool left = BaseName(name) == "fshl";
                if (type is CilType.I4 or CilType.I8 && bits == CilTypes.BitsOf(type) && !ReferenceEquals(arguments[0], arguments[1]) &&
                    arguments[2] is ConstantInt { Value: var constant } && (int)(constant % (UInt128)bits) is > 0 and var by)
                {
                    // By a constant: two shifts and an or, for which nothing is called
                    EmitValue(arguments[0]);
                    _il.LoadConstant(left ? by : bits - by);
                    _il.Emit(ILOpCode.Shl);
                    EmitValue(arguments[1]);
                    _il.LoadConstant(left ? bits - by : by);
                    _il.Emit(ILOpCode.Shr_un);
                    _il.Emit(ILOpCode.Or);
                    break;
                }

                if (type == CilType.I8 && bits == 64 && ReferenceEquals(arguments[0], arguments[1]))
                {
                    // Both halves are one value: a rotation, which the JIT has an instruction for. (Of the helper
                    // of two halves, with one value for both, it makes two shifts and an or.)
                    EmitValue(arguments[0]);
                    EmitValue(arguments[2]);
                    Ops(left ? "RotateLeft64" : "RotateRight64", type, type, type);
                }
                else if (type == CilType.I8 && bits == 64)
                {
                    EmitValue(arguments[0]);
                    EmitValue(arguments[1]);
                    EmitValue(arguments[2]);
                    Ops(left ? "FunnelShiftLeft64" : "FunnelShiftRight64", type, type, type, type);
                }
                else if (type == CilType.I4 && bits == 32 && ReferenceEquals(arguments[0], arguments[1]))
                {
                    EmitValue(arguments[0]);
                    EmitValue(arguments[2]);
                    Ops(left ? "RotateLeft32" : "RotateRight32", type, type, type);
                }
                else
                {
                    EmitValue(arguments[0]);
                    EmitValue(arguments[1]);
                    EmitValue(arguments[2], Extension.Zero);
                    _il.LoadConstant(bits);
                    string part = type switch { CilType.I4 => "", CilType.I8 => "Part64", _ => "128" };
                    Ops((left ? "FunnelShiftLeft" : "FunnelShiftRight") + part, type, type, type, type, CilType.I4);
                }

                break;
            }

            case "uadd.sat" or "usub.sat" or "sadd.sat" or "ssub.sat":
                EmitSaturating(call, BaseName(name), type, bits);
                break;

            case "uadd.with.overflow" or "usub.with.overflow" or "umul.with.overflow"
                or "sadd.with.overflow" or "ssub.with.overflow" or "smul.with.overflow":
                EmitWithOverflow(call, BaseName(name));
                return;

            case IntegersOfTwoWords.UnsignedProduct or IntegersOfTwoWords.SignedProduct:
                EmitProductOfWords(call, isSigned: BaseName(name) == IntegersOfTwoWords.SignedProduct);
                return;

            case IntegersOfTwoWords.Joined:
                EmitJoinedWords(arguments[0], arguments[1]);
                break;

            case IntegersOfTwoWords.Apart:
                EmitWordsApart(call);
                return;

            case "modf":
                EmitParts(call);
                return;

            case "sincos":
                EmitSineAndCosine(call);
                return;

            case var _ when IsChecksum(name):
                EmitChecksum(name[ChecksumPrefix.Length..], arguments[0], arguments[1]);
                break;

            case CutProducts.Product:
                EmitValue(arguments[0]);
                EmitValue(arguments[1]);
                _il.LoadConstant((int)((ConstantInt)arguments[2]).ZExtValue);
                Ops("MultiplyAndCut", CilType.I4, CilType.I4, CilType.I8, CilType.I4);
                break;

            case CutProducts.Factor:
                EmitValue(arguments[0]);
                _il.LoadConstant((int)((ConstantInt)arguments[1]).ZExtValue);
                Ops("FactorOfCutProduct", CilType.I8, CilType.I8, CilType.I4);
                break;

            case ChecksumLoops.Turns:
                EmitValue(arguments[0]);
                Ops("Crc32Turns", CilType.I8, CilType.I8);
                break;

            case ChecksumLoops.Words:
                EmitValue(arguments[0]);
                EmitAddress(arguments[1]);
                EmitValue(arguments[2]);
                Ops("Crc32Words", CilType.I4, CilType.I4, CilType.Ptr, CilType.I8);
                break;

            case "wasm.memory.size" or "wasm.memory.grow" when _module.UsesHostAddresses:
                throw new CompileException(
                    $"the intrinsic '{name}' asks about a memory of the program's own, which one with addresses of the host does not have");

            case "wasm.memory.size":
                // In pages of 64 KiB, as a WebAssembly module asks for it
                EmitMemorySize();
                _il.LoadConstant(16);
                _il.Emit(ILOpCode.Shr_un);
                EmitConvert(CilType.I8, type, signed: false);
                break;

            case "wasm.memory.grow":
                EmitValue(arguments[1], Extension.Zero);
                EmitConvert(CilTypes.Of(arguments[1].Type), CilType.I8, signed: false);
                if (_module.MemoryObjectField is { } memory)
                {
                    // The memory grows where it is, as far as its host lets it: its address in the state stays
                    EmitLoadState(memory);
                    _il.EmitToken(
                        ILOpCode.Call, _module.Ops("MemoryGrow", SigType.Int64, SigType.Int64, SigType.Class(_module.MemoryType)), 2, 1);
                }
                else
                {
                    EmitMemorySize();
                    Ops("MemoryGrow", CilType.I8, CilType.I8, CilType.I8);
                }

                EmitConvert(CilType.I8, type, signed: false);
                break;

            case "wasm.memory.atomic.wait32":
                EmitAddress(arguments[0]);
                EmitValue(arguments[1]);
                EmitValue(arguments[2]);
                _il.EmitToken(ILOpCode.Call, _module.AtomicWait32Token, 3, 1);
                break;

            case "wasm.memory.atomic.notify":
                EmitAddress(arguments[0]);
                EmitValue(arguments[1]);
                _il.EmitToken(ILOpCode.Call, _module.AtomicNotifyToken, 2, 1);
                break;

            case "fmuladd" when type == CilType.I128:
                EmitValue(arguments[0]);
                EmitValue(arguments[1]);
                Ops("MultiplyF128", type, type, type);
                EmitValue(arguments[2]);
                Ops("AddF128", type, type, type);
                break;

            case "fmuladd":
                // A product and a sum that may be fused; here they are not
                EmitValue(arguments[0]);
                EmitValue(arguments[1]);
                _il.Emit(ILOpCode.Mul);
                EmitValue(arguments[2]);
                _il.Emit(ILOpCode.Add);
                break;

            case "fabs" or "sqrt" or "floor" or "ceil" or "trunc" or "rint" or "nearbyint" or "round" or "roundeven" or "copysign"
                or "minnum" or "maxnum" or "minimum" or "maximum" or "minimumnum" or "maximumnum" or "fma"
                or "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "atan2" or "sinh" or "cosh" or "tanh"
                or "exp" or "exp2" or "exp10" or "log" or "log2" or "log10" or "pow":
                EmitFloatIntrinsic(call, BaseName(name), type);
                break;

            case "canonicalize":
                EmitValue(arguments[0]);
                break;

            case "powi" or "ldexp" when CilTypes.Of(arguments[1].Type) == CilType.I4:
                EmitValue(arguments[0]);
                EmitValue(arguments[1], Extension.Sign);
                Ops((BaseName(name) == "powi" ? "Power" : "Scale") + FloatSuffix(type), type, type, CilType.I4);
                break;

            case "lrint" or "llrint" or "lround" or "llround":
            {
                // To the nearest integer, a tie to the even one or away from zero; then the integer of that
                var from = CilTypes.Of(arguments[0].Type);
                EmitValue(arguments[0]);
                Ops((BaseName(name).EndsWith("rint", StringComparison.Ordinal) ? "RoundToEven" : "RoundAwayFromZero") + FloatSuffix(from), from, from);
                if (from == CilType.I128)
                {
                    Ops("F128ToInt64", CilType.I8, CilType.I128);
                }
                else
                {
                    _il.Emit(ILOpCode.Conv_i8);
                }

                EmitConvert(CilType.I8, type, signed: true);
                break;
            }

            case "fptosi.sat" or "fptoui.sat":
            {
                // .NET's own conversion to 32 and 64 bits gives the nearest integer, and zero for what is no number
                var from = CilTypes.Of(arguments[0].Type);
                EmitValue(arguments[0]);
                if (from is CilType.R4 or CilType.R8 && type != CilType.I128 && bits == CilTypes.BitsOf(type))
                {
                    bool isSigned = BaseName(name) == "fptosi.sat";
                    _il.Emit(type == CilType.I8 ? (isSigned ? ILOpCode.Conv_i8 : ILOpCode.Conv_u8) : isSigned ? ILOpCode.Conv_i4 : ILOpCode.Conv_u4);
                    break;
                }

                // The number's own type or a double, which holds every float: then the nearest integer of the width
                if (from == CilType.R4)
                {
                    _il.Emit(ILOpCode.Conv_r8);
                    from = CilType.R8;
                }

                _il.LoadConstant(bits);
                _il.LoadConstant(BaseName(name) == "fptosi.sat" ? 1 : 0);
                if (type == CilType.I128)
                {
                    Ops("SaturateWide" + FloatSuffix(from), CilType.I128, from, CilType.I4, CilType.I4);
                }
                else
                {
                    Ops("Saturate" + FloatSuffix(from), CilType.I8, from, CilType.I4, CilType.I4);
                    EmitConvert(CilType.I8, type, signed: true);
                }

                break;
            }

            case "is.fpclass":
            {
                var from = CilTypes.Of(arguments[0].Type);
                EmitValue(arguments[0]);
                EmitValue(arguments[1]);
                Ops("IsClass" + (IsHalf(arguments[0].Type) ? "F16" : FloatSuffix(from)), CilType.I4, from, CilType.I4);
                break;
            }

            case "scmp" or "ucmp":
            {
                // Less, equal or greater as -1, 0 or 1
                bool signed = BaseName(name) == "scmp";
                var from = CilTypes.Of(arguments[0].Type);
                EmitValue(arguments[0], signed ? Extension.Sign : Extension.Zero);
                EmitValue(arguments[1], signed ? Extension.Sign : Extension.Zero);
                Ops((signed ? "CompareSigned" : "CompareUnsigned") + CilTypes.BitsOf(from), CilType.I4, from, from);
                EmitConvert(CilType.I4, type, signed: true);
                break;
            }

            default:
                throw Unsupported(name);
        }

        if (type == CilType.Void)
        {
            throw Unsupported(name);
        }

        StoreResult(call);
    }

    /// <summary>The numbers of <c>yield</c> and <c>wfe</c> among the hints of AArch64 (<c>hint #1</c>).</summary>
    private const ulong YieldHint = 1, WaitForEventHint = 2;

    private static CompileException Unsupported(string intrinsic) => new($"the intrinsic '{intrinsic}' is not supported");

    // (the C of arm_acle.h, __crc32b, is this intrinsic, and zlib has the instruction as assembly)
    private const string ChecksumPrefix = "llvm.aarch64.";

    internal static bool IsChecksum(string intrinsic) =>
        intrinsic.StartsWith(ChecksumPrefix, StringComparison.Ordinal) && ChecksumMethod(intrinsic[ChecksumPrefix.Length..]) is not null;

    /// <summary>The runtime's method for an instruction of AArch64 for a checksum, and null for another instruction.</summary>
    internal static string? ChecksumMethod(string instruction) => instruction switch
    {
        "crc32b" => "Crc32B",
        "crc32h" => "Crc32H",
        "crc32w" => "Crc32W",
        "crc32x" => "Crc32X",
        "crc32cb" => "Crc32CB",
        "crc32ch" => "Crc32CH",
        "crc32cw" => "Crc32CW",
        "crc32cx" => "Crc32CX",
        _ => null,
    };

    /// <summary>Such an instruction, which leaves 32 bits on the stack.</summary>
    private void EmitChecksum(string instruction, Value sum, Value data)
    {
        // Each source is a register, of which the instruction reads the low bits: the method, too
        var width = instruction[^1] == 'x' ? CilType.I8 : CilType.I4;
        EmitValue(sum);
        EmitConvert(TypeOf(sum), CilType.I4, signed: false);
        EmitValue(data, width == CilType.I8 ? Extension.Zero : Extension.Any);
        EmitConvert(TypeOf(data), width, signed: false);
        Ops(ChecksumMethod(instruction)!, CilType.I4, CilType.I4, width);
    }

    /// <summary>"llvm.umin.i32" is "umin", "llvm.memcpy.p0.p0.i64" is "memcpy": the name without the types.</summary>
    internal static string BaseName(string name)
    {
        var parts = name.Split('.');
        int end = parts.Length;
        while (end > 2 && IsTypeSuffix(parts[end - 1]))
        {
            end--;
        }

        return string.Join('.', parts, 1, end - 1);
    }

    private static bool IsTypeSuffix(string part) =>
        part.Length > 1 && (part[0] is 'i' or 'p' or 'f' or 'v') && char.IsAsciiDigit(part[1])
        || part is "float" or "double";

    private static string Width(CilType type, string intrinsic) => type switch
    {
        CilType.I4 => "32",
        CilType.I8 => "64",
        _ => throw Unsupported(intrinsic),
    };

    // ---- Blocks of memory ----

    /// <summary>
    /// The length above which the first byte of a block is written before the block is cleared or copied to, so
    /// that a page which the block is the first to touch is written and not read first: what the runtime's own copy
    /// does, which says why (<c>Rilica.Runtime.Ops.FirstByteFirst</c>).
    /// </summary>
    private const int FirstByteFirst = 512;

    private void EmitMemoryTransfer(CallInst call, bool mayOverlap)
    {
        var length = call.Operands[2];
        if (length is ConstantInt { IsZero: true })
        {
            EmitDiscarded(call.Operands[0]);
            EmitDiscarded(call.Operands[1]);
            return;
        }

        EmitAddress(call.Operands[0]);
        EmitAddress(call.Operands[1]);

        // A copy of a size the JIT knows becomes a few moves; cpblk says nothing of ranges that overlap
        if (!mayOverlap && length is ConstantInt { ZExtValue: <= 1 << 20 } known)
        {
            EmitCopyBlock((long)known.ZExtValue);
            return;
        }

        EmitValue(length, Extension.Zero);
        EmitConvert(CilTypes.Of(length.Type), CilType.I8, signed: false);
        _il.EmitToken(ILOpCode.Call, _module.MemoryCopyToken, 3, 0);
    }

    private void EmitMemorySet(CallInst call)
    {
        var length = call.Operands[2];
        if (length is ConstantInt { IsZero: true })
        {
            EmitDiscarded(call.Operands[0]);
            EmitDiscarded(call.Operands[1]);
            return;
        }

        EmitAddress(call.Operands[0]);
        if (length is ConstantInt { ZExtValue: > FirstByteFirst and <= 1 << 20 } && call.Operands[1] is ConstantInt)
        {
            // The first byte before the block (FirstByteFirst). Not of a value that is computed, which would be
            // computed twice: the JIT fills with one by a loop of the runtime's that only writes (it is zeroes
            // that go to the C library)
            _il.Emit(ILOpCode.Dup);
            EmitValue(call.Operands[1], Extension.Zero);
            _il.Emit(ILOpCode.Stind_i1);
        }

        EmitValue(call.Operands[1], Extension.Zero);
        if (length is ConstantInt { ZExtValue: <= 1 << 20 } known)
        {
            _il.LoadConstant((int)known.ZExtValue);
            _il.Unaligned(1);
            _il.Emit(ILOpCode.Initblk);
            return;
        }

        EmitValue(length, Extension.Zero);
        EmitConvert(CilTypes.Of(length.Type), CilType.I8, signed: false);
        _il.EmitToken(ILOpCode.Call, _module.MemoryFillToken, 3, 0);
    }

    // ---- Arithmetic that says whether it overflowed ----

    /// <summary>
    /// A sum or a difference that stops at the least and at the greatest number of its type. Nothing is called for it: a program
    /// that computes with such numbers does little else (the speech codec of Opus), and the runtime's operation of a number that
    /// is wider would be a call.
    /// </summary>
    private void EmitSaturating(CallInst call, string operation, CilType type, int bits)
    {
        bool isSigned = operation[0] == 's', isSum = operation[1..] == "add.sat";
        var extension = isSigned ? Extension.Sign : Extension.Zero;
        if (type == CilType.I128)
        {
            EmitValue(call.Operands[0], extension);
            EmitValue(call.Operands[1], extension);
            _il.LoadConstant(bits);
            _il.LoadConstant(isSigned ? 1 : 0);
            Ops(isSum ? "AddSaturate128" : "SubtractSaturate128", type, type, type, CilType.I4, CilType.I4);
            return;
        }

        // In 64 bits, which a sum of narrower numbers cannot leave
        int[] operands = [RentScratch(CilType.I8), RentScratch(CilType.I8)];
        int result = RentScratch(CilType.I8);
        foreach (var (i, operand) in operands.Index())
        {
            EmitValue(call.Operands[i], extension);
            EmitConvert(type, CilType.I8, isSigned);
            _il.StoreLocal(operand);
        }

        _il.LoadLocal(operands[0]);
        _il.LoadLocal(operands[1]);
        _il.Emit(isSum ? ILOpCode.Add : ILOpCode.Sub);
        _il.StoreLocal(result);
        if (isSigned)
        {
            EmitLimited(operands[0], operands[1], result, isSum, type, bits);
        }
        else
        {
            // All ones where a sum does not fit, or where a difference does, and no jump: in a loop it would be one that data
            // decides (zlib moves its table of positions by such a subtraction)
            _il.LoadLocal(result);
            if (bits == 64)
            {
                _il.LoadLocal(isSum ? result : operands[0]);
                _il.LoadLocal(operands[isSum ? 0 : 1]);
                _il.Emit(ILOpCode.Clt_un);
                _il.Emit(ILOpCode.Conv_u8);
                if (isSum)
                {
                    _il.Emit(ILOpCode.Neg);
                }
                else
                {
                    _il.LoadConstant(1L);
                    _il.Emit(ILOpCode.Sub);
                }
            }
            else
            {
                // (the sign of what is left up to the greatest number, or of the difference)
                if (isSum)
                {
                    _il.LoadConstant((1L << bits) - 1);
                    _il.LoadLocal(result);
                    _il.Emit(ILOpCode.Sub);
                }
                else
                {
                    _il.LoadLocal(result);
                }

                _il.LoadConstant(63);
                _il.Emit(ILOpCode.Shr);
                if (!isSum)
                {
                    _il.Emit(ILOpCode.Not);
                }
            }

            _il.Emit(isSum ? ILOpCode.Or : ILOpCode.And);
        }

        ReturnScratch(CilType.I8, operands[0]);
        ReturnScratch(CilType.I8, operands[1]);
        ReturnScratch(CilType.I8, result);
        EmitConvert(CilType.I8, type, signed: false);
    }

    /// <summary>
    /// Pushes the sum or the difference of two numbers with a sign, or the furthest number to its side where it does not fit.
    /// That is seldom so, and what computes it is jumped over.
    /// </summary>
    private void EmitLimited(int left, int right, int result, bool isSum, CilType type, int bits)
    {
        var fits = _il.DefineLabel();
        if (bits < 64)
        {
            // It fits if it is the same after it is cut to its width
            _il.LoadLocal(result);
            EmitConvert(CilType.I8, type, signed: true);
            EmitExtend(bits, type, Extension.Sign);
            EmitConvert(type, CilType.I8, signed: true);
            _il.LoadLocal(result);
            _il.Branch(ILOpCode.Beq, fits);
        }
        else
        {
            // It does not if the sum has the sign of neither number, or the difference not the first's, which is not the second's
            _il.LoadLocal(left);
            _il.LoadLocal(result);
            _il.Emit(ILOpCode.Xor);
            _il.LoadLocal(right);
            _il.LoadLocal(isSum ? result : left);
            _il.Emit(ILOpCode.Xor);
            _il.Emit(ILOpCode.And);
            _il.LoadConstant(0L);
            _il.Branch(ILOpCode.Bge, fits);
        }

        // The least number for a sign and the greatest for none. A sum that lost its highest bit has the wrong sign
        _il.LoadLocal(result);
        _il.LoadConstant(63);
        _il.Emit(ILOpCode.Shr);
        _il.LoadConstant(bits < 64 ? (1L << (bits - 1)) - 1 : long.MinValue);
        _il.Emit(ILOpCode.Xor);
        _il.StoreLocal(result);
        _il.MarkLabel(fits);
        _il.LoadLocal(result);
    }

    /// <summary>
    /// An operation whose result is a pair: the value, and whether it does not fit its type. Both are computed here
    /// into the two locals of the pair.
    /// </summary>
    private void EmitWithOverflow(CallInst call, string operation)
    {
        var valueType = ((StructType)call.Type).Elements[0];
        var type = CilTypes.Of(valueType);
        int bits = valueType.IntegerBits;
        bool unsigned = operation[0] == 'u';
        var slots = SlotsOf(call);
        int result = slots[0], overflow = slots[1];
        Value left = call.Operands[0], right = call.Operands[1];
        bool isNatural = bits == CilTypes.BitsOf(type), isProduct = operation[1..4] == "mul";
        var extension = unsigned ? Extension.Zero : Extension.Sign;

        if (type == CilType.I128 || (type == CilType.I8 && !isNatural && isProduct))
        {
            // Of more than 64 bits (the exact result of two operands of 64 with different signs has 65), or a product
            // that can have that many: the result is the operation's, and the runtime says of the operands' true
            // values whether it fits the width
            string name = operation[1..4] switch { "add" => "Add", "sub" => "Subtract", _ => "Multiply" };
            EmitValue(left, extension);
            EmitValue(right, extension);
            if (type == CilType.I128)
            {
                Ops(name + "128", CilType.I128, CilType.I128, CilType.I128);
            }
            else
            {
                _il.Emit(ILOpCode.Mul);
            }

            _il.StoreLocal(result);

            EmitValue(left, extension);
            EmitConvert(type, CilType.I128, signed: !unsigned);
            EmitValue(right, extension);
            EmitConvert(type, CilType.I128, signed: !unsigned);
            _il.LoadConstant(bits);
            _il.LoadConstant(unsigned ? 0 : 1);
            Ops(name + "Overflows128", CilType.I4, CilType.I128, CilType.I128, CilType.I4, CilType.I4);
            _il.StoreLocal(overflow);
            return;
        }

        if (!isNatural || (bits == 32 && isProduct))
        {
            // The operation is done exactly in 64 bits, where a result of up to 32 bits cannot wrap, nor a sum or a
            // difference of up to 63, and the result overflowed when it is not itself after being cut to the width
            // and extended again
            int wide = NewScratch(CilType.I8);
            EmitValue(left, extension);
            EmitConvert(type, CilType.I8, signed: !unsigned);
            EmitValue(right, extension);
            EmitConvert(type, CilType.I8, signed: !unsigned);
            _il.Emit(operation[1..4] switch { "add" => ILOpCode.Add, "sub" => ILOpCode.Sub, _ => ILOpCode.Mul });
            _il.StoreLocal(wide);

            _il.LoadLocal(wide);
            EmitConvert(CilType.I8, type, signed: false);
            _il.StoreLocal(result);

            _il.LoadLocal(result);
            EmitExtend(bits, type, extension);
            EmitConvert(type, CilType.I8, signed: !unsigned);
            _il.LoadLocal(wide);
            _il.Emit(ILOpCode.Ceq);
            EmitNot();
            _il.StoreLocal(overflow);
            return;
        }

        EmitValue(left);
        EmitValue(right);
        switch (operation)
        {
            case "uadd.with.overflow":
                // The sum wrapped when it is less than an operand
                _il.Emit(ILOpCode.Add);
                _il.StoreLocal(result);
                _il.LoadLocal(result);
                EmitValue(left);
                _il.Emit(ILOpCode.Clt_un);
                break;

            case "usub.with.overflow":
                _il.Emit(ILOpCode.Sub);
                _il.StoreLocal(result);
                EmitValue(left);
                EmitValue(right);
                _il.Emit(ILOpCode.Clt_un);
                break;

            case "sadd.with.overflow":
                // The sign of the sum differs from the signs of both operands
                _il.Emit(ILOpCode.Add);
                _il.StoreLocal(result);
                EmitValue(left);
                _il.LoadLocal(result);
                _il.Emit(ILOpCode.Xor);
                EmitValue(right);
                _il.LoadLocal(result);
                _il.Emit(ILOpCode.Xor);
                _il.Emit(ILOpCode.And);
                EmitInteger(UInt128.Zero, type);
                _il.Emit(ILOpCode.Clt);
                break;

            case "ssub.with.overflow":
                // The operands differ in sign, and the difference in sign from the first
                _il.Emit(ILOpCode.Sub);
                _il.StoreLocal(result);
                EmitValue(left);
                EmitValue(right);
                _il.Emit(ILOpCode.Xor);
                EmitValue(left);
                _il.LoadLocal(result);
                _il.Emit(ILOpCode.Xor);
                _il.Emit(ILOpCode.And);
                EmitInteger(UInt128.Zero, type);
                _il.Emit(ILOpCode.Clt);
                break;

            case "umul.with.overflow":
                // 64 bits: the product overflowed when the high half of the full product is not zero
                _il.Emit(ILOpCode.Mul);
                _il.StoreLocal(result);
                EmitValue(left);
                EmitValue(right);
                Ops("MultiplyHighUnsigned64", CilType.I8, CilType.I8, CilType.I8);
                _il.LoadConstant(0L);
                _il.Emit(ILOpCode.Cgt_un);
                break;

            default:
                // smul, 64 bits: the high half must be the sign of the low half, extended
                _il.Emit(ILOpCode.Mul);
                _il.StoreLocal(result);
                EmitValue(left);
                EmitValue(right);
                Ops("MultiplyHighSigned64", CilType.I8, CilType.I8, CilType.I8);
                _il.LoadLocal(result);
                _il.LoadConstant(63);
                _il.Emit(ILOpCode.Shr);
                _il.Emit(ILOpCode.Ceq);
                EmitNot();
                break;
        }

        _il.StoreLocal(overflow);
    }

    /// <summary>
    /// The product of two words as two (<see cref="IntegersOfTwoWords"/>). .NET's method is an instruction or two of the processor:
    /// it is called in place, since each method around it is one more for the JIT to inline.
    /// </summary>
    private void EmitProductOfWords(CallInst call, bool isSigned)
    {
        var word = isSigned ? SigType.Int64 : SigType.UInt64;
        int[] slots = SlotsOf(call);
        EmitValue(call.Operands[0]);
        EmitValue(call.Operands[1]);
        _il.LoadLocalAddress(slots[0]);
        _il.EmitToken(ILOpCode.Call, _module.ProductOfWords(word), 3, 1);
        _il.StoreLocal(slots[1]);
    }

    /// <summary>
    /// An integer of two words. They are written into it as into memory, which the JIT takes for its two fields: no method has to be inlined for it, as
    /// the JIT does not in a function with many locals. (What reads the flags is computed on its own here, also for a caller that the JIT inlines this
    /// function into and that stores the words.)
    /// </summary>
    private void EmitJoinedWords(Value low, Value high)
    {
        int whole = RentScratch(CilType.I128);
        for (int i = 0; i < 2; i++)
        {
            EmitWordAddress(whole, i);
            EmitValue(i == 0 ? low : high);
            KeepFromStoreBefore(CilType.I8);
            _il.Emit(ILOpCode.Stind_i8);
        }

        _il.LoadLocal(whole);
        ReturnScratch(CilType.I128, whole);
    }

    /// <summary>The two words of an integer, each into its local.</summary>
    private void EmitWordsApart(CallInst call)
    {
        int whole = RentScratch(CilType.I128);
        EmitValue(call.Operands[0]);
        _il.StoreLocal(whole);

        int[] slots = SlotsOf(call);
        for (int i = 0; i < 2; i++)
        {
            EmitWordAddress(whole, i);
            _il.Emit(ILOpCode.Ldind_i8);
            _il.StoreLocal(slots[i]);
        }

        ReturnScratch(CilType.I128, whole);
    }

    private void EmitWordAddress(int whole, int index)
    {
        _il.LoadLocalAddress(whole);
        _il.Emit(ILOpCode.Conv_u);
        if (index > 0)
        {
            _il.LoadConstant(8);
            _il.Emit(ILOpCode.Add);
        }
    }

    /// <summary>
    /// The function of the program that an intrinsic is a call of, where the program has one that takes what the
    /// intrinsic passes: a C library's. Null where it has none, or has something else by that name.
    /// </summary>
    private FunctionTarget? LibraryFunction(string name, FunctionType type)
    {
        if (!_program.Definitions.TryGetValue(name, out var definition))
        {
            return null;
        }

        var target = definition switch
        {
            Function function => _program.ResolveFunction(function),
            GlobalAlias alias => _program.ResolveFunction(alias),
            _ => null,
        };
        return target is DefinedFunction && _module.LowerStrictly(target.Type).Equals(_module.LowerStrictly(type)) ? target : null;
    }

    /// <summary>
    /// Leaves the thread pointer on the stack: what musl has in place of the register, which a thread that is new to the
    /// library is given here. Without musl there is none.
    /// </summary>
    /// <param name="reader">What reads it, for a message.</param>
    private void EmitThreadPointer(string reader)
    {
        if (LibraryFunction(Libcalls.ThreadPointer, new FunctionType { Return = _function.Parent.PointerType, Params = [] }) is not DefinedFunction target)
        {
            throw new CompileException(
                $"{reader} is not supported in a program that is not linked with musl (eng/musl/build.sh), whose thread pointer it reads");
        }

        EmitStateArgument();
        _il.EmitToken(ILOpCode.Call, _module.MethodToken(target), _module.ArgumentCount(_module.LowerStrictly(target.Type)), 1);
    }

    /// <summary>The fraction and the integer that a number is made of (<c>modf</c>).</summary>
    private void EmitParts(CallInst call)
    {
        var type = CilTypes.Of(call.Operands[0].Type);
        string suffix = FloatSuffix(type);
        var slots = SlotsOf(call);
        EmitValue(call.Operands[0]);
        Ops("Fraction" + suffix, type, type);
        _il.StoreLocal(slots[0]);
        EmitValue(call.Operands[0]);
        Ops("Truncate" + suffix, type, type);
        _il.StoreLocal(slots[1]);
    }

    /// <summary>
    /// The sine and the cosine of a number: two calls, of what a call of each by itself is. A C library has a function
    /// for both at once, which is no other than these two.
    /// </summary>
    private void EmitSineAndCosine(CallInst call)
    {
        string name = call.IntrinsicName!;
        var argument = call.Operands[0];
        var type = CilTypes.Of(argument.Type);
        var slots = SlotsOf(call);
        string[] functions = Libcalls.NamesOf(name);
        if (functions.Length != 2)
        {
            throw Unsupported(name);
        }

        var functionType = new FunctionType { Return = argument.Type, Params = [argument.Type] };
        for (int i = 0; i < functions.Length; i++)
        {
            EmitValue(argument);
            if (LibraryFunction(functions[i], functionType) is DefinedFunction target)
            {
                EmitStateArgument();
                _il.EmitToken(ILOpCode.Call, _module.MethodToken(target), _module.ArgumentCount(_module.LowerStrictly(target.Type)), 1);
            }
            else if (type == CilType.I128)
            {
                throw new CompileException(
                    $"the intrinsic '{name}' is a call of '{functions[i]}' of a C library, and the program has no such function");
            }
            else
            {
                Ops((i == 0 ? "Sin" : "Cos") + FloatSuffix(type), type, type);
            }

            _il.StoreLocal(slots[i]);
        }
    }

    /// <summary>What the runtime's helpers for a floating point type are named with.</summary>
    private static string FloatSuffix(CilType type) => type switch { CilType.R4 => "F32", CilType.R8 => "F64", _ => "F128" };

    private void EmitFloatIntrinsic(CallInst call, string operation, CilType type)
    {
        string suffix = FloatSuffix(type);
        foreach (var argument in call.Operands)
        {
            EmitValue(argument);
        }

        var parameters = new CilType[call.Operands.Length];
        Array.Fill(parameters, type);
        Ops(
            operation switch
            {
                "fabs" => "Abs",
                "sqrt" => "Sqrt",
                "floor" => "Floor",
                "ceil" => "Ceiling",
                "trunc" => "Truncate",
                "rint" or "nearbyint" or "roundeven" => "RoundToEven",
                "round" => "RoundAwayFromZero",
                "copysign" => "CopySign",
                "minnum" or "minimumnum" => "MinNumber",
                "maxnum" or "maximumnum" => "MaxNumber",
                "minimum" => "Minimum",
                "maximum" => "Maximum",
                "fma" when type == CilType.R8 && FloatsAsDoubles.IsFloat(call.Operands[0]) && FloatsAsDoubles.IsFloat(call.Operands[1]) => "MultiplyAddOfFloats",
                "fma" => "MultiplyAdd",
                "pow" => "Pow",

                // The rest are named as C names them: "sin" is "Sin", "atan2" is "Atan2"
                _ => char.ToUpperInvariant(operation[0]) + operation[1..],
            } + suffix,
            type,
            parameters);
    }
}
