using System.Buffers.Binary;
using Rilica.IR;

namespace Rilica.Wasm;

/// <content>
/// The code of an object's functions. WebAssembly's code is for a stack and its control flow is nested (blocks,
/// loops, ifs, and branches out of them); the IR has values and basic blocks. A function is translated in one pass
/// over its instructions: the stack and the locals hold values of the IR as the pass goes, and where two ways meet
/// (the end of a block, the start of a loop) a local that differs between them becomes a phi.
/// </content>
public static partial class WasmObjectReader
{
    /// <summary>One instruction of a function's code, with what follows its opcode.</summary>
    private sealed class Operation
    {
        public byte Code;

        /// <summary>The number that follows the opcode 0xFC.</summary>
        public int Extended;

        /// <summary>An index, a constant (the bits of one with a fraction), or the offset of an access to memory.</summary>
        public long Operand;

        /// <summary>The relocation of the operand, where the object has one for it.</summary>
        public Relocation? Relocation;

        /// <summary>The labels of a table of branches; the last is for every index beyond the others.</summary>
        public int[]? Targets;

        /// <summary>The type of the value that a block, a loop or an if leaves, where it leaves one.</summary>
        public IRType? Result;

        /// <summary>Of a block, a loop, an if and an else: the place of its end.</summary>
        public int End = -1;

        /// <summary>Of an if: the place of its else, where it has one.</summary>
        public int Else = -1;
    }

    private sealed partial class Translation
    {
        /// <summary>More locals than any function has: a count beyond it is a file that is not an object.</summary>
        private const int MaxLocals = 1 << 20;

        private readonly Dictionary<string, Function> _intrinsics = new(StringComparer.Ordinal);

        private void TranslateBody(ReadOnlySpan<byte> data, Function function, (int Start, int End) body)
        {
            var reader = new WasmReader(data[..body.End], body.Start);
            var locals = new List<IRType>(function.FunctionType.Params);
            for (int groups = reader.ReadIndex(); groups > 0; groups--)
            {
                int count = reader.ReadIndex();
                byte type = reader.ReadByte();
                if (type is not (0x7F or 0x7E or 0x7D or 0x7C))
                {
                    throw new UntranslatedException($"a local of the type 0x{type:x2} of WebAssembly (a vector or a reference): {NotTranslated}");
                }

                if (count > MaxLocals - locals.Count)
                {
                    throw new WasmObjectException($"function '{function.Name}' has more locals than {MaxLocals}");
                }

                for (int i = 0; i < count; i++)
                {
                    locals.Add(_typesOf.Of(type));
                }
            }

            var operations = Decode(ref reader, function);
            new Body(this, function, [.. locals]).Translate(operations);
        }

        private const string NotTranslated =
            "an object's code is translated where it is of the instructions of WebAssembly 1.0, the sign extensions, the conversions that do not trap and the copying and filling of memory";

        /// <summary>
        /// Reads the instructions of a function, and finds for each block, loop and if where it ends. An instruction
        /// that is not translated ends the reading: the function is then one that is not compiled.
        /// </summary>
        private List<Operation> Decode(ref WasmReader reader, Function function)
        {
            var operations = new List<Operation>();
            var open = new Stack<int>();
            bool ended = false;
            while (!reader.AtEnd)
            {
                if (ended)
                {
                    throw new WasmObjectException($"function '{function.Name}' has code after its end");
                }

                var operation = new Operation { Code = reader.ReadByte() };
                switch (operation.Code)
                {
                    case 0x02 or 0x03 or 0x04:
                        operation.Result = ReadBlockType(ref reader);
                        open.Push(operations.Count);
                        break;

                    case 0x05:
                        if (open.Count == 0 || operations[open.Peek()] is not { Code: 0x04, Else: < 0 } condition)
                        {
                            throw new WasmObjectException($"function '{function.Name}' has an else without its if");
                        }

                        condition.Else = operations.Count;
                        break;

                    case 0x0B:
                        if (open.Count == 0)
                        {
                            ended = true;
                        }
                        else
                        {
                            var opened = operations[open.Pop()];
                            opened.End = operations.Count;
                            if (opened.Else >= 0)
                            {
                                operations[opened.Else].End = operations.Count;
                            }
                        }

                        break;

                    case 0x0C or 0x0D or 0x20 or 0x21 or 0x22:
                        operation.Operand = reader.ReadIndex();
                        break;

                    case 0x0E:
                    {
                        var targets = new int[reader.ReadIndex() + 1];
                        for (int i = 0; i < targets.Length; i++)
                        {
                            targets[i] = reader.ReadIndex();
                        }

                        operation.Targets = targets;
                        break;
                    }

                    case 0x10 or 0x12 or 0x23 or 0x24:
                        operation.Relocation = RelocationAt(reader.Position);
                        operation.Operand = reader.ReadIndex();
                        break;

                    case 0x11 or 0x13:
                        // The type, then the table: a program has one table of functions
                        operation.Operand = reader.ReadIndex();
                        reader.ReadIndex();
                        break;

                    case 0x1C:
                        // A select that names its type is the select
                        reader.Skip(reader.ReadIndex());
                        operation.Code = 0x1B;
                        break;

                    case >= 0x28 and <= 0x3E:
                        // The alignment, then the offset, which a relocation may make the address of a symbol
                        reader.ReadUnsigned();
                        operation.Relocation = RelocationAt(reader.Position);
                        operation.Operand = (long)reader.ReadUnsigned();
                        break;

                    case 0x3F or 0x40:
                        reader.ReadByte();
                        break;

                    case 0x41 or 0x42:
                        operation.Relocation = RelocationAt(reader.Position);
                        operation.Operand = reader.ReadSigned();
                        break;

                    case 0x43:
                        operation.Operand = BinaryPrimitives.ReadInt32LittleEndian(reader.ReadBytes(4));
                        break;

                    case 0x44:
                        operation.Operand = BinaryPrimitives.ReadInt64LittleEndian(reader.ReadBytes(8));
                        break;

                    case 0x00 or 0x01 or 0x0F or 0x1A or 0x1B or (>= 0x45 and <= 0xC4):
                        break;

                    case 0xFC:
                        operation.Extended = reader.ReadIndex();
                        switch (operation.Extended)
                        {
                            case <= 7:
                                break;
                            case 10:
                                reader.Skip(2);
                                break;
                            case 11:
                                reader.Skip(1);
                                break;
                            default:
                                throw new UntranslatedException($"the instruction 0xfc {operation.Extended} of WebAssembly (of tables or of data segments): {NotTranslated}");
                        }

                        break;

                    default:
                        throw new UntranslatedException(
                            $"the instruction 0x{operation.Code:x2} of WebAssembly{KindOf(operation.Code)}: {NotTranslated}");
                }

                operations.Add(operation);
            }

            return ended ? operations : throw new WasmObjectException($"function '{function.Name}' does not end");
        }

