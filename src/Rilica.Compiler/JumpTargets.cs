using Rilica.IR;
using Rilica.Linker;

namespace Rilica.Compiler;

/// <summary>
/// The places of a function that a <c>longjmp</c> goes back to: its calls of <c>setjmp</c> (<see cref="Jumps"/>). The
/// function is rewritten so that it can be entered anew at each of them.
/// </summary>
/// <remarks>
/// <para>
/// Code of CIL cannot go to another place of the stack of calls. What it can do is throw an exception, which the method
/// that called <c>setjmp</c> catches, and that method goes on where the call was. So the function gets a new first block
/// that looks at which place is asked for: none, when the function is called, and its old first block follows; or the
/// place of one of its calls of <c>setjmp</c>, when a jump has come (<see cref="FunctionCompiler"/> has the whole function
/// in a <c>try</c>, and goes to the first block again from what catches the jump). A block with such a call is cut in
/// two there. The call itself becomes the noting of the place in the buffer, and the second half begins with what
/// <c>setjmp</c> returns: 0 after the noting, and the value of the jump when it is come to from the first block, by way of
/// a block that gives the program's stack back as far as it was taken when the place was noted.
/// </para>
/// <para>
/// The variables of the frame are those of the first block, so they go to the new one. With them is one more, of which
/// only the address is used: it tells this call of the function from every other that is running, which a jump has to
/// find.
/// </para>
/// <para>
/// This is the last of the rewritings. Those before it see a call of <c>setjmp</c> as the call that LLVM saw, and what
/// they do is right for the reasons it is right there: after this one, a value is used on ways that do not come past
/// its definition, and it has the value that it was last given (<see cref="FunctionCompiler"/> keeps it).
/// </para>
/// </remarks>
internal sealed class JumpTargets
{
    /// <summary>The intrinsics that only the function compiler knows, without the prefix.</summary>
    internal const string Label = "rilica.setjmp.label", Value = "rilica.setjmp.value", Save = "rilica.setjmp.save", Restore = "rilica.setjmp.restore";

    /// <summary>The intrinsics of what the linker makes, without the prefix.</summary>
    internal const string Jump = "rilica.longjmp", SetThroughPointer = "rilica.setjmp";

    private readonly Function _function;
    private readonly PointerType _pointer;
    private readonly IntType _int32 = new() { Bits = 32, Size = 4, StoreSize = 4, Align = 4 };
    private readonly IntType _int64 = new() { Bits = 64, Size = 8, StoreSize = 8, Align = 8 };
    private readonly VoidType _nothing = new();
    private readonly LabelType _label = new();

    private JumpTargets(Function function)
    {
        _function = function;
        _pointer = function.Parent.PointerType;
    }

