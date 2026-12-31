using Rilica.IR;

namespace Rilica.Compiler;

/// <content>
/// Sums of all elements of a vector that are added up as numbers: what LLVM makes of the rows of a block of pixels, where the loop over the
/// 4, 8 or 16 of a row is one vector, and that over the rows is unrolled. The rows are added up in one vector, and its elements in the end.
/// </content>
internal sealed partial class ElementSums
{
    /// <summary>
    /// The end of the names of sums of 16 bits, of which there are eight: of how far bytes are from others. Which of them has a difference is up
    /// to the processor: <c>uabal</c> has one for each byte, and <c>psadbw</c> one for eight.
    /// </summary>
    internal const string To16 = ".16";

    /// <summary>What adds up the sums of 16 bits, and the end of the name for all differences as one number.</summary>
    internal const string AllOfSums = VectorIdioms.Prefix + "sum.all", All = ".all";

    /// <summary>What these names have in them where only the lower eight bytes of the two vectors are taken, or four.</summary>
    internal const string Of8 = ".of8", Of4 = ".of4";

    /// <summary>How many times bytes are added to sums of 16 bits. Eight differences are at most 2,040, which can all be in one sum.</summary>
    private const int MostInShortSums = 32;

    /// <summary>Whether an instruction adds up four numbers that may be differences between bytes. (As numbers of 32 bits they fit in a vector.)</summary>
    private static bool IsSumOfFour(Instruction instruction) =>
        instruction is CallInst { Operands: [Instruction { Op: Opcode.ZExt or Opcode.SExt, Type: VectorType { Element: IntType { Bits: 32 }, Count: 4 } }], IntrinsicName: { } name } && FunctionCompiler.BaseName(name) == Reduction;

    private void AddUpRows()
    {
        var rows = Instructions.OfType<CallInst>()
            .Where(call => call.Type is IntType { Bits: 32 } && (IsSumOfAll(call) ? AddendOf(call.Operands[0], null) is not null : IsSumOfFour(call) && DifferencesOf(call) == 4)).ToList();
        if (rows.Count == 0)
        {
            return;
        }

        // What takes a number, or null where more than one does
        var takers = new Dictionary<Value, Instruction?>(ReferenceEqualityComparer.Instance);
        foreach (var instruction in Instructions)
        {
            foreach (var operand in instruction.Operands)
            {
                if (operand is Instruction { Type: IntType { Bits: 32 }, Op: Opcode.Add or Opcode.Call })
                {
                    takers[operand] = takers.ContainsKey(operand) ? null : instruction;
                }
            }
        }

        // The rows that are added to each other, by the last addition
        var rowsOf = new Dictionary<Instruction, List<CallInst>>(ReferenceEqualityComparer.Instance);
        var lastOf = new Dictionary<Instruction, Instruction?>(ReferenceEqualityComparer.Instance);
        foreach (var row in rows)
        {
            if (LastOf(row) is { } last)
            {
                (rowsOf.TryGetValue(last, out var others) ? others : rowsOf[last] = []).Add(row);
            }
        }

        foreach (var (last, parts) in rowsOf)
        {
            var together = new HashSet<Value>(ReferenceEqualityComparer.Instance);
            var totals = new List<Instruction>();
            var numbers = new List<Value>();
            foreach (var kind in parts.GroupBy(DifferencesOf))
            {
                foreach (var some in kind.Chunk(kind.Key == 0 ? int.MaxValue : MostInShortSums * 16 / Math.Max(16, kind.Key)))
                {
                    if (some.Length > 1 || kind.Key > 16)
                    {
                        numbers.Add(TotalOf(some, kind.Key, totals));
                        together.UnionWith(some);
                    }
                    else if (kind.Key != 0)
                    {
                        var code = _made[some[0]] = [];
                        var bytes = AddendOf(some[0].Operands[0], code)!.Of;
                        _results[some[0]] = Call(code, Differences + PartNameOf(kind.Key) + All, (VectorType)bytes[0].Type, some[0].Type, bytes);
                    }
                }
            }

            if (together.Count > 0)
            {
                Finish(last, together, numbers, totals);
            }
        }

        // Whether a number is only there to be added to others in its block
        bool IsPart(Instruction number) => takers.GetValueOrDefault(number) is { Op: Opcode.Add } taker && taker.Parent == number.Parent;

        // The last of the additions that a number is a part of; null where there is none, as they go round (where nothing leads to)
        Instruction? LastOf(Instruction number)
        {
            var way = new List<Instruction>();
            Instruction? last = number, known;
            while (!lastOf.TryGetValue(last, out known))
            {
                way.Add(last);
                lastOf[last] = null;
                if (!IsPart(last))
                {
                    known = last;
                    break;
                }

                last = takers[last]!;
            }

            way.ForEach(each => lastOf[each] = known);
            return known;
        }

        // Adds whatever else is added to the totals of the rows, in the place of the last addition
        void Finish(Instruction last, HashSet<Value> together, List<Value> numbers, List<Instruction> code)
        {
            var open = new Stack<Value>([last]);
            while (open.TryPop(out var value))
            {
                if (value is Instruction { Op: Opcode.Add } addition && (value == last || (addition.Parent == last.Parent && IsPart(addition))))
                {
                    // (nothing takes one before the last any more)
                    _made[addition] = [];
                    _results[addition] = new ConstantInt { Type = addition.Type, Value = 0 };
                    Array.ForEach(addition.Operands, open.Push);
                }
                else if (!together.Contains(value))
                {
                    numbers.Add(value);
                }
            }

            _results[last] = numbers.Aggregate((left, right) => Append(code, new Instruction { Type = last.Type, Op = Opcode.Add, Operands = [left, right] }));
            _made[last].AddRange(code);
        }
    }

    /// <summary>How many differences between bytes a row adds up, or 0 for anything else, and for more than sums of 16 bits hold.</summary>
    private int DifferencesOf(CallInst row) =>
        row.Operands[0].Type is VectorType { Count: <= 16 * MostInShortSums and var count } && AddendOf(row.Operands[0], null) is { Name: Differences } ? count : 0;

    private static string PartNameOf(int differences) => differences switch { 4 => Of4, 8 => Of8, _ => "" };

    /// <summary>Adds up rows, each where its own sum was, and gives the sum of all, which other code computes.</summary>
    /// <param name="differences">How many differences each has, or 0 where they add up something else.</param>
    private Value TotalOf(CallInst[] rows, int differences, List<Instruction> total)
    {
        Value? sums = null;
        var shorts = Aggregates.VectorOf(FunctionLowering.IntegerOf(16), 8);
        foreach (var row in rows)
        {
            var code = _made[row] = [];
            _results[row] = new ConstantInt { Type = row.Type, Value = 0 };
            if (differences == 0)
            {
                sums = AddedTo([sums], row.Operands[0], code)[0];
                continue;
            }

            string name = Differences + PartNameOf(differences) + To16;
            var bytes = AddendOf(row.Operands[0], code)!.Of;
            for (int from = 0; from < differences; from += 16)
            {
                var parts = Array.ConvertAll(bytes, vector => PartOf(vector, from, Math.Min(differences, 16), code));
                sums = sums is null ? Call(code, name, shorts, parts) : Call(code, name + Added, shorts, [sums, .. parts]);
            }
        }

        return Call(total, differences == 0 ? Reduction : AllOfSums + PartNameOf(differences), (VectorType)sums!.Type, rows[0].Type, [sums]);
    }
}