        private static string KindOf(byte opcode) => opcode switch
        {
            0xFD => " (of vectors)",
            0xFE => " (of threads)",
            0x06 or 0x07 or 0x08 or 0x09 or 0x0A or 0x18 or 0x19 or 0x1F => " (of exceptions)",
            0x12 or 0x13 => " (a call in the place of a return)",
            0x25 or 0x26 or 0xD0 or 0xD1 or 0xD2 => " (of references)",
            _ => "",
        };

        private Relocation? RelocationAt(int position) =>
            _codeRelocations.TryGetValue(position - _codeStart, out var relocation) ? relocation : null;

        /// <summary>What a block leaves: nothing, or one value. (A type's number stands for more, or for what it takes.)</summary>
        private IRType? ReadBlockType(ref WasmReader reader) => reader.ReadSigned() switch
        {
            -0x40 => null,
            -1 => _typesOf.I32,
            -2 => _typesOf.I64,
            -3 => _typesOf.F32,
            -4 => _typesOf.F64,
            _ => throw new UntranslatedException($"a block of WebAssembly that takes values, or leaves more than one or one that is no number: {NotTranslated}"),
        };

        private Function Intrinsic(string name, IRType result, params IRType[] parameters)
        {
            if (!_intrinsics.TryGetValue(name, out var function))
            {
                function = new Function
                {
                    Type = _typesOf.Pointer,
                    Name = name,
                    FunctionType = new FunctionType { Return = result, Params = parameters },
                    Linkage = Linkage.External,
                };
                function.Arguments = [.. parameters.Select(static (p, n) => new Argument { Type = p, Index = n })];
                _module.Add(function);
                _intrinsics[name] = function;
            }

            return function;
        }

        /// <summary>A block, a loop, an if or the function itself, while the pass is in it.</summary>
        private sealed class Frame
        {
            /// <summary>The opcode that began it, or 0 for the function.</summary>
            public required byte Kind { get; init; }

            /// <summary>Where a branch to it goes: the start of a loop, and of the others what follows their end.</summary>
            public required BasicBlock Target { get; init; }

            public IRType? Result { get; init; }

            /// <summary>The height of the stack where it began.</summary>
            public required int Height { get; init; }

            /// <summary>The ways to <see cref="Target"/>, each with the locals as they are on it.</summary>
            public List<(BasicBlock From, Value[] Locals, Value? Result)> Edges { get; } = [];

            /// <summary>Of a loop: the phi of each local that the loop sets.</summary>
            public PhiInst?[]? Phis { get; init; }

            /// <summary>Of an if: the block of its other side, and the locals as they were when it began.</summary>
            public BasicBlock? Else { get; init; }

            public Value[]? LocalsAtStart { get; init; }

            public bool HasElse { get; set; }
        }

        /// <summary>The pass over one function's instructions.</summary>
        private sealed class Body
        {
            private readonly Translation _owner;
            private readonly Function _function;
            private readonly IRType[] _localTypes;
            private readonly WasmTypes _typesOf;
            private readonly List<Value> _stack = [];
            private readonly List<Frame> _frames = [];
            private Value[] _locals;

            /// <summary>The block that instructions are added to, or null where the code is not reached.</summary>
            private BasicBlock? _current;