    /// <summary>Rewrites a function that calls <c>setjmp</c>, and leaves every other as it is.</summary>
    public static void Run(ModuleCompiler module, Function function)
    {
        var calls = new List<(CallInst Call, Function? KeepsMask)>();
        foreach (var block in function.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is CallInst { Callee: Function callee } call &&
                    module.Program.ResolveFunction(callee) is DefinedFunction target && Jumps.IsSetter(target.Function))
                {
                    if (Refused(call, callee) is { } refused)
                    {
                        module.Report(function, refused, call.Line);
                        return;
                    }

                    // (what the program does not ask for, as most do not, is no call)
                    bool isAsked = call.Operands is [_, not ConstantInt { IsZero: true }];
                    calls.Add((call, isAsked ? Jumps.KeeperOf(target.Function) : null));
                }
            }
        }

        if (calls.Count > 0)
        {
            new JumpTargets(function).Rewrite(calls);
        }
    }

    /// <summary>What a call of such a function has that is not compiled, or null.</summary>
    private static string? Refused(CallInst call, Function callee)
    {
        if (call.Operands is not [{ Type: PointerType }, ..] || call.Type is not (VoidType or IntType { Bits: 32 }))
        {
            return $"a call of '{callee.Name}' that does not give a buffer and take a number of 32 bits is not supported";
        }

        return call.IsMustTail ? $"a call of '{callee.Name}' that must be a tail call (musttail) is not supported" : null;
    }

    private void Rewrite(List<(CallInst Call, Function? KeepsMask)> calls)
    {
        foreach (var (call, _) in calls)
        {
            LeaveLanding(call);
        }

        var entry = _function.Blocks[0];
        var dispatch = _function.InsertBlock(0, new BasicBlock { Type = _label });
        foreach (var variable in entry.Instructions.Where(static instruction => instruction is AllocaInst { Operands: [ConstantInt] }).ToList())
        {
            entry.Instructions.Remove(variable);
            Add(dispatch, variable, at: null);
        }

        var anchor = Add(dispatch, new AllocaInst { Type = _pointer, Op = Opcode.Alloca, AllocatedType = _int64, Align = 8, Operands = [Int64(1)] }, at: null);
        var label = Add(dispatch, Call(Label, _int32), at: null);
        var value = Add(dispatch, Call(Value, _int32), at: null);

        var cases = new List<(ConstantInt Value, BasicBlock Target)> { (Int32(0), entry) };
        foreach (var (call, keepsMask) in calls)
        {
            // What follows the call is a block of its own, which the blocks that came after the old one come after
            var before = call.Parent;
            int position = before.Instructions.IndexOf(call);
            var after = _function.InsertBlock(before.Index + 1, new BasicBlock { Type = _label });
            var rest = before.Instructions.GetRange(position + 1, before.Instructions.Count - position - 1);
            before.Instructions.RemoveRange(position, before.Instructions.Count - position);
            foreach (var block in _function.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    if (instruction is not PhiInst phi)
                    {
                        break;
                    }

                    if (Array.IndexOf(phi.IncomingBlocks, before) >= 0)
                    {
                        phi.IncomingBlocks = Array.ConvertAll(phi.IncomingBlocks, from => from == before ? after : from);
                    }
                }
            }

            int number = cases.Count;
            Add(before, Call(Save, _nothing, call.Operands[0], anchor, Int32(number)), call);
            var resumed = _function.AddBlock(new BasicBlock { Type = _label });
            Add(resumed, Call(Restore, _nothing), call);
            cases.Add((Int32(number), resumed));

            // Both ways go to what follows, each with its result, and keep the mask of signals or set it on the way
            var ways = new List<(BasicBlock From, Value Result)>();
            foreach (var (block, result) in (ReadOnlySpan<(BasicBlock, Value)>)[(before, Int32(0)), (resumed, value)])
            {
                var last = block;
                if (keepsMask is not null)
                {
                    if (call.Operands[1] is not ConstantInt)
                    {
                        last = _function.AddBlock(new BasicBlock { Type = _label });
                        Add(block, new SwitchInst { Type = _nothing, Op = Opcode.Switch, Operands = [call.Operands[1]], DefaultTarget = last, Cases = [(Int32(0), after)] }, call);
                        ways.Add((block, result));
                    }

                    Add(last, new CallInst { Type = _int32, Op = Opcode.Call, FunctionType = keepsMask.FunctionType, Callee = keepsMask, Operands = [call.Operands[0], result] }, call);
                }

                Add(last, Branch(after), call);
                ways.Add((last, result));
            }

            var returned = call.Type.IsVoid
                ? null
                : Add(
                    after,
                    new PhiInst
                    {
                        Type = call.Type,
                        Op = Opcode.Phi,
                        Operands = [.. ways.Select(static way => way.Result)],
                        IncomingBlocks = [.. ways.Select(static way => way.From)],
                    },
                    call);
            foreach (var moved in rest)
            {
                Add(after, moved, at: null);
            }

            if (returned is not null)
            {
                foreach (var user in _function.Blocks.SelectMany(static block => block.Instructions))
                {
                    if (Array.IndexOf(user.Operands, call) >= 0)
                    {
                        user.Operands = Array.ConvertAll(user.Operands, operand => operand == call ? returned : operand);
                    }
                }
            }
        }

        // (a number that is no place of this function: a buffer that something else has written)
        var nowhere = _function.AddBlock(new BasicBlock { Type = _label });
        Add(nowhere, new Instruction { Type = _nothing, Op = Opcode.Unreachable }, at: null);
        Add(dispatch, new SwitchInst { Type = _nothing, Op = Opcode.Switch, Operands = [label], DefaultTarget = nowhere, Cases = [.. cases] }, at: null);
    }

    /// <summary>
    /// Has the way to the landing pad gone where a call of <c>setjmp</c> has one, as in a function of C++ with something to
    /// destroy: no exception comes out of the noting of a place, and what a jump comes to is behind the call.
    /// </summary>
    private void LeaveLanding(CallInst call)
    {
        var block = call.Parent;
        var code = block.Instructions;
        int begin = code.FindLastIndex(static instruction => instruction is CallInst { IntrinsicName: Unwinding.Begin });
        if (block.Terminator is not BranchInst { IsOfLanding: true, FalseTarget: { } normal, TrueTarget: var pad } branch || begin > code.IndexOf(call))
        {
            return;
        }

        code.Remove(branch);
        code.Remove((Instruction)branch.Operands[0]);
        code.RemoveAt(begin);
        Add(block, Branch(normal), call);

        // (a pad of no other call is left as it is, with nothing that leads there)
        if (_function.Blocks.Exists(other => other != block && Dominators.SuccessorsOf(other.Terminator).Contains(pad)))
        {
            foreach (var phi in pad.Instructions.TakeWhile(static instruction => instruction is PhiInst).Cast<PhiInst>())
            {
                var ways = phi.Operands.Zip(phi.IncomingBlocks).Where(way => way.Second != block).ToArray();
                (phi.Operands, phi.IncomingBlocks) = (Array.ConvertAll(ways, static way => way.First), Array.ConvertAll(ways, static way => way.Second));
            }
        }
    }

    /// <summary>Puts an instruction at the end of a block, as code of the line that another is of.</summary>
    private static T Add<T>(BasicBlock block, T instruction, Instruction? at) where T : Instruction
    {
        instruction.Parent = block;
        if (at is not null)
        {
            instruction.Location = at.Location;
        }

        block.Instructions.Add(instruction);
        return instruction;
    }

    private CallInst Call(string name, IRType returns, params Value[] operands)
    {
        var signature = new FunctionType { Return = returns, Params = Array.ConvertAll(operands, static operand => operand.Type) };
        return new CallInst
        {
            Type = returns,
            Op = Opcode.Call,
            FunctionType = signature,
            Callee = new Function { Type = _pointer, Name = "llvm." + name, FunctionType = signature, Linkage = Linkage.External },
            Operands = operands,
        };
    }

    private BranchInst Branch(BasicBlock to) => new() { Type = _nothing, Op = Opcode.Br, TrueTarget = to };

    private ConstantInt Int32(int value) => new() { Type = _int32, Value = (uint)value };

    private ConstantInt Int64(long value) => new() { Type = _int64, Value = (ulong)value };
}
