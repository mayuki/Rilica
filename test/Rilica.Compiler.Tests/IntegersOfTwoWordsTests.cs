using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Integers of 128 bits that are computed as two of 64 (<c>IntegersOfTwoWords</c>): what each operation gives of numbers at the
/// ends of a word, where a value is put together again, and that nothing is called for the others.
/// </summary>
public unsafe class IntegersOfTwoWordsTests
{
    private static readonly UInt128[] s_numbers =
    [
        0, 1, 2, 3, 0x7FFF_FFFF, 0xFFFF_FFFF, 0x1_0000_0000, long.MaxValue, (ulong)long.MaxValue + 1, ulong.MaxValue - 1, ulong.MaxValue,
        (UInt128)ulong.MaxValue + 1, (UInt128)ulong.MaxValue + 2, new(1, ulong.MaxValue), new(5, 0x123456789ABCDEF0), new(0x0FEDCBA987654321, 7),
        new(long.MaxValue, 0), new(long.MaxValue, ulong.MaxValue), new(0x8000_0000_0000_0000, 0), new(0x8000_0000_0000_0000, 1),
        new(ulong.MaxValue, 0), new(ulong.MaxValue, 1), UInt128.MaxValue - 1, UInt128.MaxValue,
    ];

    private static CompiledProgram Build(string functions, AddressModel model = AddressModel.Host) => CompiledProgram.Build(
        [
            ModuleLoader.Load(
                Encoding.UTF8.GetBytes(
                    $"""
                    target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                    target triple = "aarch64-unknown-linux-musl"

                    {functions}
                    """),
                "words.ll"),
        ],
        new CompiledProgram.Options { Link = options => (options.ExportAllFunctions, options.AddressModel) = (true, model) });

    /// <summary>A function that computes <c>%r</c> of the numbers <c>%a</c> and <c>%b</c> in memory and writes it there.</summary>
    private static string Of(string name, string code) => $$"""
        define void @{{name}}(ptr %pa, ptr %pb, ptr %pr) {
          %a = load i128, ptr %pa, align 16
          %b = load i128, ptr %pb, align 16
        {{code}}
          store i128 %r, ptr %pr, align 16
          ret void
        }

        """;

    private static UInt128 Run(CompiledProgram program, string name, UInt128 a, UInt128 b)
    {
        UInt128 result = 0;
        program.Call(name, (nint)(&a), (nint)(&b), (nint)(&result));
        return result;
    }

    /// <summary>The methods that a function calls.</summary>
    private static string[] Calls(CompiledProgram program, string name) =>
        [.. MethodCode.CallsOf(program, name).Distinct().Order()];

    private static UInt128 Signed(Func<Int128, Int128, Int128> operation, UInt128 a, UInt128 b) => (UInt128)operation((Int128)a, (Int128)b);

    public static TheoryData<string> Operations() => ["add", "sub", "mul", "and", "or", "xor"];

    [Theory]
    [MemberData(nameof(Operations))]
    public void AnOperationIsOneOnWords(string operation)
    {
        // Of two numbers, of one with itself and with constants, and of one that is used after it
        long[] constants = [1, -1, 12345, long.MinValue];
        using var program = Build(
            Of("two", $"  %r = {operation} i128 %a, %b") + Of("same", $"  %r = {operation} i128 %a, %a") +
            Of("chain", $"  %x = {operation} i128 %a, %b\n  %y = {operation} i128 %b, %x\n  %r = {operation} i128 %x, %y") +
            string.Concat(constants.Select((by, i) => Of($"by{i}", $"  %r = {operation} i128 %a, {by}") + Of($"of{i}", $"  %r = {operation} i128 {by}, %a"))));
        foreach (var a in s_numbers)
        {
            Assert.Equal(Computed(a, a), Run(program, "same", a, 0));
            foreach (var (i, constant) in constants.Index())
            {
                var by = (UInt128)(Int128)constant;
                Assert.Equal(Computed(a, by), Run(program, $"by{i}", a, 0));
                Assert.Equal(Computed(by, a), Run(program, $"of{i}", a, 0));
            }

            foreach (var b in s_numbers)
            {
                Assert.Equal(Computed(a, b), Run(program, "two", a, b));
                var x = Computed(a, b);
                Assert.Equal(Computed(x, Computed(b, x)), Run(program, "chain", a, b));
            }
        }

        Assert.Equal(operation == "mul" ? ["BigMul"] : [], Calls(program, "chain"));

        UInt128 Computed(UInt128 a, UInt128 b) => operation switch
        {
            "add" => a + b,
            "sub" => a - b,
            "mul" => a * b,
            "and" => a & b,
            "or" => a | b,
            _ => a ^ b,
        };
    }