            public Body(Translation owner, Function function, IRType[] localTypes)
            {
                _owner = owner;
                _function = function;
                _localTypes = localTypes;
                _typesOf = owner._typesOf;

                // The parameters, then the locals, which begin as zero
                _locals = new Value[localTypes.Length];
                for (int i = 0; i < _locals.Length; i++)
                {
                    _locals[i] = i < function.Arguments.Length ? function.Arguments[i] : Zero(localTypes[i]);
                }
            }

            public void Translate(List<Operation> operations)
            {
                _current = _function.AddBlock(NewBlock());
                var result = _function.FunctionType.Return;
                _frames.Add(new Frame { Kind = 0, Target = NewBlock(), Result = result.IsVoid ? null : result, Height = 0 });
                for (int i = 0; i < operations.Count; i++)
                {
                    var operation = operations[i];
                    if (_current is null)
                    {
                        // Code that is not reached: nothing is made of it, up to the else or the end that it is in
                        if (operation.Code is 0x02 or 0x03 or 0x04)
                        {
                            i = operation.End;
                            continue;
                        }

                        if (operation.Code is not (0x05 or 0x0B))
                        {
                            continue;
                        }
                    }

                    Translate(operation, operations, i);
                }
            }

            // ---- Values ----

            private BasicBlock NewBlock() => new() { Type = _typesOf.Label };

            private static Constant Zero(IRType type) => type is IntType integer
                ? new ConstantInt { Type = integer, Value = 0 }
                : new ConstantFloat { Type = type, Value = 0 };

            private static ConstantInt Integer(IRType type, ulong value) => new() { Type = type, Value = value };

            /// <summary>The integer of a type whose every bit is set: -1.</summary>
            private static ulong MinusOne(IRType type) => ((IntType)type).Bits == 32 ? uint.MaxValue : ulong.MaxValue;

            private T Append<T>(T instruction)
                where T : Instruction
            {
                instruction.Parent = _current!;
                _current!.Instructions.Add(instruction);
                return instruction;
            }

            private Instruction Append(Opcode op, IRType type, params Value[] operands) =>
                Append(new Instruction { Type = type, Op = op, Operands = operands });

            private void Push(Value value) => _stack.Add(value);

            private Value Peek() =>
                _stack.Count > 0 ? _stack[^1] : throw new WasmObjectException($"function '{_function.Name}': the stack is empty where a value is used");

            private Value Pop()
            {
                var value = Peek();
                _stack.RemoveAt(_stack.Count - 1);
                return value;
            }

            private void Truncate(int height)
            {
                if (_stack.Count > height)
                {
                    _stack.RemoveRange(height, _stack.Count - height);
                }
            }

            private int Local(Operation operation) => operation.Operand < _locals.Length
                ? (int)operation.Operand
                : throw new WasmObjectException($"function '{_function.Name}': the local {operation.Operand}, where it has {_locals.Length}");

            private CallInst Call(Value callee, FunctionType type, params Value[] arguments) => Call(callee, type, arguments, isTail: false);

            private CallInst Call(Value callee, FunctionType type, Value[] arguments, bool isTail) => Append(new CallInst
            {
                Type = type.Return,
                Op = Opcode.Call,
                Callee = callee,
                FunctionType = type,
                Operands = arguments,
                ArgumentAttributes = new ParameterAttributes[arguments.Length],
                IsTailCall = isTail,
                IsMustTail = isTail,
            });

            /// <summary>Calls a function with the arguments on the stack, and for a tail call returns what it returned.</summary>
            private void CallOrReturnCall(Value callee, FunctionType type, bool isTail)
            {
                var call = Call(callee, type, PopArguments(type), isTail);
                if (isTail)
                {
                    Append(Opcode.Ret, _typesOf.Void, type.Return.IsVoid ? [] : [call]);
                    _current = null;
                }
                else if (!type.Return.IsVoid)
                {
                    Push(call);
                }
            }

            private CallInst CallIntrinsic(string name, IRType result, IRType[] parameters, params Value[] arguments)
            {
                var function = _owner.Intrinsic(name, result, parameters);
                return Call(function, function.FunctionType, arguments);
            }

            /// <summary>The arguments of a call, the last of which is on top of the stack.</summary>
            private Value[] PopArguments(FunctionType type)
            {
                var arguments = new Value[type.Params.Length];
                for (int i = arguments.Length - 1; i >= 0; i--)
                {
                    arguments[i] = Pop();
                }

                return arguments;
            }

            /// <summary>Whether a number is not zero, as a branch, an if and a select ask of their operand.</summary>
            private Value Condition(Value value)
            {
                // The number is most often the outcome of a comparison, which is the answer itself
                if (value is Instruction { Op: Opcode.ZExt, Operands: [ICmpInst or FCmpInst] } extended)
                {
                    return extended.Operands[0];
                }

                return Append(new ICmpInst { Type = _typesOf.I1, Op = Opcode.ICmp, Predicate = IntPredicate.Ne, Operands = [value, Zero(value.Type)] });
            }

            private void PushComparison(IntPredicate predicate, Value left, Value right) => Push(Append(
                Opcode.ZExt,
                _typesOf.I32,
                Append(new ICmpInst { Type = _typesOf.I1, Op = Opcode.ICmp, Predicate = predicate, Operands = [left, right] })));

