using Rilica.IR;
using static Rilica.Compiler.WordArithmetic;

namespace Rilica.Compiler;

/// <summary>Computes integers of 128 bits as two of 64, before a function is compiled.</summary>
/// <remarks>
/// <para>The runtime has a type for them (<see cref="UInt128"/>), a structure whose operators are methods. The JIT compiles each
/// of them into the code that uses it as long as it finds that worth it, and it stops doing so in a function that has many:
/// the products of two numbers of 255 bits, as curves for signatures have them (libsodium), are 25 products of 64 bits with
/// their sums, and most of the operators in it were calls. Here a sum is two sums and a comparison, a shift by a known number is
/// two or three shifts of a word, and the word above a number that was made wider is no word at all.</para>
/// <para>A value stays whole where it is an argument, a result, or what something takes that is not computed here: a division,
/// a number of floating point, an atomic operation, an intrinsic. It is put together where that is, and taken apart where such
/// a value comes from.</para>
/// </remarks>
internal sealed class IntegersOfTwoWords
{
    /// <summary>The product of two words as two, a pair with the lower one first; and an integer of its lower and its higher word.</summary>
    internal const string UnsignedProduct = "rilica.words.product.unsigned", SignedProduct = "rilica.words.product.signed", Joined = "rilica.words.joined";

    private static readonly IntType s_whole = FunctionLowering.IntegerOf(128), s_byte = FunctionLowering.IntegerOf(8);

    private readonly Function _function;
    private readonly PointerType _pointer;
    private readonly Dictionary<Value, Value[]> _words = new(ReferenceEqualityComparer.Instance);

    // What stands for an instruction whose value is no such integer, but is computed of one
    private readonly Dictionary<Value, Value> _replaced = new(ReferenceEqualityComparer.Instance);

    // Of a value that stays whole, what takes it apart: after the instruction that computes it, or at the function's start
    private readonly Dictionary<Value, List<Instruction>> _takenApart = new(ReferenceEqualityComparer.Instance);

    // What a word is the sign of, in all bits
    private readonly Dictionary<Value, Value> _signs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Value, Value> _joined = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Instruction> _made = new(ReferenceEqualityComparer.Instance);

    private IntegersOfTwoWords(Function function)
    {
        _function = function;
        _pointer = function.Parent.PointerType;
    }

    public static void Run(Function function)
    {
        if (function.Blocks.Any(static block => block.Instructions.Any(static i => IsComputedHere(i))))
        {
            new IntegersOfTwoWords(function).Run();
        }
    }

    private static bool IsWhole(IRType type) => type is IntType { Bits: 128 };

    /// <summary>Whether an instruction's value is two words after this.</summary>
    private static bool IsInWords(Instruction instruction) => IsWhole(instruction.Type) && instruction switch
    {
        LoadInst load => load is { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic },
        CallInst => IsLeastOrGreatest(instruction),
        _ => instruction.Op is Opcode.Add or Opcode.Sub or Opcode.Mul or (>= Opcode.Shl and <= Opcode.Xor) or Opcode.ZExt or Opcode.SExt
            or Opcode.Select or Opcode.Freeze or Opcode.Phi,
    };

    private static bool IsLeastOrGreatest(Instruction instruction) =>
        instruction is CallInst { IntrinsicName: { } name } && FunctionCompiler.BaseName(name) is "umin" or "umax" or "smin" or "smax";

    private static bool IsComputedHere(Instruction instruction) => IsInWords(instruction) || instruction switch
    {
        ICmpInst or { Op: Opcode.Trunc, Type: IntType { Bits: <= 64 } } => IsWhole(instruction.Operands[0].Type),
        StoreInst store => IsWhole(store.Operands[0].Type) && store is { IsVolatile: false, Ordering: AtomicOrdering.NotAtomic },
        _ => false,
    };