    [Theory]
    [InlineData("shl")]
    [InlineData("lshr")]
    [InlineData("ashr")]
    public void AShiftMovesWordsAndBits(string operation)
    {
        int[] counts = [0, 1, 7, 31, 32, 51, 63, 64, 65, 100, 127];
        using var program = Build(
            Of("any", $"  %r = {operation} i128 %a, %b") + string.Concat(counts.Select(count => Of($"by{count}", $"  %r = {operation} i128 %a, {count}"))));
        foreach (var a in s_numbers)
        {
            for (int count = 0; count < 128; count++)
            {
                Assert.Equal(Computed(a, count), Run(program, "any", a, (UInt128)count));
            }

            foreach (int count in counts)
            {
                Assert.Equal(Computed(a, count), Run(program, $"by{count}", a, 0));
            }
        }

        Assert.Empty(Calls(program, "any"));
        Assert.Empty(Calls(program, "by51"));

        UInt128 Computed(UInt128 a, int count) => operation switch
        {
            "shl" => a << count,
            "lshr" => a >> count,
            _ => (UInt128)((Int128)a >> count),
        };
    }

    [Fact]
    public void AComparisonStartsWithTheHigherWords()
    {
        string[] predicates = ["eq", "ne", "ult", "ule", "ugt", "uge", "slt", "sle", "sgt", "sge"];
        (string Name, UInt128 Value)[] constants = [("0", 0), ("-1", UInt128.MaxValue), ("5", 5), ("18446744073709551616", (UInt128)1 << 64)];
        using var program = Build(string.Concat(predicates.Select(predicate =>
            Of(predicate, $"  %c = icmp {predicate} i128 %a, %b\n  %r = select i1 %c, i128 %a, i128 7") +
            Of($"{predicate}.narrow", $"  %x = trunc i128 %a to i64\n  %y = trunc i128 %b to i64\n  %u = zext i64 %x to i128\n  %v = zext i64 %y to i128\n  %c = icmp {predicate} i128 %u, %v\n  %r = zext i1 %c to i128") +
            string.Concat(constants.Select((constant, i) =>
                Of($"{predicate}.by{i}", $"  %c = icmp {predicate} i128 %a, {constant.Name}\n  %r = zext i1 %c to i128") +
                Of($"{predicate}.of{i}", $"  %c = icmp {predicate} i128 {constant.Name}, %a\n  %r = sext i1 %c to i128"))))));
        foreach (string predicate in predicates)
        {
            foreach (var a in s_numbers)
            {
                foreach (var b in s_numbers)
                {
                    Assert.Equal(Holds(predicate, a, b) ? a : 7, Run(program, predicate, a, b));
                    Assert.Equal(Holds(predicate, (ulong)a, (ulong)b) ? 1u : 0, Run(program, $"{predicate}.narrow", a, b));
                }

                foreach (var (i, (name, value)) in constants.Index())
                {
                    Assert.True((Holds(predicate, a, value) ? 1u : 0) == Run(program, $"{predicate}.by{i}", a, 0), $"{a} {predicate} {name}");
                    Assert.True((Holds(predicate, value, a) ? UInt128.MaxValue : 0) == Run(program, $"{predicate}.of{i}", a, 0), $"{name} {predicate} {a}");
                }
            }

            Assert.Empty(Calls(program, predicate));
        }
    }

    private static bool Holds(string predicate, UInt128 a, UInt128 b) => predicate switch
    {
        "eq" => a == b, "ne" => a != b, "ult" => a < b, "ule" => a <= b, "ugt" => a > b, "uge" => a >= b,
        "slt" => (Int128)a < (Int128)b, "sle" => (Int128)a <= (Int128)b, "sgt" => (Int128)a > (Int128)b, _ => (Int128)a >= (Int128)b,
    };

