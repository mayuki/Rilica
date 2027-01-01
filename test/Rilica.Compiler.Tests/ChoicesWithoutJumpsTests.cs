using System.Numerics;
using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Choices in loops that are computed without a jump (<c>ChoicesWithoutJumps</c>): that they are, that the others stay, and that
/// each gives what the IR says for numbers at the ends of their ranges.
/// </summary>
public unsafe class ChoicesWithoutJumpsTests
{
    private static readonly int[] s_numbers = [0, 1, 2, 5, 100, 127, 128, 255, 256, 32767, 32768, 65535, 65536, int.MaxValue - 1, int.MaxValue, int.MinValue, int.MinValue + 1, -65536, -32768, -100, -2, -1];

    private static readonly string[] s_predicates = ["ult", "ule", "ugt", "uge", "slt", "sle", "sgt", "sge", "eq", "ne"];

    private static CompiledProgram Build(string functions, AddressModel model = AddressModel.Host) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            """ + functions), "choices.ll")],
        new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });

    /// <summary>A function that goes over pairs of numbers, computes a value of each pair, and writes that to a third array.</summary>
    /// <param name="turn">What a turn computes of <c>%a</c> and <c>%b</c>, with <c>%x</c> and <c>%y</c> that do not change: <c>%v</c>.</param>
    private static string Loop(string turn, string type = "i64", string number = "i32") => $$"""
        declare i32 @llvm.abs.i32(i32, i1)
        declare i64 @llvm.abs.i64(i64, i1)
        declare i32 @llvm.umin.i32(i32, i32)
        define void @run(ptr %as, ptr %bs, ptr %to, i64 %n, i64 %xi, i64 %yi) {
        entry:
          %x = inttoptr i64 %xi to ptr
          %y = inttoptr i64 %yi to ptr
          br label %loop
        loop:
          %i = phi i64 [ 0, %entry ], [ %j, %loop ]
          %pa = getelementptr {{number}}, ptr %as, i64 %i
          %pb = getelementptr {{number}}, ptr %bs, i64 %i
          %pv = getelementptr i64, ptr %to, i64 %i
          %a = load {{number}}, ptr %pa
          %b = load {{number}}, ptr %pb
        {{turn}}
          store {{type}} %v, ptr %pv
          %j = add i64 %i, 1
          %again = icmp ult i64 %j, %n
          br i1 %again, label %loop, label %done
        done:
          ret void
        }
        """;

    private static long[] Run<T>(CompiledProgram program, T[] left, T[] right, long x = 0, long y = 0) where T : unmanaged
    {
        var result = new long[left.Length];
        fixed (T* a = left, b = right)
        fixed (long* to = result)
        {
            program.Call("run", (nint)a, (nint)b, (nint)to, (long)left.Length, x, y);
        }

        return result;
    }

    /// <summary>How many jumps a function has beside the one of its loop.</summary>
    private static int Jumps(CompiledProgram program) => MethodCode.Of(program, "run").Count(static code => code.FlowControl is FlowControl.Cond_Branch) - 1;

    /// <summary>How many conditions there are as numbers. x64 has those from 8 bits of a register, and waits for what that held in the turn before.</summary>
    private static int ConditionsAsNumbers(CompiledProgram program) =>
        MethodCode.Of(program, "run").Count(static code => code == OpCodes.Ceq || code == OpCodes.Clt || code == OpCodes.Clt_Un || code == OpCodes.Cgt || code == OpCodes.Cgt_Un);

    private static (int[] Left, int[] Right) Pairs() =>
        ([.. s_numbers.SelectMany(static a => s_numbers.Select(_ => a))], [.. s_numbers.SelectMany(static _ => s_numbers)]);

    private static bool Holds(string predicate, long left, long right, int bits)
    {
        (long, ulong) Of(long number) => bits switch
        {
            8 => ((sbyte)number, (byte)number),
            16 => ((short)number, (ushort)number),
            32 => ((int)number, (uint)number),
            _ => (number, (ulong)number),
        };
        var ((a, ua), (b, ub)) = (Of(left), Of(right));
        return predicate switch
        {
            "ult" => ua < ub, "ule" => ua <= ub, "ugt" => ua > ub, "uge" => ua >= ub,
            "slt" => a < b, "sle" => a <= b, "sgt" => a > b, "sge" => a >= b,
            "eq" => a == b, _ => a != b,
        };
    }

    public static TheoryData<string, int> Conditions
    {
        get
        {
            var data = new TheoryData<string, int>();
            foreach (string predicate in s_predicates)
            {
                foreach (int bits in (int[])[8, 16, 32, 64])
                {
                    data.Add(predicate, bits);
                }
            }

            return data;
        }
    }

    /// <summary>A number or 0, 0 or a number, and one of two constants, of 64 and of 32 bits.</summary>
    [Theory]
    [MemberData(nameof(Conditions))]
    public void NumbersAreChosenByAnyCondition(string predicate, int bits)
    {
        string narrow = bits switch { 32 => "%l = add i32 %a, 0\n%r = add i32 %b, 0", 64 => "%l = sext i32 %a to i64\n%r = sext i32 %b to i64", _ => $"%l = trunc i32 %a to i{bits}\n%r = trunc i32 %b to i{bits}" };
        (string Choice, Func<bool, int, long> Value)[] kinds =
        [
            ("%w = sext i32 %b to i64\n%v = select i1 %c, i64 %w, i64 0", static (holds, b) => holds ? b : 0),
            ("%w = sext i32 %b to i64\n%v = select i1 %c, i64 0, i64 %w", static (holds, b) => holds ? 0 : b),
            ("%v = select i1 %c, i64 -7, i64 9000000000", static (holds, _) => holds ? -7 : 9000000000),
            ("%s = select i1 %c, i32 %b, i32 0\n%v = sext i32 %s to i64", static (holds, b) => holds ? b : 0),
            ("%s = select i1 %c, i32 0, i32 %b\n%v = zext i32 %s to i64", static (holds, b) => holds ? 0 : (uint)b),
            ("%s = select i1 %c, i32 2147483647, i32 -5\n%v = sext i32 %s to i64", static (holds, _) => holds ? int.MaxValue : -5),
        ];
        var (left, right) = Pairs();
        foreach (var (choice, value) in kinds)
        {
            using var program = Build(Loop($"{narrow}\n%c = icmp {predicate} i{bits} %l, %r\n{choice}"));
            Assert.Equal(0, Jumps(program));
            Assert.True(bits == 64 || ConditionsAsNumbers(program) == 0);
            Assert.Equal(left.Zip(right, (a, b) => value(Holds(predicate, a, b, bits), b)), Run(program, left, right));
        }
    }

    /// <summary>A number or that below 0, also with a constant more: <c>-b</c>, <c>~b</c>, <c>256 - b</c>.</summary>
    [Theory]
    [MemberData(nameof(Conditions))]
    public void ANumberIsNegatedByAnyCondition(string predicate, int bits)
    {
        string narrow = bits switch { 32 => "%l = add i32 %a, 0\n%r = add i32 %b, 0", 64 => "%l = sext i32 %a to i64\n%r = sext i32 %b to i64", _ => $"%l = trunc i32 %a to i{bits}\n%r = trunc i32 %b to i{bits}" };
        (string Choice, Func<bool, int, long> Value)[] kinds =
        [
            ("%neg = sub i32 0, %b\n%s = select i1 %c, i32 %neg, i32 %b\n%v = sext i32 %s to i64", static (holds, b) => holds ? unchecked(-b) : b),
            ("%neg = sub i32 0, %b\n%s = select i1 %c, i32 %b, i32 %neg\n%v = sext i32 %s to i64", static (holds, b) => holds ? b : unchecked(-b)),
            ("%neg = xor i32 %b, -1\n%m = add i32 %b, 1\n%s = select i1 %c, i32 %neg, i32 %m\n%v = sext i32 %s to i64", static (holds, b) => holds ? ~b : unchecked(b + 1)),
            ("%neg = xor i32 %b, -1\n%s = select i1 %c, i32 %neg, i32 %b\n%v = sext i32 %s to i64", static (holds, b) => holds ? ~b : b),
            ("%neg = sub i32 256, %b\n%s = select i1 %c, i32 %b, i32 %neg\n%v = sext i32 %s to i64", static (holds, b) => holds ? b : unchecked(256 - b)),
            ("%w = sext i32 %b to i64\n%neg = sub i64 0, %w\n%v = select i1 %c, i64 %neg, i64 %w", static (holds, b) => holds ? -(long)b : b),
            ("%w = sext i32 %b to i64\n%neg = sub i64 9000000000, %w\n%v = select i1 %c, i64 %neg, i64 %w", static (holds, b) => holds ? 9000000000 - b : b),
        ];
        var (left, right) = Pairs();
        foreach (var (choice, value) in kinds)
        {
            using var program = Build(Loop($"{narrow}\n%c = icmp {predicate} i{bits} %l, %r\n{choice}"));
            Assert.Equal(0, Jumps(program));
            Assert.True(bits == 64 || ConditionsAsNumbers(program) == 0);
            Assert.Equal(left.Zip(right, (a, b) => value(Holds(predicate, a, b, bits), b)), Run(program, left, right));
        }
    }

    /// <summary>
    /// What the sign of a number decides: that number or another below 0, and the amount of a signed number whose bits are read without a sign.
    /// </summary>
    [Theory]
    [InlineData("slt", 0)]
    [InlineData("sgt", -1)]
    public void ASignNegates(string predicate, int than)
    {
        bool isBelow = predicate == "slt";
        foreach (int bits in (int[])[8, 16, 32])
        {
            string narrow = bits == 32 ? "%l = add i32 %a, 0" : $"%l = trunc i32 %a to i{bits}";
            string Choose(string type, string below, string other) => $"select i1 %c, {type} {(isBelow ? below : other)}, {type} {(isBelow ? other : below)}";
            using var another = Build(Loop($"{narrow}\n%c = icmp {predicate} i{bits} %l, {than}\n%neg = sub i32 0, %b\n%s = {Choose("i32", "%neg", "%b")}\n%v = sext i32 %s to i64"));
            using var wide = Build(Loop($"{narrow}\n%c = icmp {predicate} i{bits} %l, {than}\n%w = sext i32 %b to i64\n%neg = sub i64 0, %w\n%v = {Choose("i64", "%neg", "%w")}"));
            Assert.Equal((0, 0), (Jumps(another), Jumps(wide)));
            var (left, right) = Pairs();
            Assert.Equal(left.Zip(right, (a, b) => Holds("slt", a, 0, bits) ? (long)unchecked(-b) : b), Run(another, left, right));
            Assert.Equal(left.Zip(right, (a, b) => Holds("slt", a, 0, bits) ? -(long)b : b), Run(wide, left, right));
            if (bits < 32)
            {
                using var amount = Build(Loop($"{narrow}\n%c = icmp {predicate} i{bits} %l, {than}\n%z = zext i{bits} %l to i32\n%neg = sub i32 {1 << bits}, %z\n%s = {Choose("i32", "%neg", "%z")}\n%v = sext i32 %s to i64"));
                Assert.Equal(0, Jumps(amount));
                Assert.DoesNotContain(MethodCode.Of(amount, "run"), static code => code == OpCodes.And);
                Assert.Equal(s_numbers.Select(a => Math.Abs(bits == 8 ? (long)(sbyte)a : (short)a)), Run(amount, s_numbers, s_numbers));
            }
        }
    }

    /// <summary>One bit of a number, or whether it is a constant, decides without a comparison: about a number with its sign, a value or 0, or one of two constants.</summary>
    [Theory]
    [InlineData(8, 0L)]
    [InlineData(8, 7L)]
    [InlineData(16, 3L)]
    [InlineData(32, 0L)]
    [InlineData(32, 15L)]
    [InlineData(32, 31L)]
    [InlineData(64, 2L)]
    [InlineData(64, 31L)]
    [InlineData(64, 32L)]
    [InlineData(64, 63L)]
    public void ABitOrAConstantDecides(int bits, long place)
    {
        string narrow = bits switch { 32 => "%l = add i32 %a, 0", 64 => "%e = sext i32 %a to i64\n%l = mul i64 %e, 3", _ => $"%l = trunc i32 %a to i{bits}" };
        long bit = unchecked((long)(1UL << (int)place));
        List<(string Condition, Func<int, bool> IsMet)> conditions =
        [
            ($"%m = and i{bits} %l, {bit}\n%c = icmp ne i{bits} %m, 0", a => ((bits == 64 ? a * 3L : a) & bit) != 0),
            ($"%m = and i{bits} %l, {bit}\n%c = icmp eq i{bits} %m, 0", a => ((bits == 64 ? a * 3L : a) & bit) == 0),
        ];
        if (bits < 64)
        {
            foreach (int constant in (int[])[0, 1, 100, -1, bits switch { 8 => sbyte.MinValue, 16 => short.MinValue, _ => int.MinValue }])
            {
                conditions.Add(($"%c = icmp eq i{bits} %l, {constant}", a => Holds("eq", a, constant, bits)));
                conditions.Add(($"%c = icmp ne i{bits} %l, {constant}", a => Holds("ne", a, constant, bits)));
            }
        }

        (string Choice, Func<bool, int, long> Value)[] kinds =
        [
            ("%neg = sub i32 0, %b\n%s = select i1 %c, i32 %neg, i32 %b\n%v = sext i32 %s to i64", static (holds, b) => holds ? unchecked(-b) : b),
            ("%w = sext i32 %b to i64\n%neg = sub i64 0, %w\n%v = select i1 %c, i64 %neg, i64 %w", static (holds, b) => holds ? -(long)b : b),
            ("%w = sext i32 %b to i64\n%v = select i1 %c, i64 0, i64 %w", static (holds, b) => holds ? 0 : b),
            ("%s = select i1 %c, i8 44, i8 58\n%v = zext i8 %s to i64", static (holds, _) => holds ? 44 : 58),
            ("%f = sitofp i32 %b to float\n%neg = fneg float %f\n%s = select i1 %c, float %f, float %neg\n%t = bitcast float %s to i32\n%v = zext i32 %t to i64",
                static (holds, b) => BitConverter.SingleToUInt32Bits(holds ? b : -(float)b)),
            ("%f = sitofp i32 %b to double\n%neg = fneg double %f\n%s = select i1 %c, double %neg, double %f\n%v = bitcast double %s to i64",
                static (holds, b) => BitConverter.DoubleToInt64Bits(holds ? -(double)b : b)),
        ];
        var (left, right) = Pairs();
        foreach (var (condition, isMet) in conditions)
        {
            foreach (var (choice, value) in kinds)
            {
                using var program = Build(Loop($"{narrow}\n{condition}\n{choice}"));
                Assert.Equal((0, 0), (Jumps(program), ConditionsAsNumbers(program)));
                Assert.Equal(left.Zip(right, (a, b) => value(isMet(a), b)), Run(program, left, right));
            }
        }
    }

    /// <summary>Two numbers in their order, and what else is chosen by which of them is less.</summary>
    [Theory]
    [InlineData('s')]
    [InlineData('u')]
    public void TwoNumbersArePutInOrder(char sign)
    {
        const string Write = "%w0 = xor i32 %v0, 0\n%w1 = zext i32 %w0 to i64\n%w2 = shl i64 %w1, 32\n%w3 = zext i32 %v1 to i64\n%v = or i64 %w2, %w3";
        static long Both(int upper, int lower) => ((long)upper << 32) | (uint)lower;
        var (left, right) = Pairs();
        bool IsLess(int a, int b) => sign == 's' ? a < b : (uint)a < (uint)b;
        string order = $"%least = call i32 @llvm.{sign}min.i32(i32 %a, i32 %b)\n%most = call i32 @llvm.{sign}max.i32(i32 %b, i32 %a)";
        using var ordered = Build(Declared(Loop($"{order}\n%v0 = add i32 %least, 0\n%v1 = add i32 %most, 0\n{Write}")));
        Assert.Equal(0, Jumps(ordered));
        Assert.Equal(left.Zip(right, (a, b) => IsLess(a, b) ? Both(a, b) : Both(b, a)), Run(ordered, left, right));

        foreach (string predicate in s_predicates.Where(predicate => predicate[0] == sign))
        {
            using var others = Build(Declared(Loop($"""
                {order}
                %c = icmp {predicate} i32 %a, %b
                %x1 = add i32 %a, 77
                %x2 = mul i32 %b, 3
                %v2 = select i1 %c, i32 %x1, i32 %x2
                %v3 = select i1 %c, i32 %x2, i32 %x1
                %v0 = xor i32 %v2, %least
                %v1 = xor i32 %v3, %most
                {Write}
                """)));
            Assert.Equal(0, Jumps(others));
            Assert.Equal(left.Zip(right, (a, b) =>
            {
                var (first, second) = unchecked((a + 77, b * 3));
                var (one, other) = Holds(predicate, a, b, 32) ? (first, second) : (second, first);
                return IsLess(a, b) ? Both(one ^ a, other ^ b) : Both(one ^ b, other ^ a);
            }), Run(others, left, right));
        }

        string Declared(string code) => $"declare i32 @llvm.{sign}max.i32(i32, i32)\n" + (sign == 's' ? "declare i32 @llvm.smin.i32(i32, i32)\n" : "") + code;
    }

    /// <summary>One of two characters.</summary>
    [Theory]
    [MemberData(nameof(Conditions))]
    public void CharactersAreChosenByAnyCondition(string predicate, int bits)
    {
        string narrow = bits switch { 32 => "%l = add i32 %a, 0\n%r = add i32 %b, 0", 64 => "%l = sext i32 %a to i64\n%r = sext i32 %b to i64", _ => $"%l = trunc i32 %a to i{bits}\n%r = trunc i32 %b to i{bits}" };
        var (left, right) = Pairs();
        foreach (var (type, one, other) in ((string, int, int)[])[("i8", 44, 58), ("i8", 200, 0), ("i16", 0, 65535), ("i16", 40000, 3)])
        {
            using var program = Build(Loop($"{narrow}\n%c = icmp {predicate} i{bits} %l, %r\n%s = select i1 %c, {type} {one}, {type} {other}\n%v = zext {type} %s to i64"));
            Assert.Equal(0, Jumps(program));
            Assert.True(bits == 64 || ConditionsAsNumbers(program) == 0);
            Assert.Equal(left.Zip(right, (a, b) => (long)(Holds(predicate, a, b, bits) ? one : other)), Run(program, left, right));
        }
    }

    /// <summary>One of two constants that are 2^n - 1 apart, by two numbers, by one and 0, and by a bit: the sign, moved down to those bits, is all that one has more.</summary>
    [Theory]
    [MemberData(nameof(Conditions))]
    public void ConstantsAreChosenByAShift(string predicate, int bits)
    {
        string narrow = bits switch { 32 => "%l = add i32 %a, 0\n%r = add i32 %b, 0", 64 => "%l = sext i32 %a to i64\n%r = sext i32 %b to i64", _ => $"%l = trunc i32 %a to i{bits}\n%r = trunc i32 %b to i{bits}" };
        var (left, right) = Pairs();
        (string Comparison, Func<int, int, bool> Holds, bool IsShift)[] conditions =
        [
            ($"%c = icmp {predicate} i{bits} %l, %r", (a, b) => Holds(predicate, a, b, bits), bits < 64),
            ($"%c = icmp {predicate} i{bits} %l, 0", (a, _) => Holds(predicate, a, 0, bits), false),
            ($"%c = icmp {predicate} i{bits} %l, 5", (a, _) => Holds(predicate, a, 5, bits), bits < 64),
            ($"%d = and i{bits} %l, 4\n%c = icmp {(predicate[0] is 'u' or 's' ? "eq" : "ne")} i{bits} %d, 0", (a, _) => (a & 4) == 0 == predicate[0] is 'u' or 's', false),
        ];
        foreach (var (type, one, other, isShift) in ((string, long, long, bool)[])
            [
                ("i8", 15, 0, true), ("i8", 0, 15, true), ("i8", -1, 0, false), ("i8", 127, -128, true), ("i16", 3, 10, true), ("i16", 32767, -32768, true), ("i32", 1, 0, true), ("i32", 0, 1, true),
                ("i32", 99, 100, false), ("i32", -1, 0, false), ("i32", 0, -1, false), ("i32", int.MinValue, int.MaxValue, false), ("i64", 255, 0, true), ("i64", 0, uint.MaxValue, true),
                ("i64", 0, 0x1_ffff_ffff, false), ("i64", long.MinValue, 0, false), ("i64", long.MinValue, long.MaxValue, false), ("i64", 20, 5, true),
            ])
        {
            foreach (var (comparison, holds, isOfMany) in conditions)
            {
                string extended = type == "i64" ? "%v = add i64 %s, 0" : $"%v = sext {type} %s to i64";
                using var program = Build(Loop($"{narrow}\n{comparison}\n%s = select i1 %c, {type} {one}, {type} {other}\n{extended}"));
                Assert.Equal(0, Jumps(program));
                Assert.Equal(left.Zip(right, (a, b) => holds(a, b) ? one : other), Run(program, left, right));
                Assert.True(!isShift || !isOfMany || !MethodCode.Of(program, "run").Any(static code => code == OpCodes.Shr), $"{type} {one} {other} {comparison}");
            }
        }
    }

    /// <summary>
    /// One comparison chooses between numbers of 64 bits and between such of 32, in either order, where the loop does not change one of the two that
    /// are compared: what that is in more bits is computed before the loop, for each of the widths.
    /// </summary>
    [Theory]
    [MemberData(nameof(Conditions))]
    public void OneComparisonChoosesNumbersOfTwoWidths(string predicate, int bits)
    {
        string type = $"i{bits}", narrow = bits < 32 ? $"%l = trunc i32 %a to {type}" : bits == 32 ? "%l = add i32 %a, 0" : "%l = sext i32 %a to i64";
        string given = bits < 64 ? $"%r = trunc i64 %xi to {type}" : "%r = add i64 %xi, 0";
        int[] left = s_numbers;
        const string Long = "%s = select i1 %c, i64 100, i64 7", Short = "%t = select i1 %c, i32 20, i32 5", Masked = "%t = select i1 %c, i32 5, i32 21";
        foreach (string choices in (string[])[$"{Long}\n{Short}", $"{Short}\n{Long}", $"{Long}\n{Masked}", $"{Masked}\n{Long}"])
        {
            string code = Loop($"{narrow}\n%c = icmp {predicate} {type} %l, %r\n{choices}\n%w = zext i32 %t to i64\n%m = mul i64 %s, 1000\n%v = add i64 %m, %w")
                .Replace("%y = inttoptr i64 %yi to ptr", $"%y = inttoptr i64 %yi to ptr\n{given}");
            using var program = Build(code);
            Assert.Equal(0, Jumps(program));
            foreach (int than in s_numbers)
            {
                Assert.Equal(left.Select(a => Holds(predicate, a, than, bits) ? 100_000L + (choices.Contains(Short) ? 20 : 5) : 7_000L + (choices.Contains(Short) ? 5 : 21)),
                    Run(program, left, left, than));
            }
        }
    }

    /// <summary>
    /// An address in what a pointer leads to that was chosen: the place in the other is computed beside the choice, and the pointer
    /// itself only where something else takes it. A second choice by the same condition is in another block.
    /// </summary>
    [Theory]
    [MemberData(nameof(Conditions))]
    public void AnAddressInWhatWasChosenIsComputedBesideTheChoice(string predicate, int bits)
    {
        string narrow = bits switch { 32 => "%l = add i32 %a, 0\n%r = add i32 %b, 0", 64 => "%l = sext i32 %a to i64\n%r = sext i32 %b to i64", _ => $"%l = trunc i32 %a to i{bits}\n%r = trunc i32 %b to i{bits}" };
        var (left, right) = Pairs();
        (long x, long y) = (0x7000_0000_1234, 0x10);
        bool isJump = bits == 64 || predicate is "eq" or "ne";
        string choice = $"{narrow}\n%c = icmp {predicate} i{bits} %l, %r\n%p = select i1 %c, ptr %x, ptr %y\n%at = zext i32 %b to i64\n%q = getelementptr i8, ptr %p, i64 %at\n";
        using (var program = Build(Loop($"{choice}%v = ptrtoint ptr %q to i64")))
        {
            Assert.Equal(isJump ? 1 : 0, Jumps(program));
            Assert.Equal(left.Zip(right, (a, b) => (Holds(predicate, a, b, bits) ? x : y) + (uint)b), Run(program, left, right, x, y));
        }

        using (var program = Build(Loop($$"""
            {{choice}}
            %odd = and i32 %b, 1
            %is = icmp eq i32 %odd, 0
            br i1 %is, label %even, label %next
            even:
            %p2 = select i1 %c, ptr null, ptr %x
            %q2 = getelementptr i8, ptr %p2, i64 -3
            %n1 = ptrtoint ptr %q2 to i64
            %n2 = ptrtoint ptr %p to i64
            %both = xor i64 %n1, %n2
            br label %next
            next:
            %m = phi i64 [ 5, %loop ], [ %both, %even ]
            %o = ptrtoint ptr %q to i64
            %v = add i64 %m, %o
            """).Replace("[ %j, %loop ]", "[ %j, %next ]", StringComparison.Ordinal)))
        {
            Assert.Equal(isJump ? 3 : 1, Jumps(program));
            Assert.Equal(
                left.Zip(right, (a, b) => Holds(predicate, a, b, bits) switch
                {
                    true => (((b & 1) == 0 ? -3 ^ x : 5) + x + (uint)b),
                    false => (((b & 1) == 0 ? (x - 3) ^ y : 5) + y + (uint)b),
                }),
                Run(program, left, right, x, y));
        }
    }

    [Theory]
    [MemberData(nameof(Conditions))]
    public void PointersAreChosenByNumbers(string predicate, int bits)
    {
        string narrow = bits switch { 32 => "%l = add i32 %a, 0\n%r = add i32 %b, 0", 64 => "%l = sext i32 %a to i64\n%r = sext i32 %b to i64", _ => $"%l = trunc i32 %a to i{bits}\n%r = trunc i32 %b to i{bits}" };
        var (left, right) = Pairs();
        (long x, long y) = (0x7000_0000_1234, 0x10);

        // Both do not change; one does; there is none
        (string Choice, Func<bool, int, long> Value)[] kinds =
        [
            ("%v = select i1 %c, ptr %x, ptr %y", (holds, _) => holds ? x : y),
            ("%w = getelementptr i8, ptr %x, i32 %b\n%v = select i1 %c, ptr %w, ptr %y", (holds, b) => holds ? x + b : y),
            ("%w = getelementptr i8, ptr %x, i32 %b\n%v = select i1 %c, ptr %y, ptr %w", (holds, b) => holds ? y : x + b),
            ("%v = select i1 %c, ptr null, ptr %y", (holds, _) => holds ? 0 : y),
        ];
        bool isOfNumbers = bits <= 32 && predicate is not ("eq" or "ne");
        foreach (var (choice, value) in kinds)
        {
            using var program = Build(Loop($"{narrow}\n%c = icmp {predicate} i{bits} %l, %r\n{choice}", "ptr"));
            Assert.Equal(isOfNumbers, Jumps(program) == 0);
            Assert.Equal(left.Zip(right, (a, b) => value(Holds(predicate, a, b, bits), b)), Run(program, left, right, x, y));
        }
    }

    [Theory]
    [InlineData("slt", 0)]
    [InlineData("sgt", -1)]
    public void ASignChooses(string predicate, int than)
    {
        long[] numbers = [0, 1, -1, 2, -2, long.MaxValue, long.MinValue, long.MinValue + 1, int.MinValue, int.MaxValue, 1L << 31, 1L << 32, -(1L << 32)];
        using var pointers = Build(Loop($"%c = icmp {predicate} i64 %a, {than}\n%v = select i1 %c, ptr %x, ptr %y", "ptr", "i64"));
        using var integers = Build(Loop($"%c = icmp {predicate} i64 %a, {than}\n%s = select i1 %c, i32 77, i32 0\n%v = sext i32 %s to i64", "i64", "i64"));
        using var narrow = Build(Loop($"%l = trunc i64 %a to i32\n%c = icmp {predicate} i32 %l, {than}\n%v = select i1 %c, i64 %b, i64 0", "i64", "i64"));
        Assert.Equal((0, 0, 0), (Jumps(pointers), Jumps(integers), Jumps(narrow)));
        Assert.Equal(numbers.Select(a => Holds(predicate, a, than, 64) ? 1L << 40 : 3), Run(pointers, numbers, numbers, 1L << 40, 3));
        Assert.Equal(numbers.Select(a => Holds(predicate, a, than, 64) ? 77L : 0), Run(integers, numbers, numbers));
        Assert.Equal(numbers.Select(a => Holds(predicate, a, than, 32) ? a : 0), Run(narrow, numbers, numbers));
    }

    [Fact]
    public void TheAmountOfANumberIsComputedWithoutAJump()
    {
        long[] numbers = [0, 1, -1, 7, -7, long.MaxValue, long.MinValue, long.MinValue + 1, int.MinValue, int.MaxValue, 1L << 31, -(1L << 31), -(1L << 40)];
        using var wide = Build(Loop("%v = call i64 @llvm.abs.i64(i64 %a, i1 false)", "i64", "i64"));
        using var narrow = Build(Loop("%s = call i32 @llvm.abs.i32(i32 %a, i1 false)\n%v = zext i32 %s to i64"));
        Assert.Equal((0, 0), (Jumps(wide), Jumps(narrow)));
        Assert.Equal(numbers.Select(static a => a < 0 ? unchecked(-a) : a), Run(wide, numbers, numbers));
        Assert.Equal(s_numbers.Select(static a => (long)(uint)(a < 0 ? unchecked(-a) : a)), Run(narrow, s_numbers, s_numbers));
    }

    /// <summary>What two pointers are apart is computed before the loop that changes neither, and once for all choices between them.</summary>
    [Fact]
    public void WhatPointersAreApartIsComputedBeforeTheLoop()
    {
        using var program = Build(Loop("""
            %c = icmp ult i32 %a, 100
            %p = select i1 %c, ptr %x, ptr %y
            %d = icmp ult i32 %b, 100
            %q = select i1 %d, ptr %x, ptr %y
            %pi = ptrtoint ptr %p to i64
            %qi = ptrtoint ptr %q to i64
            %v = xor i64 %pi, %qi
            """));
        var (left, right) = Pairs();
        Assert.Equal(0, Jumps(program));
        Assert.Equal(left.Zip(right, static (a, b) => ((uint)a < 100 ? 40L : 7) ^ ((uint)b < 100 ? 40L : 7)), Run(program, left, right, 40, 7));

        // (one before the loop, and one of a comparison for each choice)
        Assert.Equal(3, MethodCode.Of(program, "run").Count(static code => code == OpCodes.Sub));
    }

    [Theory]
    [InlineData("%v0 = select i1 %c, i32 %a, i32 %b\n%v = zext i32 %v0 to i64")]
    [InlineData("%v0 = call i32 @llvm.umin.i32(i32 %a, i32 65535)\n%v = zext i32 %v0 to i64")]
    [InlineData("%neg = sub i32 0, %a\n%v0 = select i1 %c, i32 %neg, i32 %b\n%v = zext i32 %v0 to i64")]
    [InlineData("%p = getelementptr i8, ptr %x, i32 %b\n%q = getelementptr i8, ptr %y, i32 %a\n%w = select i1 %c, ptr %p, ptr %q\n%v = ptrtoint ptr %w to i64")]
    public void OthersKeepTheirJump(string choice)
    {
        using var program = Build(Loop($"%c = icmp ult i32 %a, %b\n{choice}"));
        Assert.Equal(1, Jumps(program));
    }

    /// <summary>Outside of loops the JIT makes no jump of a choice, and with a memory of the program's own nothing is changed.</summary>
    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void AChoiceThatIsMadeOnceStays(AddressModel model)
    {
        using var program = Build("""
            define i64 @run(i32 %a, i32 %b, i64 %w) {
              %c = icmp ult i32 %a, %b
              %v = select i1 %c, i64 %w, i64 0
              ret i64 %v
            }
            """, model);
        Assert.Contains(MethodCode.Of(program, "run"), static code => code.FlowControl == FlowControl.Cond_Branch);
        Assert.Equal((5, 0), (program.Call<long>("run", 1, 2, 5L), program.Call<long>("run", 2, 1, 5L)));
    }

    public static TheoryData<string> FloatPredicates => ["oeq", "ogt", "oge", "olt", "ole", "one", "ord", "uno", "ueq", "ugt", "uge", "ult", "ule", "une"];

    /// <summary>One of two floating-point numbers or a constant, by how two compare: the bits of the one or the other, in a loop and outside of it.</summary>
    [Theory]
    [MemberData(nameof(FloatPredicates))]
    public void FloatsAreChosenByAnyCondition(string predicate)
    {
        Check<float>("float", "%w = bitcast float %s to i32\n%v = zext i32 %w to i64", static number => BitConverter.SingleToUInt32Bits(number));
        Check<double>("double", "%v = bitcast double %s to i64", BitConverter.DoubleToInt64Bits);

        void Check<T>(string type, string toBits, Func<T, long> bitsOf) where T : unmanaged, IBinaryFloatingPointIeee754<T>
        {
            T[] numbers = [T.Zero, T.NegativeZero, T.One, T.NegativeOne, T.CreateChecked(1.5), T.CreateChecked(0.1), T.Epsilon, -T.Epsilon, T.CreateChecked(1e30), T.PositiveInfinity, T.NegativeInfinity, T.NaN, -T.NaN];
            T[] left = [.. numbers.SelectMany(a => numbers.Select(_ => a))], right = [.. numbers.SelectMany(_ => numbers)];
            (string Then, string Otherwise, Func<bool, T, T, T> Value)[] kinds =
            [
                ("%a", "%b", static (holds, a, b) => holds ? a : b),
                ("%b", "%a", static (holds, a, b) => holds ? b : a),
                ("%b", "0.0", static (holds, _, b) => holds ? b : T.Zero),
                ("0.0", "%b", static (holds, _, b) => holds ? T.Zero : b),
                ("-0.0", "%b", static (holds, _, b) => holds ? T.NegativeZero : b),
                ("%a", "-2.5", static (holds, a, _) => holds ? a : T.CreateChecked(-2.5)),
                ("1.0", "0.0", static (holds, _, _) => holds ? T.One : T.Zero),
            ];
            foreach (var (then, otherwise, value) in kinds)
            {
                string choice = $"%c = fcmp {predicate} {type} %a, %b\n%s = select i1 %c, {type} {then}, {type} {otherwise}\n{toBits}";
                using var program = Build(Loop(choice, number: type) + $"\ndefine i64 @once({type} %a, {type} %b) {{\n{choice}\nret i64 %v\n}}");
                Assert.Equal(0, Jumps(program));
                Assert.DoesNotContain(MethodCode.Of(program, "once"), static code => code.FlowControl == FlowControl.Cond_Branch);
                long[] expected = [.. left.Zip(right, (a, b) => bitsOf(value(IsMet(predicate, a, b), a, b)))];
                Assert.Equal(expected, Run(program, left, right));
                Assert.Equal(expected, left.Zip(right, (a, b) => program.Call<long>("once", a, b)));
            }
        }
    }

    /// <summary>Numbers of 64 bits, chosen by how two of 32 bits compare.</summary>
    [Theory]
    [MemberData(nameof(FloatPredicates))]
    public void WiderFloatsAreChosenByNarrowOnes(string predicate)
    {
        float[] numbers = [0, -0f, 1, -1, 1.5f, 0.1f, float.Epsilon, -float.Epsilon, float.MaxValue, float.PositiveInfinity, float.NegativeInfinity, float.NaN];
        float[] left = [.. numbers.SelectMany(a => numbers.Select(_ => a))], right = [.. numbers.SelectMany(_ => numbers)];
        (string Compared, Func<float, float> With)[] kinds = [("%b", static b => b), ("0.0", static _ => 0), ("0x3FB99999A0000000", static _ => 0.1f)];
        foreach (var (compared, with) in kinds)
        {
            using var program = Build(Loop($"%c = fcmp {predicate} float %a, {compared}\n%w = fpext float %b to double\n%neg = fneg double %w\n%s = select i1 %c, double 0.5, double %neg\n%v = bitcast double %s to i64", number: "float"));
            Assert.Equal(0, Jumps(program));
            Assert.Equal(left.Zip(right, (a, b) => BitConverter.DoubleToInt64Bits(IsMet(predicate, a, with(b)) ? 0.5 : -(double)b)), Run(program, left, right));
        }
    }

    /// <summary>The sign of a floating-point number, turned over where a condition on integers holds.</summary>
    [Theory]
    [MemberData(nameof(Conditions))]
    public void AFloatIsNegatedByAnyCondition(string predicate, int bits)
    {
        string narrow = bits switch { 32 => "%l = add i32 %a, 0\n%r = add i32 %b, 0", 64 => "%l = sext i32 %a to i64\n%r = sext i32 %b to i64", _ => $"%l = trunc i32 %a to i{bits}\n%r = trunc i32 %b to i{bits}" };
        var (left, right) = Pairs();
        foreach (var (type, integer) in ((string, string)[])[("float", "i32"), ("double", "i64")])
        {
            foreach (bool isFirst in (bool[])[true, false])
            {
                string choice = $"%c = icmp {predicate} i{bits} %l, %r\n%x1 = sitofp i32 %b to {type}\n%neg = fneg {type} %x1\n%s = select i1 %c, {type} {(isFirst ? "%neg" : "%x1")}, {type} {(isFirst ? "%x1" : "%neg")}\n%t = bitcast {type} %s to {integer}\n";
                using var program = Build(Loop($"{narrow}\n{choice}{(integer == "i32" ? "%v = zext i32 %t to i64" : "%v = add i64 %t, 0")}"));
                Assert.Equal(0, Jumps(program));
                Assert.True(bits == 64 || ConditionsAsNumbers(program) == 0);
                Assert.Equal(left.Zip(right, (a, b) =>
                {
                    double number = Holds(predicate, a, b, bits) == isFirst ? -(double)b : b;
                    return integer == "i32" ? BitConverter.SingleToUInt32Bits((float)number) : BitConverter.DoubleToInt64Bits(number);
                }), Run(program, left, right));
            }
        }
    }

    private static bool IsMet<T>(string predicate, T a, T b) where T : IBinaryFloatingPointIeee754<T> => T.IsNaN(a) || T.IsNaN(b)
        ? predicate[0] == 'u'
        : predicate switch
        {
            "oeq" or "ueq" => a == b,
            "ogt" or "ugt" => a > b,
            "oge" or "uge" => a >= b,
            "olt" or "ult" => a < b,
            "ole" or "ule" => a <= b,
            "one" or "une" => a != b,
            _ => predicate == "ord",
        };

    /// <summary>Numbers and vectors of them compared with constants, of which one is not a number: the JIT computes what it can of those.</summary>
    [Theory]
    [MemberData(nameof(FloatPredicates))]
    public void ConstantsAreComparedLikeOtherNumbers(string predicate)
    {
        double[] constants = [0, 1.5, double.PositiveInfinity, double.NaN];
        double[] numbers = [0, 1.5, -2, double.PositiveInfinity, double.NaN];
        (string Type, string Element, int Count)[] types = [("float", "float", 1), ("double", "double", 1), ("<4 x float>", "float", 4), ("<2 x double>", "double", 2)];
        foreach (var (type, element, count) in types)
        {
            string Text(double value) => $"0x{BitConverter.DoubleToInt64Bits(value):X16}";
            string Splat(string value) => count == 1 ? value : $"<{string.Join(", ", Enumerable.Repeat($"{element} {value}", count))}>";
            string Mixed(double value) => $"<{string.Join(", ", Enumerable.Range(0, count).Select(i => $"{element} {Text(i == 0 ? value : 1.5)}"))}>";
            (string Constant, double First)[] all = [.. constants.Select(value => (Splat(Text(value)), value)), .. count == 1 ? [] : constants.Select(value => (Mixed(value), value))];
            string code = string.Concat(all.SelectMany((constant, i) => ((string[])["%x", constant.Constant]).Select((_, side) =>
                $$"""