            private static string NameOf(IRType type) => type switch
            {
                IntType integer => $"i{integer.Bits}",
                FloatType { Bits: 32 } => "f32",
                _ => "f64",
            };

            // ---- Control flow ----

            private Frame Label(long depth) => depth < _frames.Count
                ? _frames[^((int)depth + 1)]
                : throw new WasmObjectException($"function '{_function.Name}': a branch out of {depth + 1} blocks, where it is in {_frames.Count}");

            /// <summary>
            /// Notes that the block goes to what a frame's label names, with the locals as they are now and, where
            /// the label takes a value, the value on top of the stack.
            /// </summary>
            private void AddEdge(Frame frame)
            {
                // A table of branches may name a label twice: the values of the way are the same
                foreach (var (from, _, _) in frame.Edges)
                {
                    if (from == _current)
                    {
                        return;
                    }
                }

                // The start of a loop takes no value: what the loop leaves is on the stack at its end
                var result = frame.Kind != 0x03 && frame.Result is not null ? Peek() : null;
                frame.Edges.Add((_current!, (Value[])_locals.Clone(), result));
            }

            private void Jump(Frame frame)
            {
                AddEdge(frame);
                Append(new BranchInst { Type = _typesOf.Void, Op = Opcode.Br, TrueTarget = frame.Target });
                _current = null;
            }

            private void BeginLoop(Operation operation, List<Operation> operations, int index)
            {
                var start = NewBlock();
                var frame = new Frame
                {
                    Kind = 0x03,
                    Target = start,
                    Result = operation.Result,
                    Height = _stack.Count,
                    Phis = new PhiInst?[_locals.Length],
                };
                AddEdge(frame);
                Append(new BranchInst { Type = _typesOf.Void, Op = Opcode.Br, TrueTarget = start });
                _current = _function.AddBlock(start);

                // A local that the loop sets is, at the loop's start, the value of the way the start was come to. The
                // ways back are known at the loop's end, where the phis get their values.
                for (int i = index + 1; i < operation.End; i++)
                {
                    if (operations[i].Code is 0x21 or 0x22 && Local(operations[i]) is var local && frame.Phis[local] is null)
                    {
                        var phi = Append(new PhiInst { Type = _localTypes[local], Op = Opcode.Phi, IncomingBlocks = [] });
                        frame.Phis[local] = phi;
                        _locals[local] = phi;
                    }
                }

                _frames.Add(frame);
            }

            private void BeginIf(Operation operation)
            {
                var condition = Condition(Pop());
                BasicBlock then = NewBlock(), otherwise = NewBlock();
                Append(new BranchInst { Type = _typesOf.Void, Op = Opcode.Br, Operands = [condition], TrueTarget = then, FalseTarget = otherwise });
                _frames.Add(new Frame
                {
                    Kind = 0x04,
                    Target = NewBlock(),
                    Result = operation.Result,
                    Height = _stack.Count,
                    Else = otherwise,
                    LocalsAtStart = (Value[])_locals.Clone(),
                });
                _current = _function.AddBlock(then);
            }

            /// <summary>Goes on in the other side of an if, with the stack and the locals as they were when the if began.</summary>
            private void BeginElse(Frame frame)
            {
                if (_current is not null)
                {
                    Jump(frame);
                }

                frame.HasElse = true;
                Truncate(frame.Height);
                _locals = frame.LocalsAtStart!;
                _current = _function.AddBlock(frame.Else!);
            }

            private void End()
            {
                var frame = _frames[^1];
                _frames.RemoveAt(_frames.Count - 1);
                if (frame.Kind == 0x03)
                {
                    // The code goes on from the loop's end as it is; the loop's start now knows the ways to it
                    for (int local = 0; local < _locals.Length; local++)
                    {
                        if (frame.Phis![local] is { } phi)
                        {
                            phi.IncomingBlocks = [.. frame.Edges.Select(static edge => edge.From)];
                            phi.Operands = [.. frame.Edges.Select(edge => edge.Locals[local])];
                        }
                    }

                    if (_current is null)
                    {
                        Truncate(frame.Height);
                    }

                    return;
                }

                if (frame.Kind == 0x04 && !frame.HasElse)
                {
                    // An if without an else has one that does nothing
                    BeginElse(frame);
                }

                if (_current is not null)
                {
                    Jump(frame);
                }

                Truncate(frame.Height);
                if (frame.Edges.Count == 0)
                {
                    // Nothing comes to what follows
                    return;
                }

                // Where the ways meet, a local that is not the same value on each of them is a phi, and so is the
                // value that the block leaves
                _current = _function.AddBlock(frame.Target);
                var edges = frame.Edges;
                BasicBlock[] from = [.. edges.Select(static edge => edge.From)];
                _locals = edges[0].Locals;
                for (int local = 0; local < _locals.Length && edges.Count > 1; local++)
                {
                    if (edges.Exists(edge => !ReferenceEquals(edge.Locals[local], _locals[local])))
                    {
                        Value[] values = [.. edges.Select(edge => edge.Locals[local])];
                        _locals[local] = Append(new PhiInst { Type = _localTypes[local], Op = Opcode.Phi, IncomingBlocks = from, Operands = values });
                    }
                }

                Value? result = edges[0].Result;
                if (result is not null && edges.Exists(edge => !ReferenceEquals(edge.Result, result)))
                {
                    result = Append(new PhiInst { Type = frame.Result!, Op = Opcode.Phi, IncomingBlocks = from, Operands = [.. edges.Select(static edge => edge.Result!)] });
                }

                if (frame.Kind == 0)
                {
                    Append(Opcode.Ret, _typesOf.Void, result is null ? [] : [result]);
                    _current = null;
                }
                else if (result is not null)
                {
                    Push(result);
                }
            }