    [Theory]
    [InlineData("zext", "zext", 64)]
    [InlineData("sext", "sext", 64)]
    [InlineData("sext", "zext", 64)]
    [InlineData("zext", "sext", 64)]
    [InlineData("sext", "sext", 32)]
    [InlineData("zext", "zext", 7)]
    [InlineData("sext", "sext", 96)]
    [InlineData("zext", "zext", 96)]
    public void AProductOfNumbersThatWereMadeWiderIsOneOfWords(string first, string second, int bits)
    {
        using var program = Build(
            Of("run", $"  %x = trunc i128 %a to i{bits}\n  %y = trunc i128 %b to i{bits}\n  %u = {first} i{bits} %x to i128\n  %v = {second} i{bits} %y to i128\n  %r = mul i128 %u, %v") +
            Of("high", $"  %x = trunc i128 %a to i{bits}\n  %y = trunc i128 %b to i{bits}\n  %u = {first} i{bits} %x to i128\n  %v = {second} i{bits} %y to i128\n  %p = mul i128 %u, %v\n  %h = ashr i128 %p, 64\n  %t = trunc i128 %h to i64\n  %r = zext i64 %t to i128"));
        foreach (var a in s_numbers)
        {
            foreach (var b in s_numbers)
            {
                var product = Extended(first, a) * Extended(second, b);
                Assert.Equal(product, Run(program, "run", a, b));
                Assert.Equal(product >> 64, Run(program, "high", a, b));
            }
        }

        if (bits <= 64)
        {
            Assert.Equal(["BigMul"], Calls(program, "run"));

            // (no product but the one, where both have a sign or neither has)
            Assert.Equal(first == second ? 0 : 1, MethodCode.Of(program, "run").Count(static code => code == OpCodes.Mul));
        }

        UInt128 Extended(string how, UInt128 value) => how == "zext" ? value << (128 - bits) >> (128 - bits) : (UInt128)((Int128)(value << (128 - bits)) >> (128 - bits));
    }

