using System.Reflection.Metadata;
using Rilica.Compiler.Emit;
using Rilica.IR;

namespace Rilica.Compiler;

// What Arm64 has an instruction for (ArmInstructions). The code asks whether the processor is one of those and computes the
// value in one of two ways. The JIT knows which it is, and compiles that way alone:
//
//     if (AdvSimd.IsSupported > 0) goto arm;
//     ...the steps...
//     result = what they give;
//     goto end;
//   arm:
//     result = AdvSimd.X(...);
//   end:
//
// (The comparison is for Native AOT's compiler. Where a jump is for a constant being 0 or not, that drops the other way before the JIT sees the code,
// which costs the method its profile: ILBuilder.Reached. Of a comparison for an order it does not ask what it gives; the JIT does.)
internal sealed partial class FunctionCompiler
{
    // By the first of the steps that nothing else takes: the calls whose they are, the outermost first
    private readonly Dictionary<Instruction, List<CallInst>> _stepsOf = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<CallInst, ILLabel> _onArm = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<CallInst> _byStepsAlone = new(ReferenceEqualityComparer.Instance);

    private static bool IsOnArm(CallInst call) => call.IntrinsicName is { } name && ArmInstructions.Is(BaseName(name));

    /// <summary>
    /// Finds which of the instructions in front of such a call only compute what it takes on other processors. They are left out
    /// on Arm64: the JIT would drop most of them by itself, but no call of a method that it does not inline.
    /// </summary>
    private void PlanSteps()
    {
        // (each has three blocks. A block of the program that had more of them than a method may have, of which no part can be
        // made, would not be optimized at all: the rest of it is computed by the steps everywhere)
        int most = _module.Options.MethodLimits.Blocks / 6;
        foreach (var block in _function.Blocks)
        {
            int count = 0;
            for (int i = 0; i < block.Instructions.Count; i++)
            {
                if (block.Instructions[i] is not CallInst call || !IsOnArm(call) || !IsUsed(call))
                {
                    continue;
                }

                if (++count > most)
                {
                    _byStepsAlone.Add(call);
                }
                else if (FirstOfSteps(block, i, call) is { } first)
                {
                    if (!_stepsOf.TryGetValue(first, out var calls))
                    {
                        _stepsOf[first] = calls = [];
                    }

                    calls.Insert(0, call);
                }
            }
        }
    }

    private Instruction? FirstOfSteps(BasicBlock block, int at, CallInst call)
    {
        var taken = new Dictionary<Instruction, int>(ReferenceEqualityComparer.Instance);
        if (call.Operands[^1] is Instruction last)
        {
            taken[last] = 1;
        }

        Instruction? first = null;
        for (int i = at - 1; i >= 0; i--)
        {
            var step = block.Instructions[i];
            if (step is PhiInst or AllocaInst || step.Type is StructType || EffectsOf(step) != Effects.None || taken.GetValueOrDefault(step) != _uses[step.Id])
            {
                break;
            }

            first = step;
            for (int operand = 0; operand < step.Operands.Length; operand++)
            {
                if (OperandOf(step, operand) is Instruction value)
                {
                    taken[value] = taken.GetValueOrDefault(value) + 1;
                }
            }
        }

        return first;
    }

    /// <summary>Begins the steps that an instruction is the first of, if it is one.</summary>
    private void BeginSteps(Instruction first)
    {
        if (_stepsOf.TryGetValue(first, out var calls))
        {
            foreach (var call in calls)
            {
                BeginSteps(call);
            }
        }
    }

    private void BeginSteps(CallInst call)
    {
        _il.EmitToken(ILOpCode.Call, _module.ArmMethod(null), 0, 1);
        _il.LoadConstant(0);
        _il.Branch(ILOpCode.Bgt_un, _onArm[call] = _il.DefineLabel());
    }

    private void EmitOnArm(CallInst call)
    {
        // (what computes the operands is for its value alone)
        if (!IsUsed(call))
        {
            return;
        }

        int result = SlotsOf(call)[0];
        var type = TypeOf(call);
        bool isOnArm = !_byStepsAlone.Contains(call);
        if (isOnArm && !_onArm.ContainsKey(call))
        {
            BeginSteps(call);
        }

        if (CilTypes.IsVector(type))
        {
            EmitVector(call.Operands[^1], type);
        }
        else
        {
            EmitValue(call.Operands[^1]);
        }

        _il.StoreLocal(result);
        if (!isOnArm)
        {
            return;
        }

        var end = _il.DefineLabel();
        _il.Branch(ILOpCode.Br, end);
        _il.MarkLabel(_onArm[call]);
        var method = ArmInstructions.Of(BaseName(call.IntrinsicName!), call);
        int operand = 0;
        foreach (var parameter in method.Parameters)
        {
            for (int i = 0; i < parameter.Vectors; i++)
            {
                EmitForArm(call.Operands[operand++], parameter);
            }

            if (parameter.Vectors > 1)
            {
                _il.EmitToken(ILOpCode.Newobj, _module.ArmTuple(parameter), parameter.Vectors, 1);
            }
        }

        _il.EmitToken(ILOpCode.Call, _module.ArmMethod(method), method.Parameters.Length, 1);
        var made = method.Result;
        if (!CilTypes.IsVector(type))
        {
            VecMethod(made.Width, "ToScalar", s_t0, [VSig(made.Width, s_t0)], Elem(made.Lane, made.IsSigned));
        }
        else
        {
            if (made.Width == 64)
            {
                VecMethod(64, "ToVector128Unsafe", VSig(128, s_t0), [VSig(64, s_t0)], Elem(made.Lane, made.IsSigned));
            }

            EmitAs(128, made.Lane, made.IsSigned, CilTypes.LaneOf(type), false);
        }

        _il.StoreLocal(result);
        _il.MarkLabel(end);
    }

    /// <summary>Pushes a value as an instruction of Arm64's takes it: a number by itself is the first element of a vector.</summary>
    private void EmitForArm(Value value, ArmInstructions.Parameter parameter)
    {
        if (parameter.Width == 0)
        {
            _il.LoadConstant((int)((ConstantInt)value).ZExtValue);
            return;
        }

        if (value.Type is VectorType vector)
        {
            var type = CilTypes.Of(vector);
            EmitVector(value, type);
            EmitAs(128, CilTypes.LaneOf(type), false, parameter.Lane, parameter.IsSigned);
        }
        else
        {
            // (an integer goes to a register for vectors as the bits of floating point: that is one instruction, and what the
            // register had is of no matter to it. For an integer the JIT puts it into the vector that is there)
            EmitValue(value);
            var lane = parameter.Lane;
            if (!CilTypes.IsFloat(lane))
            {
                KeepFromStoreBefore(lane == Lane.U64 ? CilType.I8 : CilType.I4);
                if (lane == Lane.U64)
                {
                    lane = Lane.F64;
                    Ops("Int64BitsToDouble", CilType.R8, CilType.I8);
                }
                else
                {
                    lane = Lane.F32;
                    Ops("Int32BitsToSingle", CilType.R4, CilType.I4);
                }
            }

            VecMethod(128, "CreateScalarUnsafe", VSig(128, s_t0), [s_t0], Elem(lane));
            EmitAs(128, lane, false, parameter.Lane, parameter.IsSigned);
        }

        if (parameter.Width == 64)
        {
            VecMethod(128, "GetLower", VSig(64, s_t0), [VSig(128, s_t0)], Elem(parameter.Lane, parameter.IsSigned));
        }
    }
}
