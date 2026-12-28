using ILOpCode = System.Reflection.Metadata.ILOpCode;
using Rilica.Compiler.Emit;
using Rilica.IR;

namespace Rilica.Compiler;

internal sealed partial class FunctionCompiler
{
    /// <summary>
    /// How many bytes .NET reads, writes or changes in one step (<see cref="Interlocked"/>). A lock around more would be no
    /// answer: who reads or changes one half alone, as programs do that keep a counter beside a pointer, does not ask it, and
    /// neither does another library of the process.
    /// </summary>
    internal const int WidestAtomic = 8;

    /// <summary>What is said behind the name of an atomic operation that is not compiled, where its width is the reason.</summary>
    internal static string WhyNotAtomic(IRType type) =>
        type.StoreSize > WidestAtomic
            ? $": .NET has nothing that reads or changes {type.StoreSize} bytes in one step. A lock in the program can guard such a value"
            : "";

    private int _addressLocal = -1;

    /// <summary>A local for the host address of an operation that uses it more than once.</summary>
    private int AddressLocal => _addressLocal >= 0 ? _addressLocal : _addressLocal = NewScratch(CilType.Ptr);

    /// <summary>
    /// A barrier. Sequentially consistent, nothing moves across it. Of a weaker ordering it keeps loads before it
    /// and stores after it, which a processor that orders them so itself does for nothing.
    /// </summary>
    private void EmitFence(AtomicOrdering ordering = AtomicOrdering.SequentiallyConsistent)
    {
        // With one thread in the program's code at a time there is nothing to order
        if (!_module.HasAtomics)
        {
            return;
        }

        if (ordering == AtomicOrdering.SequentiallyConsistent)
        {
            // An atomic operation that changes nothing, on a word of the state. (Interlocked.MemoryBarrier is one
            // on the top of the thread's own stack, where the return address is: in a function of a few accesses
            // and a return it measured 10 ns, and this 5.)
            if (_module.HasStateArgument)
            {
                _il.LoadArgument(StateArgument);
                _il.EmitToken(ILOpCode.Ldflda, _module.BarrierField.Token, 1, 1);
            }
            else
            {
                _il.EmitToken(ILOpCode.Ldsflda, _module.BarrierField.Token, 0, 1);
            }

            _il.EmitToken(ILOpCode.Call, _module.Ops("FullBarrier", SigType.Void, SigType.ByRef(SigType.Int32)), 1, 0);
            return;
        }

        if (ordering is AtomicOrdering.Acquire or AtomicOrdering.AcquireRelease)
        {
            _il.EmitToken(ILOpCode.Call, _module.Ops("ReadBarrier", SigType.Void), 0, 0);
        }

        if (ordering is AtomicOrdering.Release or AtomicOrdering.AcquireRelease)
        {
            _il.EmitToken(ILOpCode.Call, _module.Ops("WriteBarrier", SigType.Void), 0, 0);
        }
    }

    // A variable of the frame that is a barrier's word and nothing else: it has no place in the frame
    private const long BarrierWord = -1;

    private bool IsBarrierWord(Value pointer) =>
        pointer is AllocaInst alloca && _frameOffsets.TryGetValue(alloca, out long offset) && offset == BarrierWord;

