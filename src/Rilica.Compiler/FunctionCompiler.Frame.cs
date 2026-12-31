using Rilica.Compiler.Emit;
using Rilica.IR;
using ILOpCode = System.Reflection.Metadata.ILOpCode;

namespace Rilica.Compiler;

/// <summary>
/// The frame of a function whose pointers are addresses of the host: it is on the stack of the thread that runs it.
/// </summary>
/// <remarks>
/// <para>
/// The frame is one local variable of the method, of a type that is only a size (<see cref="ModuleCompiler.FrameType"/>).
/// An address in it is the local's address and a number, which the JIT makes one operand of the instruction that
/// reads or writes there, and the method is inlined with it. (Memory that <c>localloc</c> gives at the entry would
/// do as well, but the JIT inlines no method that has more than 32 bytes of it, checks at the return of one that
/// nothing ran over its end, and keeps its address in a register.) The local is not cleared, as a variable of C is not.
/// </para>
/// <para>
/// The JIT puts such a local at an address of 8, whatever its type says. A frame with something in it that is to be
/// aligned beyond that has so many bytes more, and its address is rounded up once, when the function is entered. It
/// is then in a local of its own, as it is where the function is several methods, which the frame is common to.
/// </para>
/// <para>
/// Variables whose size is known only when the function runs take their memory from a region, from its end downwards:
/// <c>llvm.stacksave</c> is how far that has gone, and <c>llvm.stackrestore</c> goes back there, so an array in a loop
/// has the same bytes in every round. Where the region has not enough left there is a new one, twice as large at least,
/// and the old one is left: going back to a place in that then means that nothing in the new one is in use any more,
/// since it was begun after that place was noted.
/// </para>
/// <para>
/// Regions are memory that <c>localloc</c> gives, which the method's return gives back, and an exception that passes it.
/// But a method that has <c>localloc</c> anywhere pays for it everywhere: the JIT checks at each return that nothing ran
/// over its end, and on Arm64 it puts the frame pointer above the locals then, where one instruction reaches only
/// 256 bytes and any access to what is farther takes two. So a function whose variables hold no pointers has a local of
/// the method for its first region, and further ones from the thread (<c>VariableStack</c>), which it gives back before it
/// returns. (Pointers have to be on the stack: a garbage collector that the program brings along looks for them there.)
/// </para>
/// </remarks>
internal sealed partial class FunctionCompiler
{
    /// <summary>What the JIT aligns a local variable to, that is a structure.</summary>
    private const int LocalAlign = 8;

    // The method's local that is the frame, and what it has of the region for variables of any size: where the region
    // begins and ends, and where the lowest of the variables in it is. -1 until the function needs them
    private int _frameVariable = -1;
    private int _regionLowLocal = -1, _regionHighLocal = -1, _regionTopLocal = -1;

    /// <summary>
    /// The bytes of the first region where it is a local of the method. They are there in each call of the function, however
    /// large its variables are, so they are not many.
    /// </summary>
    private const int FirstRegion = 512;

    // Whether that is so, and the local
    private bool _hasOwnRegion;
    private int _regionVariable = -1;

    /// <summary>What the frame is aligned to at least, which the variables in it need not ask for.</summary>
    private int LeastFrameAlign => _module.UsesHostAddresses ? LocalAlign : 16;

    /// <summary>
    /// Whether the frame's address is that of the method's local, and is made wherever it is used; otherwise it is in
    /// <see cref="FrameLocal"/>.
    /// </summary>
    private bool IsFrameLocalToMethod => _module.UsesHostAddresses && !IsSplit && _frameAlign <= LocalAlign;

    /// <summary>Pushes the address of the frame, as a pointer of the program.</summary>
    private void EmitFrame()
    {
        if (IsFrameLocalToMethod)
        {
            EmitFrameVariable(_il);
            _il.Emit(ILOpCode.Conv_u8);
        }
        else
        {
            EmitFrameLocal();
        }
    }

    /// <summary>Pushes the frame's address from the local that has it, or from its place in memory in an interpreter's loop.</summary>
    private void EmitFrameLocal()
    {
        int local = FrameLocal;
        if (_frameAtRest >= 0 && _part == 0 && (_restsHeld & FrameAsRest) == 0)
        {
            _isFrameAtRest = true;
            local = _frameAtRest;
        }

        _il.LoadLocal(local);
    }