    private void Run()
    {
        var phis = new List<PhiInst>();
        foreach (var block in InOrder())
        {
            // (a value that is put together is so for one block: another may not be reached from there)
            _joined.Clear();
            var code = new List<Instruction>(block.Instructions.Count);
            foreach (var instruction in block.Instructions)
            {
                int before = code.Count;
                if (IsComputedHere(instruction))
                {
                    Compute(instruction, code);
                    if (instruction is PhiInst phi)
                    {
                        phis.Add(phi);
                    }

                    // (a word of a load that nothing takes is not read; a store is there for its effect)
                    _made.UnionWith(code.Skip(before).Where(static made => made is not StoreInst));
                    continue;
                }

                if (Array.Exists(instruction.Operands, operand => _words.ContainsKey(operand) && !_takenApart.ContainsKey(operand)))
                {
                    instruction.Operands = [.. instruction.Operands.Select(operand => Whole(operand, instruction, code))];
                    _made.UnionWith(code.Skip(before));
                }

                code.Add(instruction);
            }

            block.Instructions.Clear();
            block.Instructions.AddRange(code);
        }

        foreach (var phi in phis)
        {
            Value[][] incoming = [.. phi.Operands.Select(WordsOf)];
            for (int i = 0; i < 2; i++)
            {
                ((Instruction)_words[phi][i]).Operands = [.. incoming.Select(words => words[i])];
            }
        }

        foreach (var instruction in Instructions)
        {
            if (Array.Exists(instruction.Operands, _replaced.ContainsKey))
            {
                instruction.Operands = Array.ConvertAll(instruction.Operands, Now);
            }
        }

        foreach (var (value, code) in _takenApart)
        {
            // (An argument's words come before an array whose size may be computed of them)
            var (block, at) = value is Instruction { Parent: var parent } instruction
                ? (parent, parent.Instructions.IndexOf(instruction) + 1)
                : (_function.Blocks[0], _function.Blocks[0].Instructions.FindIndex(static i => i is not AllocaInst { Operands: [ConstantInt] }));
            code.ForEach(made => (made.Parent, _) = (block, _made.Add(made)));
            block.Instructions.InsertRange(at, code);
        }

        DropUnused();
    }

    private IEnumerable<Instruction> Instructions => _function.Blocks.SelectMany(static block => block.Instructions);

    /// <summary>The blocks, each after all that every way to it leads through, and in the end those that nothing leads to.</summary>
    private IEnumerable<BasicBlock> InOrder() => [.. new Dominators(_function).Order.Select(block => _function.Blocks[block]).Union(_function.Blocks)];

    private Value Now(Value value)
    {
        while (_replaced.TryGetValue(value, out var now))
        {
            value = now;
        }

        return value;
    }

    // ---- A value and its words ----

    private Value[] WordsOf(Value value)
    {
        if (_words.TryGetValue(value, out var words))
        {
            return words;
        }

        switch (value)
        {
            case ConstantInt constant:
                return [Word((ulong)constant.Value), Word((ulong)(constant.Value >> 64))];

            case ConstantZero:
                return [Word(0), Word(0)];

            case ConstantUndef undef:
                return [new ConstantUndef { Type = WordArithmetic.Type, IsPoison = undef.IsPoison }, new ConstantUndef { Type = WordArithmetic.Type, IsPoison = undef.IsPoison }];

            // (in a block that nothing leads to, where a value may be computed after what takes it)
            case Instruction instruction when IsInWords(instruction):
                return [Word(0), Word(0)];
        }

        var high = new Instruction { Type = s_whole, Op = Opcode.LShr, Operands = [value, new ConstantInt { Type = s_whole, Value = 64 }] };
        List<Instruction> code =
        [
            new() { Type = WordArithmetic.Type, Op = Opcode.Trunc, Operands = [value] },
            high,
            new() { Type = WordArithmetic.Type, Op = Opcode.Trunc, Operands = [high] },
        ];
        code.ForEach(made => made.Location = (value as Instruction)?.Location);
        _takenApart[value] = code;
        return _words[value] = [code[0], code[2]];
    }

    /// <summary>The integer that is two words here, in one again.</summary>
    private Value Whole(Value value, Instruction at, List<Instruction> code)
    {
        if (!_words.TryGetValue(value, out var words) || _takenApart.ContainsKey(value))
        {
            return value;
        }

        if (words is [ConstantInt low, ConstantInt high])
        {
            return new ConstantInt { Type = s_whole, Value = new UInt128(high.ZExtValue, low.ZExtValue) };
        }

        if (!_joined.TryGetValue(value, out var whole))
        {
            whole = _joined[value] = Intrinsic(code, at, Joined, s_whole, words);
        }

        return whole;
    }