                define i32 @f{{i}}_{{side}}(double %n) {
                  {{(element == "float" ? "%e = fptrunc double %n to float" : "%e = fadd double %n, 0.0")}}
                  {{(count == 1 ? $"%x = select i1 true, {type} %e, {type} %e" : $"%x = insertelement {type} {Splat("1.0")}, {element} %e, i32 0")}}
                  %c = fcmp {{predicate}} {{type}} {{(side == 0 ? "%x" : constant.Constant)}}, {{(side == 0 ? constant.Constant : "%x")}}
                  {{(count == 1
                      ? $"%s = select i1 %c, {type} 3.0, {type} 4.0\n%r = fptosi {type} %s to i32"
                      : $"%s = select <{count} x i1> %c, {type} {Splat("3.0")}, {type} {Splat("4.0")}\n%f = extractelement {type} %s, i32 0\n%r = fptosi {element} %f to i32")}}
                  ret i32 %r
                }
                """)));
            using var program = Build(code);
            foreach (var (constant, i) in all.Select(static (constant, i) => (constant, i)))
            {
                foreach (double number in numbers)
                {
                    Assert.Equal((IsMet(predicate, number, constant.First) ? 3 : 4, constant, number, type, 0), (program.Call<int>($"f{i}_0", number), constant, number, type, 0));
                    Assert.Equal((IsMet(predicate, constant.First, number) ? 3 : 4, constant, number, type, 1), (program.Call<int>($"f{i}_1", number), constant, number, type, 1));
                }
            }
        }
    }

    /// <summary>
    /// .NET 10's JIT leaves the other mask of an "and" where it knows that a comparison holds nowhere, for processors with AVX-512. (It has to know that as it
    /// reads the code, which optimized IR rarely lets it.) So only a run on .NET 10 on such a processor would notice it: with .NET 11 installed that is
    /// <c>dotnet exec --fx-version 10.0.x</c>, as these tests run on the newest that there is.
    /// </summary>
    [Theory]
    [InlineData("<4 x float>", "fcmp olt {0} %x, %y", "fcmp olt {0} %x, <float 0x7FF8000000000000, float 0x7FF8000000000000, float 0x7FF8000000000000, float 0x7FF8000000000000>")]
    [InlineData("<2 x double>", "fcmp une {0} %x, %y", "fcmp oeq {0} <double 0x7FF8000000000000, double 0x7FF8000000000000>, %y")]
    [InlineData("<4 x i32>", "icmp slt {0} %x, %y", "icmp ult {0} %x, zeroinitializer")]
    [InlineData("<8 x i32>", "icmp ne {0} %x, %y", "icmp ugt {0} zeroinitializer, %x")]
    public void AComparisonThatNeverHoldsLeavesNothingOfAnother(string type, string comparison, string never)
    {
        using var program = Build($$"""
            define void @both(ptr %px, ptr %py, ptr %to) {
              %x = load {{type}}, ptr %px, align 4
              %y = load {{type}}, ptr %py, align 4
              %a = {{string.Format(comparison, type)}}
              %b = {{string.Format(never, type)}}
              %c = and <{{type[1]}} x i1> %a, %b
              %n = select <{{type[1]}} x i1> %c, {{type}} %x, {{type}} %y
              store {{type}} %n, ptr %to, align 4
              ret void
            }
            """);
        int[] x = [0x3F800000, 0x3F800000, 0x3F800000, 0x3F800000, 1, 2, 3, 4], y = [0x40000000, 0x40000000, 0x40000000, 0x40000000, 5, 6, 7, 8];
        int[] result = [.. y];
        fixed (int* a = x, b = y, to = result)
        {
            program.Call("both", (nint)a, (nint)b, (nint)to);
        }

        Assert.Equal(y, result);
    }

    /// <summary>A comparison that is a constant does not take its operand, but the call that gives it is made.</summary>
    [Theory]
    [InlineData("icmp ult <4 x i32> %v, zeroinitializer")]
    [InlineData("icmp ugt <4 x i32> zeroinitializer, %v")]
    [InlineData("fcmp olt <4 x float> %f, <float 0x7FF8000000000000, float 0x7FF8000000000000, float 0x7FF8000000000000, float 0x7FF8000000000000>")]
    public void WhatGivesTheOperandOfAConstantComparisonIsComputed(string comparison)
    {
        using var program = Build($$"""
            define internal <4 x i32> @give(ptr %p) noinline {
              store i32 7, ptr %p, align 4
              ret <4 x i32> <i32 1, i32 2, i32 3, i32 4>
            }
            define i32 @compare(ptr %p) {
              %v = call <4 x i32> @give(ptr %p)
              {{(comparison.StartsWith('f') ? "%f = bitcast <4 x i32> %v to <4 x float>" : "")}}
              %c = {{comparison}}
              %e = extractelement <4 x i1> %c, i32 1
              %r = zext i1 %e to i32
              ret i32 %r
            }
            """);
        int written = 0;
        Assert.Equal(0, program.Call("compare", (nint)(&written)));
        Assert.Equal(7, written);
    }

    /// <summary>What an integer or a number with more digits decides stays a jump: the condition would have to be moved to a register of vectors.</summary>
    [Theory]
    [InlineData("%c = icmp slt i32 %a, %b")]
    [InlineData("%da = sitofp i32 %a to double\n%db = sitofp i32 %b to double\n%c = fcmp olt double %da, %db")]
    public void FloatsAreChosenByOthersWithAJump(string condition)
    {
        using var program = Build(Loop($"{condition}\n%x1 = sitofp i32 %a to float\n%x2 = sitofp i32 %b to float\n%s = select i1 %c, float %x1, float %x2\n%v = fptosi float %s to i64"));
        Assert.Equal(1, Jumps(program));
        Assert.Equal([3, -7], Run(program, [3, 8], [5, -7]));
    }

    /// <summary>The elements of a vector or zeros: what the condition's bits leave of it.</summary>
    [Theory]
    [InlineData("<4 x i32>", "icmp slt")]
    [InlineData("<8 x i32>", "icmp slt")]
    [InlineData("<4 x float>", "fcmp olt")]
    public void ElementsOrZerosAreTakenByTheMaskAlone(string type, string comparison)
    {
        string Function(string name, string then, string otherwise) => $$"""