            private void BranchIf(Frame frame)
            {
                var condition = Condition(Pop());
                var next = NewBlock();
                AddEdge(frame);
                Append(new BranchInst { Type = _typesOf.Void, Op = Opcode.Br, Operands = [condition], TrueTarget = frame.Target, FalseTarget = next });
                _current = _function.AddBlock(next);
            }

            private void BranchByTable(int[] targets)
            {
                var index = Pop();
                var otherwise = Label(targets[^1]);
                AddEdge(otherwise);
                var cases = new (ConstantInt, BasicBlock)[targets.Length - 1];
                for (int i = 0; i < cases.Length; i++)
                {
                    var frame = Label(targets[i]);
                    AddEdge(frame);
                    cases[i] = (Integer(_typesOf.I32, (uint)i), frame.Target);
                }

                Append(new SwitchInst { Type = _typesOf.Void, Op = Opcode.Switch, Operands = [index], DefaultTarget = otherwise.Target, Cases = cases });
                _current = null;
            }

            // ---- Instructions ----

            private void Translate(Operation operation, List<Operation> operations, int index)
            {
                byte code = operation.Code;
                switch (code)
                {
                    case 0x00:
                        Append(Opcode.Unreachable, _typesOf.Void);
                        _current = null;
                        break;

                    case 0x01:
                        break;

                    case 0x02:
                        _frames.Add(new Frame { Kind = 0x02, Target = NewBlock(), Result = operation.Result, Height = _stack.Count });
                        break;

                    case 0x03:
                        BeginLoop(operation, operations, index);
                        break;

                    case 0x04:
                        BeginIf(operation);
                        break;

                    case 0x05:
                        BeginElse(_frames[^1]);
                        break;

                    case 0x0B:
                        End();
                        break;

                    case 0x0C:
                        Jump(Label(operation.Operand));
                        break;

                    case 0x0D:
                        BranchIf(Label(operation.Operand));
                        break;

                    case 0x0E:
                        BranchByTable(operation.Targets!);
                        break;

                    case 0x0F:
                        Jump(_frames[0]);
                        break;

                    case 0x10 or 0x12:
                    {
                        Value callee = operation.Relocation is { } known ? _owner._symbolValues[known.SymbolIndex] : _owner._functions[(int)operation.Operand];
                        var type = callee is Function target ? target.FunctionType : _owner.TypeOfFunction(_owner._symbols[operation.Relocation!.Value.SymbolIndex].Index);
                        CallOrReturnCall(callee, type, isTail: code == 0x12);
                        break;
                    }

                    case 0x11 or 0x13:
                    {
                        // A function's address is its number in the table, which is what a pointer to it is. The instruction takes
                        // the lower half of one of 64 bits: where that was cut off for it the whole one is taken
                        var type = _owner.TypeOfShape((int)operation.Operand);
                        var number = Pop();
                        var callee = Append(
                            Opcode.IntToPtr,
                            _typesOf.Pointer,
                            number is Instruction { Op: Opcode.Trunc, Operands: [var whole] } && whole.Type == _typesOf.Address ? whole : AsAddress(number));
                        CallOrReturnCall(callee, type, isTail: code == 0x13);
                        break;
                    }

                    case 0x1A:
                        Pop();
                        break;

                    case 0x1B:
                    {
                        // The first of the two values where the number on top is not zero
                        var condition = Condition(Pop());
                        Value second = Pop(), first = Pop();
                        Push(Append(Opcode.Select, first.Type, condition, first, second));
                        break;
                    }

                    case 0x20:
                        Push(_locals[Local(operation)]);
                        break;
                    case 0x21:
                        _locals[Local(operation)] = Pop();
                        break;
                    case 0x22:
                        _locals[Local(operation)] = Peek();
                        break;

                    case 0x23 or 0x24:
                    {
                        var accessor = _owner.GlobalAccessor((int)operation.Operand, operation.Relocation, isSet: code == 0x24);
                        var call = Call(accessor, accessor.FunctionType, code == 0x24 ? [Pop()] : []);
                        if (code == 0x23)
                        {
                            Push(call);
                        }

                        break;
                    }

                    // The loads, of which those of fewer bits than their result extend what they load
                    case >= 0x28 and <= 0x35:
                    {
                        var (result, loaded, signed) = code switch
                        {
                            0x28 => ((IRType)_typesOf.I32, (IRType)_typesOf.I32, false),
                            0x29 => (_typesOf.I64, _typesOf.I64, false),
                            0x2A => (_typesOf.F32, _typesOf.F32, false),
                            0x2B => (_typesOf.F64, _typesOf.F64, false),
                            0x2C => (_typesOf.I32, _typesOf.I8, true),
                            0x2D => (_typesOf.I32, _typesOf.I8, false),
                            0x2E => (_typesOf.I32, _typesOf.I16, true),
                            0x2F => (_typesOf.I32, _typesOf.I16, false),
                            0x30 => (_typesOf.I64, _typesOf.I8, true),
                            0x31 => (_typesOf.I64, _typesOf.I8, false),
                            0x32 => (_typesOf.I64, _typesOf.I16, true),
                            0x33 => (_typesOf.I64, _typesOf.I16, false),
                            0x34 => (_typesOf.I64, _typesOf.I32, true),
                            _ => (_typesOf.I64, _typesOf.I32, false),
                        };
                        Value value = Append(new LoadInst { Type = loaded, Op = Opcode.Load, Align = 1, Operands = [Address(operation)] });
                        Push(loaded == result ? value : Append(signed ? Opcode.SExt : Opcode.ZExt, result, value));
                        break;
                    }

                    // The stores, of which those of fewer bits than their operand store its low ones
                    case >= 0x36 and <= 0x3E:
                    {
                        IRType stored = code switch
                        {
                            0x36 => _typesOf.I32,
                            0x37 => _typesOf.I64,
                            0x38 => _typesOf.F32,
                            0x39 => _typesOf.F64,
                            0x3A or 0x3C => _typesOf.I8,
                            0x3B or 0x3D => _typesOf.I16,
                            _ => _typesOf.I32,
                        };
                        Value value = Pop();
                        var address = Address(operation);
                        if (value.Type != stored)
                        {
                            value = Append(Opcode.Trunc, stored, value);
                        }

                        Append(new StoreInst { Type = _typesOf.Void, Op = Opcode.Store, Align = 1, Operands = [value, address] });
                        break;
                    }

                    case 0x3F:
                        // In pages, as the intrinsic of clang's that is this instruction gives it
                        Push(CallIntrinsic(
                            $"llvm.wasm.memory.size.{NameOf(_typesOf.Address)}", _typesOf.Address, [_typesOf.I32], Integer(_typesOf.I32, 0)));
                        break;

                    case 0x40:
                        Push(CallIntrinsic(
                            $"llvm.wasm.memory.grow.{NameOf(_typesOf.Address)}",
                            _typesOf.Address,
                            [_typesOf.I32, _typesOf.Address],
                            Integer(_typesOf.I32, 0),
                            Pop()));
                        break;

                    case 0x41:
                        // The address of a symbol, where addresses are of 32 bits
                        Push(operation.Relocation is { } symbol
                            ? _owner.RelocatedConstant(symbol, _typesOf.I32)
                            : Integer(_typesOf.I32, (uint)operation.Operand));
                        break;

                    case 0x42:
                        Push(operation.Relocation is { } wide
                            ? _owner.RelocatedConstant(wide, _typesOf.I64)
                            : Integer(_typesOf.I64, (ulong)operation.Operand));
                        break;

                    case 0x43:
                        Push(new ConstantFloat { Type = _typesOf.F32, Value = BitConverter.Int32BitsToSingle((int)operation.Operand) });
                        break;

                    case 0x44:
                        Push(new ConstantFloat { Type = _typesOf.F64, Value = BitConverter.Int64BitsToDouble(operation.Operand) });
                        break;

                    // Whether an integer is zero
                    case 0x45 or 0x50:
                    {
                        var value = Pop();
                        PushComparison(IntPredicate.Eq, value, Zero(value.Type));
                        break;
                    }

                    // The comparisons of integers: of 32 bits from 0x46, of 64 from 0x51
                    case (>= 0x46 and <= 0x4F) or (>= 0x51 and <= 0x5A):
                    {
                        Value right = Pop(), left = Pop();
                        PushComparison(
                            (code - (code < 0x50 ? 0x46 : 0x51)) switch
                            {
                                0 => IntPredicate.Eq,
                                1 => IntPredicate.Ne,
                                2 => IntPredicate.Slt,
                                3 => IntPredicate.Ult,
                                4 => IntPredicate.Sgt,
                                5 => IntPredicate.Ugt,
                                6 => IntPredicate.Sle,
                                7 => IntPredicate.Ule,
                                8 => IntPredicate.Sge,
                                _ => IntPredicate.Uge,
                            },
                            left,
                            right);
                        break;
                    }

                    // The comparisons of numbers with a fraction, none of which holds of what is no number but "ne"
                    case >= 0x5B and <= 0x66:
                    {
                        Value right = Pop(), left = Pop();
                        var predicate = ((code - 0x5B) % 6) switch
                        {
                            0 => FloatPredicate.Oeq,
                            1 => FloatPredicate.Une,
                            2 => FloatPredicate.Olt,
                            3 => FloatPredicate.Ogt,
                            4 => FloatPredicate.Ole,
                            _ => FloatPredicate.Oge,
                        };
                        Push(Append(
                            Opcode.ZExt,
                            _typesOf.I32,
                            Append(new FCmpInst { Type = _typesOf.I1, Op = Opcode.FCmp, Predicate = predicate, Operands = [left, right] })));
                        break;
                    }

                    // The counts of an integer's bits
                    case 0x67 or 0x68 or 0x69 or 0x79 or 0x7A or 0x7B:
                    {
                        var value = Pop();
                        string type = NameOf(value.Type);
                        Push((code - (code < 0x79 ? 0x67 : 0x79)) switch
                        {
                            // (the count of a zero is the width)
                            0 => CallIntrinsic($"llvm.ctlz.{type}", value.Type, [value.Type, _typesOf.I1], value, Integer(_typesOf.I1, 0)),
                            1 => CallIntrinsic($"llvm.cttz.{type}", value.Type, [value.Type, _typesOf.I1], value, Integer(_typesOf.I1, 0)),
                            _ => CallIntrinsic($"llvm.ctpop.{type}", value.Type, [value.Type], value),
                        });
                        break;
                    }

                    // The arithmetic of integers: of 32 bits from 0x6A, of 64 from 0x7C
                    case (>= 0x6A and <= 0x78) or (>= 0x7C and <= 0x8A):
                    {
                        Value right = Pop(), left = Pop();
                        Push(IntegerOperation(code - (code < 0x7C ? 0x6A : 0x7C), left, right));
                        break;
                    }

                    // The arithmetic of numbers with a fraction: of 32 bits from 0x8B, of 64 from 0x99
                    case >= 0x8B and <= 0xA6:
                    {
                        int which = code - (code < 0x99 ? 0x8B : 0x99);
                        if (which < 7)
                        {
                            // (the nearest integer is the even one of two that are as near)
                            var value = Pop();
                            string name = which switch { 0 => "fabs", 2 => "ceil", 3 => "floor", 4 => "trunc", 5 => "roundeven", _ => "sqrt" };
                            Push(which == 1
                                ? Append(Opcode.FNeg, value.Type, value)
                                : CallIntrinsic($"llvm.{name}.{NameOf(value.Type)}", value.Type, [value.Type], value));
                        }
                        else
                        {
                            // The smaller and the larger are no number where an operand is none, and tell the zeros apart
                            Value right = Pop(), left = Pop();
                            string name = which switch { 11 => "minimum", 12 => "maximum", _ => "copysign" };
                            Push(which switch
                            {
                                7 => Append(Opcode.FAdd, left.Type, left, right),
                                8 => Append(Opcode.FSub, left.Type, left, right),
                                9 => Append(Opcode.FMul, left.Type, left, right),
                                10 => Append(Opcode.FDiv, left.Type, left, right),
                                _ => CallIntrinsic($"llvm.{name}.{NameOf(left.Type)}", left.Type, [left.Type, left.Type], left, right),
                            });
                        }

                        break;
                    }

                    case 0xA7:
                        Push(Append(Opcode.Trunc, _typesOf.I32, Pop()));
                        break;

                    // A number with a fraction to an integer, towards zero
                    case 0xA8 or 0xA9 or 0xAA or 0xAB or 0xAE or 0xAF or 0xB0 or 0xB1:
                        Push(Append((code & 1) == 0 ? Opcode.FPToSI : Opcode.FPToUI, code < 0xAC ? _typesOf.I32 : _typesOf.I64, Pop()));
                        break;

                    case 0xAC:
                        Push(Append(Opcode.SExt, _typesOf.I64, Pop()));
                        break;
                    case 0xAD:
                        Push(Append(Opcode.ZExt, _typesOf.I64, Pop()));
                        break;

                    // An integer to a number with a fraction
                    case 0xB2 or 0xB4 or 0xB7 or 0xB9:
                        Push(Append(Opcode.SIToFP, code < 0xB6 ? _typesOf.F32 : _typesOf.F64, Pop()));
                        break;
                    case 0xB3 or 0xB5 or 0xB8 or 0xBA:
                        Push(Append(Opcode.UIToFP, code < 0xB6 ? _typesOf.F32 : _typesOf.F64, Pop()));
                        break;

                    case 0xB6:
                        Push(Append(Opcode.FPTrunc, _typesOf.F32, Pop()));
                        break;
                    case 0xBB:
                        Push(Append(Opcode.FPExt, _typesOf.F64, Pop()));
                        break;

                    // The bits of a number as a number of the other kind
                    case 0xBC or 0xBD or 0xBE or 0xBF:
                        Push(Append(
                            Opcode.BitCast,
                            code switch { 0xBC => _typesOf.I32, 0xBD => _typesOf.I64, 0xBE => _typesOf.F32, _ => _typesOf.F64 },
                            Pop()));
                        break;

                    // The low bits of an integer, with their sign
                    case >= 0xC0 and <= 0xC4:
                    {
                        var value = Pop();
                        var low = code switch { 0xC0 or 0xC2 => _typesOf.I8, 0xC1 or 0xC3 => _typesOf.I16, _ => _typesOf.I32 };
                        Push(Append(Opcode.SExt, value.Type, Append(Opcode.Trunc, low, value)));
                        break;
                    }

                    case 0xFC:
                        TranslateExtended(operation.Extended);
                        break;

                    default:
                        throw new UntranslatedException($"the instruction 0x{code:x2} of WebAssembly: {NotTranslated}");
                }
            }

