using ILOpCode = System.Reflection.Metadata.ILOpCode;
using Rilica.Compiler.Emit;
using Rilica.IR;

namespace Rilica.Compiler;

internal sealed partial class FunctionCompiler
{
    private int _addressLocal = -1;

    /// <summary>A local for the host address of an operation that uses it more than once.</summary>
    private int AddressLocal => _addressLocal >= 0 ? _addressLocal : _addressLocal = NewLocal(CilType.Ptr);

    private void EmitFence()
    {
        // With one thread in the program's code at a time there is nothing to order
        if (_module.Options.Atomics)
        {
            _il.EmitToken(ILOpCode.Call, _module.Ops("MemoryBarrier", SigType.Void), 0, 0);
        }
    }

    private void EmitAtomicReadModifyWrite(AtomicRMWInst rmw)
    {
        var type = CilTypes.Of(rmw.Type);
        long bytes = rmw.Type.StoreSize;
        if (type is not (CilType.I4 or CilType.I8) || bytes is not (1 or 2 or 4 or 8) || rmw.Operation == AtomicRMWOp.Unsupported)
        {
            throw new CompileException($"atomicrmw {rmw.Operation} of {rmw.Type} is not supported");
        }

        Value pointer = rmw.Operands[0], value = rmw.Operands[1];
        if (!_module.Options.Atomics)
        {
            EmitPlainReadModifyWrite(rmw, type);
            return;
        }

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
            if (rmw.Operation == AtomicRMWOp.Sub)
            {
                _il.Emit(ILOpCode.Neg);
            }

            _il.EmitToken(ILOpCode.Call, _module.Ops(direct + width, _module.Sig(type), SigType.NativeInt, _module.Sig(type)), 2, 1);
        }
        else
        {
            // An operation or a width without a method of its own: a loop of compare and exchange in the runtime
            EmitValue(value, Extension.Zero);
            EmitConvert(type, CilType.I8, signed: false);
            _il.LoadConstant((int)rmw.Operation);
            _il.LoadConstant((int)bytes);
            _il.EmitToken(
                ILOpCode.Call,
                _module.Ops("AtomicReadModifyWrite", SigType.Int64, SigType.NativeInt, SigType.Int64, SigType.Int32, SigType.Int32),
                4,
                1);
            EmitConvert(CilType.I8, type, signed: false);
        }

        StoreResult(rmw);
    }

    /// <summary>A read-modify-write as a load, the operation and a store: nothing else runs in between.</summary>
    private void EmitPlainReadModifyWrite(AtomicRMWInst rmw, CilType type)
    {
        Value pointer = rmw.Operands[0], value = rmw.Operands[1];
        int old = IsUsed(rmw) ? SlotsOf(rmw)[0] : NewLocal(type);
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
            throw new CompileException($"cmpxchg of {valueType} is not supported");
        }

        Value pointer = exchange.Operands[0], expected = exchange.Operands[1], replacement = exchange.Operands[2];
        var slots = SlotsOf(exchange);
        int found = slots[0], succeeded = slots[1];

        if (!_module.Options.Atomics)
        {
            int address = AddressLocal;
            var done = _il.DefineLabel();
            EmitAddress(pointer);
            _il.StoreLocal(address);
            _il.LoadLocal(address);
            EmitLoadFromAddress(valueType, 1, exchange.IsVolatile);
            _il.StoreLocal(found);

            // What was loaded is zero-extended, so the expected value is compared zero-extended
            _il.LoadLocal(found);
            EmitValue(expected, Extension.Zero);
            _il.Emit(ILOpCode.Ceq);
            _il.StoreLocal(succeeded);
            _il.LoadLocal(succeeded);
            _il.Branch(ILOpCode.Brfalse, done);
            _il.LoadLocal(address);
            EmitValue(replacement);
            EmitStoreToAddress(valueType, 1, exchange.IsVolatile);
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