    [Fact]
    public void AValueIsWholeForWhatTakesItSo()
    {
        using var program = Build(
            """
            declare i128 @llvm.umin.i128(i128, i128)
            declare i128 @llvm.umax.i128(i128, i128)
            declare i128 @llvm.smin.i128(i128, i128)
            declare i128 @llvm.smax.i128(i128, i128)
            define internal i128 @other(i128 %x, i128 %y) noinline {
              %s = xor i128 %x, %y
              %t = mul i128 %s, 3
              ret i128 %t
            }

            """ +
            Of("divided", "  %s = add i128 %a, 5\n  %d = or i128 %b, 1\n  %q = udiv i128 %s, %d\n  %m = srem i128 %s, %d\n  %r = xor i128 %q, %m") +
            Of("called", "  %s = add i128 %a, %b\n  %x = call i128 @other(i128 %s, i128 %b)\n  %y = call i128 @other(i128 %x, i128 340282366920938463463374607431768211455)\n  %r = sub i128 %y, %s") +
            Of("limited", "  %s = add i128 %a, 1\n  %x = call i128 @llvm.umin.i128(i128 %s, i128 %b)\n  %y = call i128 @llvm.smax.i128(i128 %x, i128 %a)\n  %z = call i128 @llvm.umax.i128(i128 %y, i128 9)\n  %r = call i128 @llvm.smin.i128(i128 %z, i128 %s)") +
            Of("narrower", "  %s = add i128 %a, %b\n  %x = trunc i128 %s to i100\n  %y = add i100 %x, 1\n  %r = zext i100 %y to i128") +
            Of("frozen", "  %s = freeze i128 %a\n  %r = add i128 %s, %s") +
            Of("looked", "  %s = add i128 %a, %b\n  store volatile i128 %s, ptr %pr\n  %o = load volatile i128, ptr %pr\n  %r = sub i128 %o, %b"));
        foreach (var a in s_numbers)
        {
            foreach (var b in s_numbers)
            {
                UInt128 by = b | 1, sum = a + 5;
                if (!(by == UInt128.MaxValue && sum == (UInt128)Int128.MinValue))
                {
                    Assert.Equal((sum / by) ^ Signed(static (x, y) => x % y, sum, by), Run(program, "divided", a, b));
                }

                static UInt128 Other(UInt128 x, UInt128 y) => (x ^ y) * 3;
                Assert.Equal(Other(Other(a + b, b), UInt128.MaxValue) - (a + b), Run(program, "called", a, b));
                var limited = UInt128.Max(Signed(Int128.Max, UInt128.Min(a + 1, b), a), 9);
                Assert.Equal(Signed(Int128.Min, limited, a + 1), Run(program, "limited", a, b));
                Assert.Equal((a + b + 1) & (((UInt128)1 << 100) - 1), Run(program, "narrower", a, b));
                Assert.Equal(a + a, Run(program, "frozen", a, b));
                Assert.Equal(a, Run(program, "looked", a, b));
            }
        }
    }

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void AnArgumentIsTheSizeOfAnArray(AddressModel model)
    {
        // Its lower word is there before the array is made, which stands before everything but the variables of a known size
        using var program = Build(
            """
            define internal i64 @sized(i128 %n, i64 %at) noinline {
              %known = alloca [4 x i64], align 16
              %size = trunc i128 %n to i64
              %array = alloca i64, i64 %size, align 16
              %other = alloca [4 x i64], align 16
              call void @fill(ptr %known, i64 4, i64 1000)
              call void @fill(ptr %array, i64 %size, i64 2000)
              call void @fill(ptr %other, i64 4, i64 3000)
              %a = getelementptr i64, ptr %array, i64 %at
              %x = load i64, ptr %a
              %b = getelementptr i64, ptr %known, i64 3
              %y = load i64, ptr %b
              %c = load i64, ptr %other
              %s = add i64 %x, %y
              %t = add i64 %s, %c
              ret i64 %t
            }
            define internal i64 @directly(i128 %n) noinline {
              %size = trunc i128 %n to i64
              %array = alloca i8, i64 %size, align 16
              call void @fill(ptr %array, i64 2, i64 5)
              %x = load i64, ptr %array
              ret i64 %x
            }
            define internal void @fill(ptr %to, i64 %n, i64 %first) noinline {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %j, %loop ]
              %p = getelementptr i64, ptr %to, i64 %i
              %v = add i64 %first, %i
              store i64 %v, ptr %p
              %j = add i64 %i, 1
              %again = icmp ult i64 %j, %n
              br i1 %again, label %loop, label %done
            done:
              ret void
            }
            define i64 @run(i64 %n, i64 %at) {
              %w = zext i64 %n to i128
              %x = call i64 @sized(i128 %w, i64 %at)
              %z = shl i128 %w, 3
              %y = call i64 @directly(i128 %z)
              %r = add i64 %x, %y
              ret i64 %r
            }
            """, model);
        foreach (long size in (long[])[2, 5, 100])
        {
            Assert.Equal(1003 + 2000 + (size - 1) + 3000 + 5, program.Call<long>("run", size, size - 1));
        }
    }

    /// <summary>A function that writes what <paramref name="code"/> has computed of the integers at <c>%p</c>, <c>%v0</c> and so on, as <c>%r</c>.</summary>
    private static string OfMany(string name, int numbers, string code) => $$"""
        define void @{{name}}(ptr %p, ptr %pr) {
        {{string.Join("\n", Enumerable.Range(0, numbers).Select(static i => $"  %p{i} = getelementptr i128, ptr %p, i64 {i}\n  %v{i} = load i128, ptr %p{i}, align 16"))}}
        {{code}}
          store i128 %r, ptr %pr, align 16
          ret void
        }

        """;

    /// <summary>Sums of a number of values in any order, the last one of which is <c>%r</c>.</summary>
    private static string SumInAnyOrder(List<string> values, Random random)
    {
        var code = new StringBuilder();
        for (int i = 0; values.Count > 1; i++)
        {
            string Next()
            {
                int at = random.Next(values.Count);
                string value = values[at];
                values.RemoveAt(at);
                return value;
            }

            string sum = values.Count == 2 ? "%r" : $"%s{i}";
            code.AppendLine($"  {sum} = add i128 {Next()}, {Next()}");
            values.Add(sum);
        }

        return code.ToString();
    }