            private void TranslateExtended(int which)
            {
                switch (which)
                {
                    // A number with a fraction to the nearest integer the type has, and what is no number to zero
                    case <= 7:
                    {
                        var value = Pop();
                        var result = which < 4 ? _typesOf.I32 : _typesOf.I64;
                        Push(CallIntrinsic(
                            $"llvm.fpto{((which & 1) == 0 ? "si" : "ui")}.sat.{NameOf(result)}.{NameOf(value.Type)}", result, [value.Type], value));
                        break;
                    }

                    // A copy of bytes, which may be to where some of them are
                    case 10:
                    {
                        Value length = Pop(), source = Pop(), destination = Pop();
                        CallIntrinsic(
                            $"llvm.memmove.p0.p0.{NameOf(_typesOf.Address)}",
                            _typesOf.Void,
                            [_typesOf.Pointer, _typesOf.Pointer, _typesOf.Address, _typesOf.I1],
                            Append(Opcode.IntToPtr, _typesOf.Pointer, destination),
                            Append(Opcode.IntToPtr, _typesOf.Pointer, source),
                            length,
                            Integer(_typesOf.I1, 0));
                        break;
                    }

                    case 11:
                    {
                        Value length = Pop(), value = Pop(), destination = Pop();
                        CallIntrinsic(
                            $"llvm.memset.p0.{NameOf(_typesOf.Address)}",
                            _typesOf.Void,
                            [_typesOf.Pointer, _typesOf.I8, _typesOf.Address, _typesOf.I1],
                            Append(Opcode.IntToPtr, _typesOf.Pointer, destination),
                            Append(Opcode.Trunc, _typesOf.I8, value),
                            length,
                            Integer(_typesOf.I1, 0));
                        break;
                    }
                }
            }