    /// <summary>Pushes the address of the frame, as an address of the host.</summary>
    private void EmitFrameAddress()
    {
        if (IsFrameLocalToMethod)
        {
            EmitFrameVariable(_il);
        }
        else
        {
            EmitFrameLocal();
            _il.Emit(ILOpCode.Conv_u);
        }
    }

    private void EmitFrameVariable(ILBuilder il)
    {
        if (_frameVariable < 0)
        {
            _frameVariable = NewLocal(CilType.Frame);
        }

        il.LoadLocalAddress(_frameVariable);
        il.Emit(ILOpCode.Conv_u);
    }

    /// <summary>The bytes of the method's local that is the frame.</summary>
    private long FrameVariableSize => Math.Max(_frameSize, LocalAlign) + (_frameAlign > LocalAlign ? _frameAlign - LocalAlign : 0);

    /// <summary>In the prologue: puts the address of the frame into its local, where one is used.</summary>
    private void EmitFrameOnThreadStack(ILBuilder prologue)
    {
        if (_frameLocal >= 0)
        {
            EmitFrameVariable(prologue);
            prologue.Emit(ILOpCode.Conv_u8);
            if (_frameAlign > LocalAlign)
            {
                prologue.LoadConstant((long)_frameAlign - 1);
                prologue.Emit(ILOpCode.Add);
                prologue.LoadConstant(-(long)_frameAlign);
                prologue.Emit(ILOpCode.And);
            }

            prologue.StoreLocal(_frameLocal);
            if (_isFrameAtRest)
            {
                prologue.LoadLocal(_frameLocal);
                prologue.StoreLocal(_frameAtRest);
            }

            if (_frameAddressLocal >= 0)
            {
                prologue.LoadLocal(_frameLocal);
                prologue.Emit(ILOpCode.Conv_u);
                prologue.StoreLocal(_frameAddressLocal);
            }
        }

        if (_regionTopLocal >= 0)
        {
            // (without one of its own there is no region yet: it ends where it begins)
            foreach (int local in (ReadOnlySpan<int>)[_regionLowLocal, _regionHighLocal, _regionTopLocal])
            {
                if (!_hasOwnRegion)
                {
                    prologue.LoadConstant(0L);
                }
                else
                {
                    EmitFirstRegion(prologue);
                    if (local != _regionLowLocal)
                    {
                        prologue.LoadConstant((long)FirstRegion);
                        prologue.Emit(ILOpCode.Add);
                    }
                }

                prologue.StoreLocal(local);
            }
        }
    }

    /// <summary>
    /// Whether a variable may hold a pointer. One of numbers of 16 and 32 bits does not. Bytes are what <c>alloca</c> gives, whatever
    /// the program does with them, and anything of 8 bytes or more is what a union with a pointer can be for LLVM.
    /// </summary>
    private static bool MayHoldPointer(IRType type) => type switch
    {
        ArrayType array => MayHoldPointer(array.Element),
        StructType structure => Array.Exists(structure.Elements, MayHoldPointer),
        _ => type is not (IntType { Bits: 16 or 32 } or FloatType { Bits: 16 or 32 }),
    };

    /// <summary>
    /// Pushes where the first region begins that is a local of the method. The thread knows the function's further ones by this
    /// address, since it is in the frame of the method.
    /// </summary>
    private void EmitFirstRegion(ILBuilder il)
    {
        if (_regionVariable < 0)
        {
            _regionVariable = NewLocal(CilType.Frame);
        }

        il.LoadLocalAddress(_regionVariable);
        il.Emit(ILOpCode.Conv_u);
        il.Emit(ILOpCode.Conv_u8);
    }

    /// <summary>Before a return: gives back the regions that are not the method's own.</summary>
    private void EmitRegionRelease()
    {
        if (!_hasOwnRegion)
        {
            return;
        }

        UseRegion();
        var isOwn = _il.DefineLabel();
        _il.LoadLocal(_regionLowLocal);
        EmitFirstRegion(_il);
        _il.Branch(ILOpCode.Beq, isOwn);
        EmitFirstRegion(_il);
        _il.EmitToken(ILOpCode.Call, _module.VariableStack("GiveBack", SigType.Void, SigType.Int64), 1, 0);
        _il.MarkLabel(isOwn);
    }

    private void UseRegion()
    {
        if (_regionTopLocal < 0)
        {
            _regionLowLocal = NewLocal(CilType.I8);
            _regionHighLocal = NewLocal(CilType.I8);
            _regionTopLocal = NewLocal(CilType.I8);
        }
    }