            define void @{{name}}(ptr %pa, ptr %pb, ptr %to) {
              %a = load {{type}}, ptr %pa, align 4
              %b = load {{type}}, ptr %pb, align 4
              %c = {{comparison}} {{type}} %a, %b
              %n = select <{{type[1]}} x i1> %c, {{type}} {{then}}, {{type}} {{otherwise}}
              store {{type}} %n, ptr %to, align 4
              ret void
            }
            """;

        // (positive floating-point numbers compare like their bits)
        int[] left = [0x3F800000, 0x40000000, 5, 0, 0x7F800000, 1, 0x3F800001, 9], right = [0x40000000, 0x3F800000, 5, 1, 0, 0x7F800000, 0x3F800002, 8];
        using var program = Build(Function("one", "%b", "zeroinitializer") + Function("other", "zeroinitializer", "%b"));
        foreach (string name in (string[])["one", "other"])
        {
            Assert.DoesNotContain("ConditionalSelect", MethodCode.CallsOf(program, name));
            var result = new int[left.Length];
            fixed (int* a = left, b = right, to = result)
            {
                program.Call(name, (nint)a, (nint)b, (nint)to);
            }

            int count = type[1] - '0';
            Assert.Equal(left.Zip(right, (a, b) => a < b == (name == "one") ? b : 0).Take(count), result.Take(count));
        }
    }

    [Fact]
    public void AFunctionThatWasChosenIsCalled()
    {
        using var program = Build("""
            define i32 @one() {
              ret i32 1
            }
            define i32 @seven() {
              ret i32 7
            }
            define i32 @nine() {
              ret i32 9
            }
            define i32 @both(ptr %f, ptr %g, i32 %n) {
            entry:
              br label %loop
            loop:
              %i = phi i32 [ 0, %entry ], [ %j, %loop ]
              %s = phi i32 [ 0, %entry ], [ %t, %loop ]
              %c = icmp ult i32 %i, 3
              %h = select i1 %c, ptr %f, ptr %g
              %r = call i32 %h()
              %t = add i32 %s, %r
              %j = add i32 %i, 1
              %again = icmp ult i32 %j, %n
              br i1 %again, label %loop, label %done
            done:
              ret i32 %t
            }
            define i32 @run(i32 %n) {
              %r = call i32 @both(ptr @one, ptr @seven, i32 %n)
              %s = call i32 @both(ptr @one, ptr @nine, i32 %n)
              %t = add i32 %r, %s
              ret i32 %t
            }
            """);
        Assert.Equal(17 + 21, program.Call<int>("run", 5));

        // (the one that checks the type of what the pointer is to, and the one of the loop)
        Assert.Equal(2, MethodCode.Of(program, "both").Count(static code => code.FlowControl == FlowControl.Cond_Branch));
    }
}
