using Rilica.IR;

namespace Rilica.AArch64.Lifting;

/// <summary>What a function does with the machine's stack.</summary>
internal enum StackUse
{
    None,

    /// <summary>It reads what C passes there, and nothing else: these are values, and there need be no stack.</summary>
    Arguments,

    All,
}

/// <summary>The stack pointer, and the memory that it points to.</summary>
/// <remarks>
/// <para>
/// The stack is one piece of memory for all functions that were machine code, since they read what their callers left there
/// and take of it as much as they compute. The stack pointer is a value like the other registers. Where the stack is used
/// up to is known to others by the position that is kept for them (<see cref="MachineCodeFunctions.SetStack"/>), and it is
/// written before something is called that may ask for it, where the two differ.
/// </para>
/// <para>
/// So the stack pointer may have only what is computed from what it was: an address from elsewhere is another stack (of a
/// coroutine, say), which others would not find their way back from.
/// </para>
/// </remarks>
internal sealed partial class FunctionLifter
{
    private StackUse _stackUse;

    /// <summary>The values that are positions of the stack as it was asked for them.</summary>
    private readonly HashSet<Value> _positions = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// What a register has after a call of a function that may change it: with what it had before. (Mostly the function does
    /// not, but that is not known of one that is called through a pointer.)
    /// </summary>
    private readonly Dictionary<Value, BeforeCall> _beforeCall = new(ReferenceEqualityComparer.Instance);

    /// <summary>What a register had before a call.</summary>
    /// <param name="Passed">The register at the call; null if what is called did not get it, and so cannot give the same back.</param>
    private readonly record struct BeforeCall(Value Value, RegisterAt? Passed);

    /// <summary>What the stack pointer was before a call after which it is where the position is that is read then.</summary>
    private readonly Dictionary<Value, Value> _stackBefore = new(ReferenceEqualityComparer.Instance);

    private readonly List<(CodePlace Place, Value Value)> _stackWrites = [];

    /// <summary>What C passes on the stack, by the bytes from the stack pointer: 8 bytes each.</summary>
    private readonly Dictionary<long, Value> _stackArguments = [];

    /// <summary>In the entry of a function that C calls: puts the arguments on the stack that are to be there.</summary>
    private void EnterStack(List<(PassedScalar Scalar, Value Value)> arguments, long size)
    {
        foreach (var (scalar, value) in arguments)
        {
            // (one of floating point of 32 bits may share its place with another)
            switch (value.Type)
            {
                case IntType { Bits: 128 }:
                    _stackArguments.Add(scalar.StackOffset, _build.Truncate(value, IRTypes.I64));
                    _stackArguments.Add(scalar.StackOffset + 8, _build.Truncate(_build.Shift(Opcode.LShr, value, 64), IRTypes.I64));
                    break;
                case FloatType { Bits: 64 }:
                    _stackArguments.Add(scalar.StackOffset, _build.Convert(Opcode.BitCast, value, IRTypes.I64));
                    break;
                case IntType:
                    _stackArguments.Add(scalar.StackOffset, value);
                    break;
            }
        }

        if (!HasStack)
        {
            return;
        }

        var position = ReadPosition(MachineCodeFunctions.EnterStack);
        var stack = _build.Subtract(position, InstructionBuilder.Constant(IRTypes.I64, CallingConvention.AlignUp(size, CallingConvention.StackAlign)));
        foreach (var (scalar, value) in arguments)
        {
            _build.Store(value, _build.PointerTo(stack, scalar.StackOffset));
        }

        _stackAtEntry = stack;
        _registers.Begin(_entry, Registers.StackPointer, stack);
        _registers.Begin(_entry, Registers.StackPosition, position);
    }

    private Value ReadPosition(string function)
    {
        var position = _build.Call(function, IRTypes.I64);
        _positions.Add(position);
        return position;
    }

    /// <summary>
    /// Whether there is a stack pointer: a function that C calls has none if it does nothing with the stack but read its
    /// arguments, and nor does what it calls.
    /// </summary>
    private bool HasStack => _function.TakesRegisters || _findings.Stack is not (StackUse.None or StackUse.Arguments);

    private Value ReadStack()
    {
        _stackUse = StackUse.All;
        return _registers.Read(_build.Block, Registers.StackPointer);
    }

    private void WriteStack(Value value)
    {
        _stackUse = StackUse.All;
        _stackWrites.Add((_place, value));
        _registers.Write(_build.Block, Registers.StackPointer, value);
    }

    /// <summary>
    /// What a load from the stack finds of the arguments, where the function does nothing else with the stack; null if it
    /// does, or for a place that has none.
    /// </summary>
    private Value? ReadArgument(long offset, IntType type)
    {
        const int slot = CallingConvention.StackSlot;
        long within = offset % slot;
        if (_function.TakesRegisters || _stackUse == StackUse.All || within + type.Size > slot || !_stackArguments.TryGetValue(offset - within, out var value))
        {
            return null;
        }

        // (whether it does something else the first translation shows)
        _stackUse = StackUse.Arguments;
        return _findings.Stack == StackUse.All ? null : _build.Truncate(_build.Shift(Opcode.LShr, value, (int)within * 8), type);
    }

    /// <summary>Has the position be where the stack pointer is, before something runs that may use the stack.</summary>
    private void SetStack()
    {
        if (!HasStack)
        {
            // (it may have been called from code that has one, which finds the position as it left it)
            return;
        }

        var stack = _registers.Read(_build.Block, Registers.StackPointer);
        if (!ReferenceEquals(stack, _registers.Read(_build.Block, Registers.StackPosition)))
        {
            _build.Call(MachineCodeFunctions.SetStack, IRTypes.Void, stack);
            _registers.Write(_build.Block, Registers.StackPosition, stack);
        }
    }

    /// <summary>After a call of a function that may have moved the stack pointer: it is where that one left it.</summary>
    private void ReadStackAgain()
    {
        var position = ReadPosition(MachineCodeFunctions.Stack);
        _stackBefore.Add(position, _registers.Read(_build.Block, Registers.StackPointer));
        _registers.Write(_build.Block, Registers.StackPointer, position);
        _registers.Write(_build.Block, Registers.StackPosition, position);
    }

    /// <summary>Whether a value is computed from what the stack pointer was, once all of the function is translated.</summary>
    private bool IsOfStack(Value value, Dictionary<Value, bool> known)
    {
        value = Known(value);
        if (_positions.Contains(value))
        {
            return true;
        }

        if (!known.TryAdd(value, true))
        {
            // (what a loop leads back to is of the stack if all else is)
            return known[value];
        }

        return known[value] = value switch
        {
            _ when _beforeCall.TryGetValue(value, out var before) => IsOfStack(before.Value, known),
            PhiInst phi => Array.TrueForAll(phi.Operands, operand => IsOfStack(operand, known)),
            Instruction { Op: Opcode.Select, Operands: [_, var one, var other] } => IsOfStack(one, known) && IsOfStack(other, known),
            Instruction { Op: Opcode.Add, Operands: [var left, var right] } => IsOfStack(left, known) || IsOfStack(right, known),
            Instruction { Op: Opcode.Sub or Opcode.And, Operands: [var left, _] } => IsOfStack(left, known),
            Instruction { Op: Opcode.IntToPtr, Operands: [var number] } => IsOfStack(number, known),
            GetElementPtrInst { Operands: [var start, ..] } => IsOfStack(start, known),

            // (a function puts there what it was)
            LoadInst { Operands: [var place] } => IsOfStack(place, known),
            _ => false,
        };
    }
}