    /// <summary>Gives a variable of a size that is known now its memory. The evaluation stack is empty.</summary>
    private void EmitAllocaInRegion(AllocaInst alloca)
    {
        UseRegion();
        long align = Math.Max(16, alloca.Align);
        int size = RentScratch(CilType.I8), region = RentScratch(CilType.I8);
        var fits = _il.DefineLabel();

        // What it takes at most, wherever the place before it is
        EmitValue(alloca.Operands[0], Extension.Zero);
        EmitConvert(CilTypes.Of(alloca.Operands[0].Type), CilType.I8, signed: false);
        _il.LoadConstant(alloca.AllocatedType.Size);
        _il.Emit(ILOpCode.Mul);
        _il.StoreLocal(size);
        _il.LoadLocal(size);
        _il.LoadConstant(align);
        _il.Emit(ILOpCode.Add);
        _il.LoadLocal(_regionTopLocal);
        _il.LoadLocal(_regionLowLocal);
        _il.Emit(ILOpCode.Sub);
        _il.Branch(ILOpCode.Ble_un, fits);

        // max(size + align, 2 * (high - low)), and the evaluation stack has nothing but the size when it is allocated
        _il.LoadLocal(size);
        _il.LoadConstant(align);
        _il.Emit(ILOpCode.Add);
        _il.LoadLocal(_regionHighLocal);
        _il.LoadLocal(_regionLowLocal);
        _il.Emit(ILOpCode.Sub);
        _il.LoadConstant(1);
        _il.Emit(ILOpCode.Shl);
        Ops("UnsignedMax64", CilType.I8, CilType.I8, CilType.I8);
        _il.StoreLocal(region);
        if (_hasOwnRegion)
        {
            EmitFirstRegion(_il);
            _il.LoadLocal(_regionLowLocal);
            _il.LoadLocal(region);
            _il.EmitToken(ILOpCode.Call, _module.VariableStack("Take", SigType.Int64, SigType.Int64, SigType.Int64, SigType.Int64), 3, 1);
        }
        else
        {
            _il.LoadLocal(region);
            _il.Emit(ILOpCode.Conv_u);
            _il.Emit(ILOpCode.Localloc);
            _il.Emit(ILOpCode.Conv_u8);
        }

        _il.StoreLocal(_regionLowLocal);
        _il.LoadLocal(_regionLowLocal);
        _il.LoadLocal(region);
        _il.Emit(ILOpCode.Add);
        _il.Emit(ILOpCode.Dup);
        _il.StoreLocal(_regionHighLocal);
        _il.StoreLocal(_regionTopLocal);

        _il.MarkLabel(fits);
        _il.LoadLocal(_regionTopLocal);
        _il.LoadLocal(size);
        _il.Emit(ILOpCode.Sub);
        _il.LoadConstant(-align);
        _il.Emit(ILOpCode.And);
        _il.Emit(ILOpCode.Dup);
        _il.StoreLocal(_regionTopLocal);
        ReturnScratch(CilType.I8, region);
        ReturnScratch(CilType.I8, size);
        StoreResult(alloca);
    }

    /// <summary>Pushes how far the region is taken.</summary>
    private void EmitRegionTop()
    {
        UseRegion();
        _il.LoadLocal(_regionTopLocal);
    }

    /// <summary>Goes back to a place that was noted: to it, or to the region's end where it is in one before it.</summary>
    private void EmitRestoreRegion(Value saved) => EmitRestoreRegion(() => EmitValue(saved));

    /// <summary>The same for a place that code pushes.</summary>
    private void EmitRestoreRegion(Action emitSaved)
    {
        UseRegion();
        int place = RentScratch(CilType.I8);
        var isHere = _il.DefineLabel();
        emitSaved();
        _il.StoreLocal(place);
        _il.LoadLocal(place);
        _il.LoadLocal(_regionLowLocal);
        _il.Emit(ILOpCode.Sub);
        _il.LoadLocal(_regionHighLocal);
        _il.LoadLocal(_regionLowLocal);
        _il.Emit(ILOpCode.Sub);
        _il.Branch(ILOpCode.Ble_un, isHere);
        _il.LoadLocal(_regionHighLocal);
        _il.StoreLocal(place);
        _il.MarkLabel(isHere);
        _il.LoadLocal(place);
        _il.StoreLocal(_regionTopLocal);
        ReturnScratch(CilType.I8, place);
    }
}