    [Theory]
    [InlineData(3, 2)]
    [InlineData(4, 0)]
    [InlineData(5, 0)]
    [InlineData(8, 0)]
    [InlineData(9, 0)]
    [InlineData(16, 0)]
    [InlineData(17, 0)]
    [InlineData(100, 0)]
    public void ASumOfManyFindsAllThatIsCarriedAtOnce(int numbers, int comparisons)
    {
        var random = new Random(numbers);
        string[] orders =
        [
            string.Concat(Enumerable.Range(1, numbers - 1).Select(i => $"  {(i == numbers - 1 ? "%r" : $"%s{i}")} = add i128 {(i == 1 ? "%v0" : $"%s{i - 1}")}, %v{i}\n")),
            .. Enumerable.Range(0, 6).Select(_ => SumInAnyOrder([.. Enumerable.Range(0, numbers).Select(static i => $"%v{i}")], random)),
        ];
        using var program = Build(string.Concat(orders.Select((code, i) => OfMany($"sum{i}", numbers, code))));
        ulong[] words = [0, 1, 2, long.MaxValue, 1UL << 63, ulong.MaxValue - 1, ulong.MaxValue, ulong.MaxValue];
        var values = new UInt128[numbers + 1];
        for (int round = 0; round < 200; round++)
        {
            foreach (ref var value in values.AsSpan())
            {
                value = round switch
                {
                    0 => 0,
                    1 => UInt128.MaxValue,
                    2 => ulong.MaxValue,
                    < 100 => new(words[random.Next(words.Length)], words[random.Next(words.Length)]),
                    _ => new((ulong)random.NextInt64(), (ulong)random.NextInt64() << random.Next(2)),
                };
            }

            var expected = values[..numbers].Aggregate(UInt128.Zero, static (sum, value) => sum + value);
            fixed (UInt128* at = values)
            {
                for (int i = 0; i < orders.Length; i++)
                {
                    program.Call($"sum{i}", (nint)at, (nint)(at + numbers));
                    Assert.Equal(expected, at[numbers]);
                    at[numbers] = 0;
                }
            }
        }

        Assert.All(orders.Index(), order => Assert.Equal(comparisons, MethodCode.Of(program, $"sum{order.Index}").Count(static code => code == OpCodes.Clt_Un)));
    }

    [Fact]
    public void ASumOfManyMayHaveConstantsWordsAndPartsThatOthersTake()
    {
        // (of which %s2 is taken twice, so that what is added after it is a sum of its own)
        using var program = Build(
            OfMany("run", 3, """
                  %n = trunc i128 %v1 to i64
                  %w = zext i64 %n to i128
                  %s0 = add i128 %v0, %w
                  %s1 = add i128 %s0, 340282366920938463463374607431768211455
                  %s2 = add i128 %s1, %v2
                  %s3 = add i128 %s2, %v2
                  %s4 = add i128 %s3, %w
                  %s5 = add i128 18446744073709551615, %s4
                  %s6 = add i128 %s5, %s2
                  %s7 = add i128 %s6, %s6
                  %r = add i128 %s7, %v0
                """));
        var random = new Random(1);
        UInt128* at = stackalloc UInt128[4];
        for (int round = 0; round < 1000; round++)
        {
            for (int i = 0; i < 3; i++)
            {
                at[i] = s_numbers[random.Next(s_numbers.Length)];
            }

            UInt128 w = (ulong)at[1], s2 = at[0] + w + UInt128.MaxValue + at[2], s6 = s2 + at[2] + w + ulong.MaxValue + s2;
            program.Call("run", (nint)at, (nint)(at + 3));
            Assert.Equal(s6 + s6 + at[0], at[3]);
        }
    }