    /// <summary>
    /// Finds the variables that are there only for a barrier: a word of the stack on which an atomic operation is
    /// done that changes nothing (<c>atomicrmw or ptr %word, i32 0</c>), whose result nobody reads, and which is
    /// otherwise only stored to. It is how a full barrier is written where no instruction says one (x86's is a
    /// locked operation on the stack), and how a kernel whose WebAssembly toolchain drops fences writes all of its
    /// barriers. The operation is compiled as the barrier, and the word is no variable: a function that has no
    /// other needs no frame for it.
    /// </summary>
    private void FindBarrierWords()
    {
        // The words that such an operation is done on, and whether nothing else is done with them
        Dictionary<AllocaInst, bool>? words = null;
        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is AtomicRMWInst rmw && rmw.Operands[0] is AllocaInst word && IsStatic(word))
                {
                    words ??= new(ReferenceEqualityComparer.Instance);
                    bool changesNothing = rmw.Operands[1] is ConstantInt { IsZero: true } &&
                        rmw.Operation is AtomicRMWOp.Or or AtomicRMWOp.Add or AtomicRMWOp.Sub or AtomicRMWOp.Xor;
                    words[word] = changesNothing && !IsUsed(rmw) && words.GetValueOrDefault(word, true);
                }
            }
        }

        if (words is null)
        {
            return;
        }

        void Other(Value value)
        {
            if (value is AllocaInst alloca && words.ContainsKey(alloca))
            {
                words[alloca] = false;
            }
        }

        foreach (var block in _function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                switch (instruction)
                {
                    case AtomicRMWInst rmw:
                        // (as the address it was looked at above)
                        Other(rmw.Operands[1]);
                        break;

                    case StoreInst { Operands: [Constant, AllocaInst] }:
                        // A constant stored to it is what it begins as
                        break;

                    case CallInst { IntrinsicName: { } name } when name.StartsWith("llvm.lifetime.", StringComparison.Ordinal):
                        break;

                    default:
                        foreach (var operand in instruction.Operands)
                        {
                            Other(operand);
                        }

                        if (instruction is CallInst call)
                        {
                            Other(call.Callee);
                        }

                        break;
                }
            }
        }

        foreach (var (word, isBarrier) in words)
        {
            if (isBarrier)
            {
                _frameOffsets[word] = BarrierWord;
            }
        }
    }

    private void EmitAtomicReadModifyWrite(AtomicRMWInst rmw)
    {
        var type = CilTypes.Of(rmw.Type);
        long bytes = rmw.Type.StoreSize;
        if (type is not (CilType.I4 or CilType.I8 or CilType.R4 or CilType.R8) || bytes is not (1 or 2 or 4 or 8) || rmw.Operation == AtomicRMWOp.Unsupported)
        {
            throw new CompileException($"atomicrmw {rmw.Operation} of {rmw.Type} is not supported{WhyNotAtomic(rmw.Type)}");
        }

        Value pointer = rmw.Operands[0], value = rmw.Operands[1];
        if (IsBarrierWord(pointer))
        {
            EmitFence(rmw.Ordering);
            return;
        }

        if (!_module.HasAtomics)
        {
            EmitPlainReadModifyWrite(rmw, type);
            return;
        }

        // (a number with digits after the point is its bits: compared as a number, NaN is not equal to itself)
        var bits = BitsTypeOf(type);
        string width = bytes == 4 ? "32" : "64";
        string? direct = rmw.Operation switch
        {
            AtomicRMWOp.Xchg => "AtomicExchange",
            AtomicRMWOp.Add or AtomicRMWOp.Sub => "AtomicAdd",
            AtomicRMWOp.And => "AtomicAnd",
            AtomicRMWOp.Or => "AtomicOr",
            AtomicRMWOp.Xor => "AtomicXor",
            _ => null,
        };

        EmitAddress(pointer);
        if (direct is not null && bytes is 4 or 8)
        {
            EmitValue(value);
            EmitReinterpret(type, bits);
            if (rmw.Operation == AtomicRMWOp.Sub)
            {
                _il.Emit(ILOpCode.Neg);
            }

            _il.EmitToken(ILOpCode.Call, _module.Ops(direct + width, _module.Sig(bits), SigType.NativeInt, _module.Sig(bits)), 2, 1);
        }
        else
        {
            // An operation or a width without a method of its own: a loop of compare and exchange in the runtime
            EmitValue(value, Extension.Zero);
            EmitReinterpret(type, bits);
            EmitConvert(bits, CilType.I8, signed: false);
            _il.LoadConstant((int)rmw.Operation);
            _il.LoadConstant((int)bytes);
            _il.EmitToken(
                ILOpCode.Call,
                _module.Ops("AtomicReadModifyWrite", SigType.Int64, SigType.NativeInt, SigType.Int64, SigType.Int32, SigType.Int32),
                4,
                1);
            EmitConvert(CilType.I8, bits, signed: false);
        }

        EmitReinterpret(bits, type);
        StoreResult(rmw);
    }

    /// <summary>The type of the integers that hold the bits of a number of a type.</summary>
    private static CilType BitsTypeOf(CilType type) => type switch { CilType.R4 => CilType.I4, CilType.R8 => CilType.I8, _ => type };

    /// <summary>A read-modify-write as a load, the operation and a store: nothing else runs in between.</summary>
    private void EmitPlainReadModifyWrite(AtomicRMWInst rmw, CilType type)
    {
        Value pointer = rmw.Operands[0], value = rmw.Operands[1];
        int old = IsUsed(rmw) ? SlotsOf(rmw)[0] : NewScratch(type);
        int address = AddressLocal;
        EmitAddress(pointer);
        _il.StoreLocal(address);
        _il.LoadLocal(address);
        EmitLoadFromAddress(rmw.Type, 1, rmw.IsVolatile);
        _il.StoreLocal(old);

        _il.LoadLocal(address);
        switch (rmw.Operation)
        {
            case AtomicRMWOp.Xchg:
                EmitValue(value);
                break;

            case AtomicRMWOp.Add or AtomicRMWOp.Sub or AtomicRMWOp.And or AtomicRMWOp.Or or AtomicRMWOp.Xor or AtomicRMWOp.Nand:
                _il.LoadLocal(old);
                EmitValue(value);
                _il.Emit(rmw.Operation switch
                {
                    AtomicRMWOp.Add => ILOpCode.Add,
                    AtomicRMWOp.Sub => ILOpCode.Sub,
                    AtomicRMWOp.Or => ILOpCode.Or,
                    AtomicRMWOp.Xor => ILOpCode.Xor,
                    _ => ILOpCode.And,
                });
                if (rmw.Operation == AtomicRMWOp.Nand)
                {
                    _il.Emit(ILOpCode.Not);
                }

                break;

            case AtomicRMWOp.FAdd or AtomicRMWOp.FSub when type is CilType.R4 or CilType.R8:
                _il.LoadLocal(old);
                EmitValue(value);
                _il.Emit(rmw.Operation == AtomicRMWOp.FAdd ? ILOpCode.Add : ILOpCode.Sub);
                break;

            case AtomicRMWOp.FAdd or AtomicRMWOp.FSub or AtomicRMWOp.FMax or AtomicRMWOp.FMin or AtomicRMWOp.FMaximum or AtomicRMWOp.FMinimum:
            {
                var bits = BitsTypeOf(type);
                _il.LoadLocal(old);
                EmitReinterpret(type, bits);
                EmitConvert(bits, CilType.I8, signed: false);
                EmitValue(value);
                EmitReinterpret(type, bits);
                EmitConvert(bits, CilType.I8, signed: false);
                _il.LoadConstant((int)rmw.Operation);
                _il.LoadConstant((int)rmw.Type.StoreSize);
                Ops("AtomicResult", CilType.I8, CilType.I8, CilType.I8, CilType.I4, CilType.I4);
                EmitConvert(CilType.I8, bits, signed: false);
                EmitReinterpret(bits, type);
                break;
            }

            default:
            {
                // Minimum and maximum, signed and unsigned: the old value is extended as the comparison needs it
                bool unsigned = rmw.Operation is AtomicRMWOp.UMax or AtomicRMWOp.UMin;
                var extension = unsigned ? Extension.Zero : Extension.Sign;
                _il.LoadLocal(old);
                EmitExtend(rmw.Type.IntegerBits, type, extension);
                EmitValue(value, extension);
                Ops(
                    (unsigned ? "Unsigned" : "Signed") + (rmw.Operation is AtomicRMWOp.Max or AtomicRMWOp.UMax ? "Max" : "Min") + (type == CilType.I4 ? "32" : "64"),
                    type,
                    type,
                    type);
                break;
            }
        }

        EmitStoreToAddress(rmw.Type, 1, rmw.IsVolatile);
    }

    /// <summary>
    /// <c>cmpxchg</c>: the result is a pair, the value found and whether the exchange was made.
    /// </summary>
    private void EmitCompareExchange(AtomicCmpXchgInst exchange)
    {
        var valueType = exchange.Operands[1].Type;
        var type = CilTypes.Of(valueType);
        long bytes = valueType.StoreSize;
        if (type is not (CilType.I4 or CilType.I8) || bytes is not (1 or 2 or 4 or 8))
        {
            throw new CompileException($"cmpxchg of {valueType} is not supported{WhyNotAtomic(valueType)}");
        }

        Value pointer = exchange.Operands[0], expected = exchange.Operands[1], replacement = exchange.Operands[2];
        var slots = SlotsOf(exchange);
        int found = slots[0], succeeded = slots[1];

        if (!_module.HasAtomics)
        {
            int address = AddressLocal;
            var done = _il.DefineLabel();
            EmitAddress(pointer);
            _il.StoreLocal(address);
            _il.LoadLocal(address);
            EmitLoadFromAddress(valueType, 1, exchange.IsVolatile);
            _il.StoreLocal(found);

            // What was loaded is zero-extended, so the expected value is compared zero-extended. Whether it
            // exchanged is a constant on each of the two ways, and the JIT follows a constant to the branch that
            // tests it: "exchange, and if that failed ..." is one comparison and one jump. (As the comparison's
            // result, kept and tested twice, it was made a number, tested for the store and tested again.)
            var differs = _il.DefineLabel();
            _il.LoadLocal(found);
            EmitValue(expected, Extension.Zero);
            _il.Branch(ILOpCode.Bne_un, differs);
            _il.LoadLocal(address);
            EmitValue(replacement);
            EmitStoreToAddress(valueType, 1, exchange.IsVolatile);
            _il.LoadConstant(1);
            _il.StoreLocal(succeeded);
            _il.Branch(ILOpCode.Br, done);
            _il.MarkLabel(differs);
            _il.LoadConstant(0);
            _il.StoreLocal(succeeded);
            _il.MarkLabel(done);
            return;
        }

        EmitAddress(pointer);
        if (bytes is 4 or 8)
        {
            EmitValue(expected);
            EmitValue(replacement);
            _il.EmitToken(
                ILOpCode.Call,
                _module.Ops("AtomicCompareExchange" + (bytes == 4 ? "32" : "64"), _module.Sig(type), SigType.NativeInt, _module.Sig(type), _module.Sig(type)),
                3,
                1);
        }
        else
        {
            EmitValue(expected, Extension.Zero);
            _il.Emit(ILOpCode.Conv_u8);
            EmitValue(replacement, Extension.Zero);
            _il.Emit(ILOpCode.Conv_u8);
            _il.LoadConstant((int)bytes);
            _il.EmitToken(
                ILOpCode.Call,
                _module.Ops("AtomicCompareExchange", SigType.Int64, SigType.NativeInt, SigType.Int64, SigType.Int64, SigType.Int32),
                4,
                1);
            _il.Emit(ILOpCode.Conv_i4);
        }

        _il.StoreLocal(found);
        _il.LoadLocal(found);
        EmitValue(expected, bytes is 4 or 8 ? Extension.Any : Extension.Zero);
        _il.Emit(ILOpCode.Ceq);
        _il.StoreLocal(succeeded);
    }
}