            /// <summary>An operation on two integers, by its place among them: add, sub, mul, the divisions, the bitwise ones, the shifts.</summary>
            private Value IntegerOperation(int which, Value left, Value right)
            {
                var type = left.Type;
                switch (which)
                {
                    case 5 when !(right is ConstantInt divisor && divisor.Value != MinusOne(type)):
                    {
                        // The remainder of a division by -1 is zero for every number, the least one too, whose
                        // division by it the IR does not define: the remainder of the division by 1 is the same
                        var isMinusOne = Append(new ICmpInst
                        {
                            Type = _typesOf.I1,
                            Op = Opcode.ICmp,
                            Predicate = IntPredicate.Eq,
                            Operands = [right, Integer(type, MinusOne(type))],
                        });
                        right = Append(Opcode.Select, type, isMinusOne, Integer(type, 1), right);
                        break;
                    }

                    case 10 or 11 or 12:
                    {
                        // The count of a shift is taken modulo the width
                        ulong mask = (ulong)((IntType)type).Bits - 1;
                        right = right is ConstantInt count
                            ? Integer(type, (ulong)count.Value & mask)
                            : Append(Opcode.And, type, right, Integer(type, mask));
                        break;
                    }

                    case 13 or 14:
                        // A rotation is a shift of the number beside itself, whose count is taken modulo the width too
                        return CallIntrinsic($"llvm.{(which == 13 ? "fshl" : "fshr")}.{NameOf(type)}", type, [type, type, type], left, left, right);
                }

                return Append(
                    which switch
                    {
                        0 => Opcode.Add,
                        1 => Opcode.Sub,
                        2 => Opcode.Mul,
                        3 => Opcode.SDiv,
                        4 => Opcode.UDiv,
                        5 => Opcode.SRem,
                        6 => Opcode.URem,
                        7 => Opcode.And,
                        8 => Opcode.Or,
                        9 => Opcode.Xor,
                        10 => Opcode.Shl,
                        11 => Opcode.AShr,
                        _ => Opcode.LShr,
                    },
                    type,
                    left,
                    right);
            }

            /// <summary>An integer as wide as an address: the index of a call through the table is of 32 bits whatever addresses are.</summary>
            private Value AsAddress(Value value) => value.Type == _typesOf.Address
                ? value
                : Append(((IntType)value.Type).Bits > _typesOf.Address.Bits ? Opcode.Trunc : Opcode.ZExt, _typesOf.Address, value);

            /// <summary>The address of an access to memory: the operand on the stack and the instruction's offset.</summary>
            private Value Address(Operation operation)
            {
                Value address = Pop();
                Value? displacement = operation.Relocation is { } known
                    ? _owner.RelocatedConstant(known, _typesOf.Address)
                    : operation.Operand != 0 ? Integer(_typesOf.Address, (ulong)operation.Operand & _typesOf.AddressMask) : null;
                return displacement is null ? address : Append(Opcode.Add, _typesOf.Address, address, displacement);
            }
        }
    }
}