    /// <summary>What is carried from one digit to the next is what they wait for: it is added with the others, but makes no sum one of many.</summary>
    [Theory]
    [InlineData(3, "%high", 5)]
    [InlineData(4, "%high", 0)]
    [InlineData(3, "%part", 5)]
    [InlineData(4, "%part", 0)]
    [InlineData(3, "%v0", 0)]
    public void WhatComesOfAnotherSumDoesNotCount(int each, string last, int comparisons)
    {
        string Sum(string name) => string.Concat(Enumerable.Range(1, each - 1).Select(i => $"  %{name}{i} = add i128 {(i == 1 ? "%v0" : $"%{name}{i - 1}")}, %v{i}\n"));
        using var program = Build(OfMany("run", 4, $"""
            {Sum("a")}
              %high = lshr i128 %a{each - 1}, 44
              %part = and i128 %high, 18446744073709551615
            {Sum("b")}
              %r = add i128 %b{each - 1}, {last}
            """));
        UInt128* at = stackalloc UInt128[5];
        var random = new Random(2);
        for (int round = 0; round < 1000; round++)
        {
            UInt128 sum = 0;
            for (int i = 0; i < 4; i++)
            {
                at[i] = s_numbers[random.Next(s_numbers.Length)];
                sum += i < each ? at[i] : 0;
            }

            program.Call("run", (nint)at, (nint)(at + 4));
            Assert.Equal(sum + (last switch { "%high" => sum >> 44, "%part" => (ulong)(sum >> 44), _ => at[0] }), at[4]);
        }

        Assert.Equal(comparisons, MethodCode.Of(program, "run").Count(static code => code == OpCodes.Clt_Un));
    }

    /// <summary>LLVM has all products before the first sum, and many of their words would be held at once. A few of them are no trouble.</summary>
    [Theory]
    [InlineData(8, true)]
    [InlineData(4, true)]
    [InlineData(2, false)]
    public void AProductOfASumOfManyIsComputedWhereItIsAdded(int each, bool isBetween)
    {
        string Product(int i) => $"  %x{i} = zext i64 %w{i % 4} to i128\n  %y{i} = zext i64 %w{i / 4} to i128\n  %m{i} = mul nuw i128 %x{i}, %y{i}\n";
        string Sum(int from) => string.Concat(Enumerable.Range(1, each - 1).Select(i => $"  %s{from + i} = add i128 {(i == 1 ? $"%m{from}" : $"%s{from + i - 1}")}, %m{from + i}\n"));
        using var program = Build(OfMany("run", 4, $"""
            {string.Concat(Enumerable.Range(0, 4).Select(static i => $"  %w{i} = trunc i128 %v{i} to i64\n"))}
            {string.Concat(Enumerable.Range(0, 2 * each).Select(Product))}
            {Sum(0)}
            {Sum(each)}
              %over = lshr i128 %s{each - 1}, 51
              %r = add i128 %s{(2 * each) - 1}, %over
            """));
        UInt128* at = stackalloc UInt128[5];
        (at[0], at[1], at[2], at[3]) = (ulong.MaxValue, 0x123456789ABCDEF, ulong.MaxValue - 5, 1UL << 63);
        UInt128 low = 0, high = 0;
        for (int i = 0; i < 2 * each; i++)
        {
            (i < each ? ref low : ref high) += at[i % 4] * at[i / 4];
        }

        program.Call("run", (nint)at, (nint)(at + 4));
        Assert.Equal(high + (low >> 51), at[4]);
        OpCode[] code = [.. MethodCode.Of(program, "run")];
        int[] products = [.. code.Index().Where(static c => c.Item == OpCodes.Call).Select(static c => c.Index)];
        Assert.Equal(2 * each, products.Length);
        Assert.Equal(isBetween, code[products[each - 1]..products[each]].Contains(OpCodes.Shr_Un));
    }

