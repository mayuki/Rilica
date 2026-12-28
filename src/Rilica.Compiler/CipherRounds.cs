using Rilica.IR;

namespace Rilica.Compiler;

/// <summary>
/// Gives x64 the rounds of AES as its instructions have them. AArch64 adds the key at the start of a round and x64 at its
/// end, so that a round by itself takes an instruction for the key, one for the round, and a zero for the key that the
/// round adds. Where another round follows, the key of that one is what the round can add; where something else is added to the
/// result, it is that.
/// </summary>
/// <remarks>
/// What goes from one round to the next is the state with the key of the next one added on x64, and the state alone elsewhere: the
/// methods of the runtime know which (<c>AesKeyed</c> and those that take what it gives). For Arm64 they are the same
/// instructions as before. A round stays where it is if the key of the next one is there already, and otherwise goes to where
/// the next one is.
/// </remarks>
internal sealed class CipherRounds : FunctionRewriting
{
    /// <summary>The state before the first of the rounds.</summary>
    internal const string Keyed = FusedOperations.Cipher + "aes.keyed";

    /// <summary>The ends of the names of a round: before another, before something that is added, and the last one.</summary>
    internal const string ToNext = ".next", ToAdded = ".add", ToEnd = ".end";

    /// <summary>
    /// A round: the name of what it is without this pass; the state that it takes, or the round that this comes from; and what
    /// comes after it, which is another round or a sum that takes something else as well.
    /// </summary>
    private sealed class Round(string name, Value state, Value key)
    {
        public string Name => name;

        public Value State => state;

        public Value Key => key;

        public Round? Previous { get; set; }

        public Round? Next { get; set; }

        public Instruction? Sum { get; set; }

        public Value? Added { get; set; }

        /// <summary>What <see cref="Keyed"/> says, once it is there, and what comes out in the end.</summary>
        public CallInst? Before { get; set; }

        public CallInst? After { get; set; }
    }

    private readonly Dictionary<Value, int> _uses = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, int> _places = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, Round> _rounds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Instruction, Round> _sums = new(ReferenceEqualityComparer.Instance);

    private CipherRounds(Function function) : base(function)
    {
        foreach (var instruction in Instructions)
        {
            _places.Add(instruction, _places.Count);
            foreach (var operand in instruction.Operands)
            {
                _uses[operand] = _uses.GetValueOrDefault(operand) + 1;
            }
        }
    }

    public static void Run(Function function)
    {
        // (few functions have any)
        if (function.Blocks.Any(static block => block.Instructions.Any(static i => NameOf(i) is not null)))
        {
            var rounds = new CipherRounds(function);
            rounds.Find();
            rounds.ReplaceEach(rounds.Replace);
        }
    }

    /// <summary>The name of a round of AES, or null.</summary>
    private static string? NameOf(Instruction instruction) =>
        instruction is CallInst { IntrinsicName: { } name } && FunctionCompiler.BaseName(name) is var round &&
        round is FusedOperations.AesEncryptLast or FusedOperations.AesDecryptLast or FusedOperations.AesEncrypt or FusedOperations.AesDecrypt
            ? round
            : null;

    private void Find()
    {
        foreach (var instruction in Instructions)
        {
            if (NameOf(instruction) is { } name)
            {
                // (the state and the key are added to each other: which is which only tells where the round before is)
                Value state = instruction.Operands[0], key = instruction.Operands[1];
                var previous = Before(state, instruction, name);
                if (previous is null && Before(key, instruction, name) is { } other)
                {
                    (state, key, previous) = (key, state, other);
                }

                var round = new Round(name, state, key) { Previous = previous };
                if (previous is not null)
                {
                    previous.Next = round;
                    DropCasts(state);
                }

                _rounds.Add(instruction, round);
            }
            else if (instruction is { Op: Opcode.Xor, Type: VectorType { Size: 16 }, Operands: [var left, var right] })
            {
                if (RoundOf(left, instruction) is { } first)
                {
                    (first.Sum, first.Added) = (instruction, right);
                    _sums.Add(instruction, first);
                    DropCasts(left);
                }
                else if (RoundOf(right, instruction) is { } second)
                {
                    (second.Sum, second.Added) = (instruction, left);
                    _sums.Add(instruction, second);
                    DropCasts(right);
                }
            }
        }

        Round? Before(Value state, Instruction round, string name) =>
            RoundOf(state, round) is { Name: FusedOperations.AesEncrypt or FusedOperations.AesDecrypt } previous && name.StartsWith(FusedOperations.LastOf(previous.Name), StringComparison.Ordinal)
                ? previous
                : null;
    }

    /// <summary>The round in the same block that a value comes from, if nothing else takes what it gives.</summary>
    private Round? RoundOf(Value value, Instruction user)
    {
        while (value is Instruction { Op: Opcode.BitCast } cast && _uses[cast] == 1)
        {
            value = cast.Operands[0];
        }

        return value is Instruction round && round.Parent == user.Parent && _uses[round] == 1 ? _rounds.GetValueOrDefault(round) : null;
    }

    /// <summary>
    /// Takes out the casts between a round and what takes it, whatever type they go through: the round may go to where that is,
    /// which is behind them.
    /// </summary>
    private void DropCasts(Value value)
    {
        for (; value is Instruction { Op: Opcode.BitCast } cast; value = cast.Operands[0])
        {
            Drop(cast);
        }
    }

    private Value? Replace(Instruction instruction, List<Instruction> code)
    {
        if (_sums.TryGetValue(instruction, out var summed))
        {
            return As(instruction.Type, summed.After ??= Call(code, summed.Name + ToAdded, s_bytes, summed.Before!, summed.Key, As(s_bytes, summed.Added!)));
        }

        if (!_rounds.TryGetValue(instruction, out var round) || round is { Previous: null, Next: null, Sum: null })
        {
            return null;
        }

        round.Before ??= round.Previous is { } previous ? WithNext(previous) : Call(code, Keyed, s_bytes, round.State, round.Key);
        switch (round)
        {
            case { Next: { } next } when IsThere(next.Key):
                return next.Before = WithNext(round);

            case { Sum: not null, Added: { } added } when IsThere(added):
                return round.After = Call(code, round.Name + ToAdded, s_bytes, round.Before, round.Key, As(s_bytes, added));

            case { Next: null, Sum: null }:
                return Call(code, round.Name + ToEnd, s_bytes, round.Before, round.Key);

            default:
                // (it is done where the other is)
                Drop(instruction);
                return null;
        }

        CallInst WithNext(Round one) => Call(code, one.Name + ToNext, s_bytes, one.Before!, one.Key, one.Next!.Key);

        // What another block computes for this one is there before all of it
        bool IsThere(Value value) => value is not Instruction made || made.Parent != instruction.Parent || _places[made] < _places[instruction];

        Value As(IRType type, Value value) => value.Type is VectorType from && type is VectorType to && (from.Count, FunctionCompiler.ElementBits(from.Element)) == (to.Count, FunctionCompiler.ElementBits(to.Element))
            ? value
            : Append(code, new Instruction { Type = type, Op = Opcode.BitCast, Operands = [Now(value)] });
    }

    private static readonly VectorType s_bytes = Aggregates.VectorOf(FunctionLowering.IntegerOf(8), 16);
}