    private CallInst Intrinsic(List<Instruction> code, Instruction at, string name, IRType type, Value[] operands)
    {
        var signature = new FunctionType { Return = type, Params = [.. operands.Select(static o => o.Type)] };
        return FunctionLowering.Append(code, at, new CallInst
        {
            Type = type,
            Op = Opcode.Call,
            FunctionType = signature,
            Callee = new Function { Type = _pointer, Name = "llvm." + name, FunctionType = signature, Linkage = Linkage.External },
            Operands = operands,
        });
    }

    // ---- What is computed ----

    private void Compute(Instruction instruction, List<Instruction> code)
    {
        switch (instruction)
        {
            case { Op: Opcode.Trunc }:
                _replaced[instruction] = Resize(code, instruction, WordsOf(instruction.Operands[0])[0], (IntType)instruction.Type, isSigned: false);
                break;

            case ICmpInst compare:
                _replaced[instruction] = Comparison(code, compare, compare.Predicate, WordsOf(compare.Operands[0]), WordsOf(compare.Operands[1]));
                break;

            case StoreInst store:
            {
                var words = WordsOf(store.Operands[0]);
                for (int i = 0; i < 2; i++)
                {
                    FunctionLowering.Append(code, store, new StoreInst
                    {
                        Type = store.Type,
                        Op = Opcode.Store,
                        Align = i == 0 ? store.Align : Math.Min(store.Align, 8),
                        Operands = [words[i], WordAt(store, store.Operands[1], i, code)],
                    });
                }

                break;
            }

            default:
                _words[instruction] = ComputeWords(instruction, code);
                break;
        }
    }

    private GetElementPtrInst Behind(Instruction at, Value address, List<Instruction> code) => FunctionLowering.Append(code, at, new GetElementPtrInst
    {
        Type = _pointer,
        Op = Opcode.GetElementPtr,
        SourceElementType = s_byte,
        IsInBounds = true,
        Operands = [address, Word(8)],
    });

    private Value WordAt(Instruction at, Value address, int index, List<Instruction> code) => index == 0 ? address : Behind(at, address, code);

    private Value[] ComputeWords(Instruction instruction, List<Instruction> code)
    {
        switch (instruction)
        {
            case PhiInst phi:
                return [.. Enumerable.Range(0, 2).Select(_ => FunctionLowering.Append(
                    code, phi, new PhiInst { Type = WordArithmetic.Type, Op = Opcode.Phi, IncomingBlocks = phi.IncomingBlocks }))];

            case LoadInst load:
                return [.. Enumerable.Range(0, 2).Select(i => FunctionLowering.Append(code, load, new LoadInst
                {
                    Type = WordArithmetic.Type,
                    Op = Opcode.Load,
                    Align = i == 0 ? load.Align : Math.Min(load.Align, 8),
                    Operands = [WordAt(load, load.Operands[0], i, code)],
                }))];

            case { Op: Opcode.ZExt or Opcode.SExt }:
                return Extended(instruction, instruction.Operands[0], code);

            case { Op: Opcode.Freeze }:
                return [.. WordsOf(instruction.Operands[0]).Select(word => word is ConstantInt
                    ? word
                    : FunctionLowering.Append(code, instruction, new Instruction { Type = word.Type, Op = Opcode.Freeze, Operands = [word] }))];

            case { Op: Opcode.Select }:
                return Chosen(instruction.Operands[0], WordsOf(instruction.Operands[1]), WordsOf(instruction.Operands[2]));
        }

        Value[] first = WordsOf(instruction.Operands[0]), second = WordsOf(instruction.Operands[1]);
        switch (instruction)
        {
            case CallInst call:
            {
                string name = FunctionCompiler.BaseName(call.IntrinsicName!);
                bool isSigned = name[0] == 's', isLeast = name.EndsWith("min", StringComparison.Ordinal);
                var predicate = (isSigned, isLeast) switch
                {
                    (true, true) => IntPredicate.Slt,
                    (true, false) => IntPredicate.Sgt,
                    (false, true) => IntPredicate.Ult,
                    _ => IntPredicate.Ugt,
                };
                return Chosen(Comparison(code, instruction, predicate, first, second), first, second);
            }

            case { Op: Opcode.And or Opcode.Or or Opcode.Xor }:
                return [Do(code, instruction, instruction.Op, first[0], second[0]), Do(code, instruction, instruction.Op, first[1], second[1])];

            case { Op: Opcode.Add or Opcode.Sub }:
                return Sum(code, instruction, instruction.Op, first, second);

            case { Op: Opcode.Mul }:
                return Product(instruction, first, second, code);

            default:
                return second[0] is ConstantInt { ZExtValue: >= 128 }
                    ? WordsOf(new ConstantUndef { Type = s_whole, IsPoison = true })
                    : Shift(code, instruction, instruction.Op, first, second[0]);
        }

        Value[] Chosen(Value condition, Value[] whenTrue, Value[] whenFalse) =>
            [Choose(code, instruction, condition, whenTrue[0], whenFalse[0]), Choose(code, instruction, condition, whenTrue[1], whenFalse[1])];
    }