    [Fact]
    public void ValuesChangePlacesInALoop()
    {
        using var program = Build(
            """
            define void @run(ptr %pa, ptr %pb, ptr %pr, i64 %n) {
            entry:
              %a = load i128, ptr %pa, align 16
              %b = load i128, ptr %pb, align 16
              br label %loop
            loop:
              %x = phi i128 [ %a, %entry ], [ %y, %loop ]
              %y = phi i128 [ %b, %entry ], [ %x, %loop ]
              %i = phi i64 [ 0, %entry ], [ %j, %loop ]
              %j = add i64 %i, 1
              %again = icmp ule i64 %j, %n
              br i1 %again, label %loop, label %done
            done:
              %twice = shl i128 %y, 1
              %r = sub i128 %x, %twice
              store i128 %r, ptr %pr, align 16
              ret void
            }
            """);
        UInt128 a = new(5, 0x123456789ABCDEF0), b = new(ulong.MaxValue, 7), result = 0;
        for (long n = 0; n < 4; n++)
        {
            program.Call("run", (nint)(&a), (nint)(&b), (nint)(&result), n);
            Assert.Equal(n % 2 == 0 ? a - (b << 1) : b - (a << 1), result);
        }
    }

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void ALoopCarriesBothWords(AddressModel model)
    {
        // A sum of products, as those of large numbers are, of which the carry goes on; and one that ends by all 128 bits
        using var program = Build(
            """
            define i64 @run(i64 %pa, i64 %n, i64 %by, i64 %to) {
            entry:
              %a = inttoptr i64 %pa to ptr
              %pr = inttoptr i64 %to to ptr
              %any = icmp sgt i64 %n, 0
              br i1 %any, label %loop, label %done
            loop:
              %i = phi i64 [ 0, %entry ], [ %j, %loop ]
              %carry = phi i128 [ 0, %entry ], [ %over, %loop ]
              %all = phi i128 [ 340282366920938463463374607431768211455, %entry ], [ %sum, %loop ]
              %p = getelementptr i64, ptr %a, i64 %i
              %x = load i64, ptr %p
              %u = zext i64 %x to i128
              %v = zext i64 %by to i128
              %product = mul nuw i128 %u, %v
              %t = add i128 %product, %carry
              %low = trunc i128 %t to i64
              store i64 %low, ptr %p
              %over = lshr i128 %t, 64
              %sum = add i128 %all, %t
              %j = add i64 %i, 1
              %again = icmp slt i64 %j, %n
              br i1 %again, label %loop, label %done
            done:
              %last = phi i128 [ 0, %entry ], [ %over, %loop ]
              %total = phi i128 [ 0, %entry ], [ %sum, %loop ]
              store i128 %total, ptr %pr, align 8
              %r = trunc i128 %last to i64
              ret i64 %r
            }
            """, model);
        ulong[] numbers = [ulong.MaxValue, ulong.MaxValue, 1, 0, 0x123456789ABCDEF0, ulong.MaxValue - 1, 77];
        foreach (ulong by in (ulong[])[0, 1, 10, ulong.MaxValue])
        {
            var expected = new ulong[numbers.Length];
            UInt128 carry = 0, sum = UInt128.MaxValue;
            for (int i = 0; i < numbers.Length; i++)
            {
                var t = ((UInt128)numbers[i] * by) + carry;
                expected[i] = (ulong)t;
                sum += t;
                carry = t >> 64;
            }

            var made = new ulong[numbers.Length + 2];
            numbers.CopyTo(made, 0);
            long last;
            if (model == AddressModel.Host)
            {
                fixed (ulong* at = made)
                {
                    last = program.Call<long>("run", (long)at, (long)numbers.Length, (long)by, (long)(at + numbers.Length));
                }
            }
            else
            {
                const long At = 1 << 20;
                var memory = new Span<ulong>((void*)(program.Base + (nint)At), made.Length);
                made.CopyTo(memory);
                last = program.Call<long>("run", At, (long)numbers.Length, (long)by, At + (numbers.Length * 8));
                memory.CopyTo(made);
            }

            Assert.Equal((long)carry, last);
            Assert.Equal(expected, made[..numbers.Length]);
            Assert.Equal(sum, new UInt128(made[^1], made[^2]));
        }

        Assert.DoesNotContain(Calls(program, "run"), static name => name.Contains("128", StringComparison.Ordinal) || name.StartsWith("op_", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RandomComputationsGiveWhatTheRuntimesTypeDoes(int seed)
    {
        var random = new Random(seed);
        var functions = new List<Func<UInt128, UInt128, UInt128>>();
        var ir = new StringBuilder();
        for (int f = 0; f < 60; f++)
        {
            var values = new List<(string Name, Func<UInt128, UInt128, UInt128> Of)> { ("%a", static (a, _) => a), ("%b", static (_, b) => b) };
            var code = new StringBuilder();
            for (int i = 0; i < 14; i++)
            {
                var (x, ofX) = Any();
                var (y, ofY) = Any();
                var (z, ofZ) = Any();
                string name = $"%v{i}";
                int count = random.Next(128), bits = (int[])[1, 8, 31, 32, 33, 63, 64] is var widths ? widths[random.Next(widths.Length)] : 0;
                var mask = ((UInt128)1 << bits) - 1;
                switch (random.Next(13))
                {
                    case 0: Add($"add i128 {x}, {y}", (a, b) => ofX(a, b) + ofY(a, b)); break;
                    case 1: Add($"sub i128 {x}, {y}", (a, b) => ofX(a, b) - ofY(a, b)); break;
                    case 2: Add($"mul i128 {x}, {y}", (a, b) => ofX(a, b) * ofY(a, b)); break;
                    case 3: Add($"and i128 {x}, {y}", (a, b) => ofX(a, b) & ofY(a, b)); break;
                    case 4: Add($"or i128 {x}, {y}", (a, b) => ofX(a, b) | ofY(a, b)); break;
                    case 5: Add($"xor i128 {x}, {y}", (a, b) => ofX(a, b) ^ ofY(a, b)); break;
                    case 6: Add($"shl i128 {x}, {count}", (a, b) => ofX(a, b) << count); break;
                    case 7: Add($"lshr i128 {x}, {count}", (a, b) => ofX(a, b) >> count); break;
                    case 8: Add($"ashr i128 {x}, {count}", (a, b) => (UInt128)((Int128)ofX(a, b) >> count)); break;
                    case 9:
                    {
                        string predicate = (string[])["eq", "ne", "ult", "ule", "ugt", "uge", "slt", "sle", "sgt", "sge"] is var all ? all[random.Next(all.Length)] : "";
                        code.AppendLine($"  %c{i} = icmp {predicate} i128 {x}, {y}");
                        Add($"select i1 %c{i}, i128 {z}, i128 {x}", (a, b) => Holds(predicate, ofX(a, b), ofY(a, b)) ? ofZ(a, b) : ofX(a, b));
                        break;
                    }

                    case 10:
                        code.AppendLine($"  %t{i} = trunc i128 {x} to i{bits}");
                        Add($"zext i{bits} %t{i} to i128", (a, b) => ofX(a, b) & mask);
                        break;
                    case 11:
                        code.AppendLine($"  %t{i} = trunc i128 {x} to i{bits}");
                        Add($"sext i{bits} %t{i} to i128", (a, b) => (UInt128)((Int128)(ofX(a, b) << (128 - bits)) >> (128 - bits)));
                        break;
                    default:
                        code.AppendLine($"  %m{i} = and i128 {y}, 127");
                        Add($"shl i128 {x}, %m{i}", (a, b) => ofX(a, b) << (int)(ofY(a, b) & 127));
                        break;
                }

                void Add(string operation, Func<UInt128, UInt128, UInt128> of)
                {
                    code.AppendLine($"  {name} = {operation}");
                    values.Add((name, of));
                }
            }

            ir.Append(Of($"f{f}", code + $"  %r = add i128 {values[^1].Name}, {values[^2].Name}"));
            var (last, before) = (values[^1].Of, values[^2].Of);
            functions.Add((a, b) => last(a, b) + before(a, b));

            (string Name, Func<UInt128, UInt128, UInt128> Of) Any()
            {
                if (random.Next(5) > 0)
                {
                    return values[random.Next(values.Count)];
                }

                var constant = s_numbers[random.Next(s_numbers.Length)];
                return (constant.ToString(), (_, _) => constant);
            }
        }

        using var program = Build(ir.ToString());
        foreach (var (f, expected) in functions.Index())
        {
            for (int i = 0; i < 24; i++)
            {
                UInt128 a = s_numbers[i], b = s_numbers[random.Next(s_numbers.Length)];
                Assert.True(expected(a, b) == Run(program, $"f{f}", a, b), $"f{f} of {a} and {b}: {expected(a, b)} for {Run(program, $"f{f}", a, b)}");
            }
        }
    }
}