    /// <summary>The words of a number of fewer bits.</summary>
    private Value[] Extended(Instruction instruction, Value number, List<Instruction> code)
    {
        bool isSigned = instruction.Op == Opcode.SExt;
        Value low, high;
        if (number.Type.IntegerBits <= 64)
        {
            low = Resize(code, instruction, number, WordArithmetic.Type, isSigned);
            high = isSigned ? SignOf(code, instruction, low) : Word(0);
            if (isSigned)
            {
                _signs[high] = low;
            }

            return [low, high];
        }

        // (one of 65 to 127 bits is held as one of 128)
        var above = FunctionLowering.Append(code, instruction, new Instruction
        {
            Type = number.Type,
            Op = isSigned ? Opcode.AShr : Opcode.LShr,
            Operands = [number, new ConstantInt { Type = number.Type, Value = 64 }],
        });
        return [Resize(code, instruction, number, WordArithmetic.Type, isSigned: false), Resize(code, instruction, above, WordArithmetic.Type, isSigned: false)];
    }

    /// <summary>
    /// A product: that of the lower words is whole, and of the others only their lower halves are in it. Of two numbers
    /// that were made wider with their sign it is one product as well.
    /// </summary>
    private Value[] Product(Instruction instruction, Value[] first, Value[] second, List<Instruction> code)
    {
        bool isSigned = IsSignOf(first) && IsSignOf(second) && !(IsZero(first[1]) && IsZero(second[1]));
        if (IsZero(first[0]) || IsZero(second[0]))
        {
            return [Word(0), WithUpper(Word(0))];
        }

        var pair = Intrinsic(code, instruction, isSigned ? SignedProduct : UnsignedProduct, s_pair, [first[0], second[0]]);
        Value low = Part(0), high = Part(1);
        return [low, isSigned ? high : WithUpper(high)];

        ExtractValueInst Part(int index) => FunctionLowering.Append(
            code, instruction, new ExtractValueInst { Type = WordArithmetic.Type, Op = Opcode.ExtractValue, Indices = [index], Operands = [pair] });

        Value WithUpper(Value sum) => Do(
            code, instruction, Opcode.Add,
            Do(code, instruction, Opcode.Add, sum, Do(code, instruction, Opcode.Mul, first[0], second[1])),
            Do(code, instruction, Opcode.Mul, first[1], second[0]));
    }

    private static readonly StructType s_pair = PairOf(WordArithmetic.Type);

    private static StructType PairOf(IntType word) => new()
    {
        Elements = [word, word],
        Offsets = [0, 8],
        Size = 16,
        StoreSize = 16,
        Align = 8,
    };

    private static bool IsZero(Value word) => word is ConstantInt { ZExtValue: 0 };

    /// <summary>Whether the higher word is no more than the sign of the lower one.</summary>
    private bool IsSignOf(Value[] words) => words is [ConstantInt low, ConstantInt high]
        ? high.SExtValue == low.SExtValue >> 63
        : _signs.TryGetValue(words[1], out var of) && of == words[0];

    // ---- What is not used ----

    /// <summary>Takes out what was made here for a value that nothing takes: LLVM leaves none, and a word may be none's.</summary>
    private void DropUnused()
    {
        var used = new HashSet<Instruction>(ReferenceEqualityComparer.Instance);
        var open = new Stack<Instruction>(Instructions.Where(instruction => !_made.Contains(instruction)));
        while (open.TryPop(out var user))
        {
            foreach (var operand in user.Operands)
            {
                if (operand is Instruction made && _made.Contains(made) && used.Add(made))
                {
                    open.Push(made);
                }
            }
        }

        foreach (var block in _function.Blocks)
        {
            block.Instructions.RemoveAll(instruction => _made.Contains(instruction) && !used.Contains(instruction));
        }
    }
}
