using System.Reflection;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Wasm.Tests;

/// <summary>
/// The code of an object: the control flow of WebAssembly (blocks, loops, branches with and without values) and its
/// instructions on numbers, each run as a program compiled from it and held against what a WebAssembly engine
/// gives for the same object.
/// </summary>
public sealed class WasmCodeTests : IClassFixture<WasmCodeTests.Compiled>
{
    private const string Assembly =
        """
        	.functype	twice (i32) -> (i32)
        	.functype	note (i32) -> ()
        	.tabletype	__indirect_function_table, funcref

        	.section	.text,"",@

        	# A loop with locals that change in it: n + (n - 1) + ... + 1
        	.globl	sum_to
        sum_to:
        	.functype	sum_to (i32) -> (i32)
        	.local i32
        	block
        	loop
        	local.get	0
        	i32.eqz
        	br_if	1
        	local.get	1
        	local.get	0
        	i32.add
        	local.set	1
        	local.get	0
        	i32.const	1
        	i32.sub
        	local.set	0
        	br	0
        	end_loop
        	end_block
        	local.get	1
        	end_function

        	# An if with a value on each side
        	.globl	sign
        sign:
        	.functype	sign (i32) -> (i32)
        	local.get	0
        	i32.const	0
        	i32.lt_s
        	if	i32
        	i32.const	-1
        	else
        	local.get	0
        	i32.const	0
        	i32.gt_s
        	end_if
        	end_function

        	# An if without an else, which changes a local on one way only
        	.globl	at_most_ten
        at_most_ten:
        	.functype	at_most_ten (i32) -> (i32)
        	local.get	0
        	i32.const	10
        	i32.gt_s
        	if
        	i32.const	10
        	local.set	0
        	end_if
        	local.get	0
        	end_function

        	# A table of branches, a branch that carries a value out of a block, and a return in the middle
        	.globl	pick
        pick:
        	.functype	pick (i32) -> (i32)
        	block	i32
        	block
        	block
        	block
        	local.get	0
        	br_table	{0, 1, 2, 0}
        	end_block
        	i32.const	10
        	return
        	end_block
        	i32.const	20
        	br	1
        	end_block
        	i32.const	30
        	end_block
        	i32.const	1
        	i32.add
        	end_function

        	# Two loops, one in the other, and code after a branch that is never run
        	.globl	product
        product:
        	.functype	product (i32, i32) -> (i32)
        	.local i32, i32
        	block
        	loop
        	local.get	0
        	i32.eqz
        	br_if	1
        	local.get	1
        	local.set	3
        	block
        	loop
        	local.get	3
        	i32.eqz
        	br_if	1
        	local.get	2
        	i32.const	1
        	i32.add
        	local.set	2
        	local.get	3
        	i32.const	1
        	i32.sub
        	local.set	3
        	br	0
        	i32.const	7
        	local.set	2
        	end_loop
        	end_block
        	local.get	0
        	i32.const	1
        	i32.sub
        	local.set	0
        	br	0
        	unreachable
        	end_loop
        	end_block
        	local.get	2
        	end_function

        	# What clang makes at -O0 of a switch whose default is a trap
        	.globl	one_of_three
        one_of_three:
        	.functype	one_of_three (i32) -> (i32)
        	block
        	block
        	block
        	block
        	local.get	0
        	br_table 	{0, 1, 2, 3}
        	end_block
        	i32.const	7
        	return
        	end_block
        	i32.const	11
        	return
        	end_block
        	i32.const	13
        	return
        	end_block
        	unreachable
        	end_function

        	# A conditional branch that carries a value, which stays on the stack where the branch is not taken:
        	# the first power of two that is not below the argument
        	.globl	power_of_two
        power_of_two:
        	.functype	power_of_two (i32) -> (i32)
        	.local i32
        	i32.const	1
        	local.set	1
        	block	i32
        	loop
        	local.get	1
        	local.get	1
        	local.get	0
        	i32.ge_u
        	br_if	1
        	drop
        	local.get	1
        	i32.const	1
        	i32.shl
        	local.set	1
        	br	0
        	end_loop
        	unreachable
        	end_block
        	end_function

        	# A value that stays on the stack over a block and a loop
        	.globl	over_a_block
        over_a_block:
        	.functype	over_a_block (i32) -> (i32)
        	i32.const	1000
        	block
        	local.get	0
        	i32.eqz
        	br_if	0
        	local.get	0
        	call	note
        	end_block
        	loop
        	local.get	0
        	i32.const	1
        	i32.add
        	local.tee	0
        	i32.const	5
        	i32.lt_s
        	br_if	0
        	end_loop
        	local.get	0
        	i32.add
        	end_function

        	.globl	larger
        larger:
        	.functype	larger (i64, i64) -> (i64)
        	local.get	0
        	local.get	1
        	local.get	0
        	local.get	1
        	i64.gt_s
        	i64.select
        	end_function

        	# A call through the table, of a function this object names and of one it is given
        	.globl	apply_twice
        apply_twice:
        	.functype	apply_twice (i32) -> (i32)
        	local.get	0
        	i32.const	twice
        	call_indirect	(i32) -> (i32)
        	end_function

        	.globl	apply
        apply:
        	.functype	apply (i32, i32) -> (i32)
        	local.get	1
        	local.get	0
        	call_indirect	(i32) -> (i32)
        	end_function

        	# Calls that return, by name in an if and through the table, with code behind them that is never run. Each
        	# function takes other parameters than the one it calls
        	.globl	count_down
        count_down:
        	.functype	count_down (i32, i32) -> (i32)
        	local.get	0
        	if
        	local.get	0
        	i32.const	1
        	i32.sub
        	i64.const	1
        	i64.const	2
        	i64.const	3
        	i64.const	4
        	i64.const	5
        	i64.const	6
        	i64.const	7
        	local.get	1
        	return_call	count_down_with
        	i32.const	7
        	local.set	1
        	end_if
        	local.get	1
        	end_function

        count_down_with:
        	.functype	count_down_with (i32, i64, i64, i64, i64, i64, i64, i64, i32) -> (i32)
        	local.get	0
        	local.get	8
        	local.get	7
        	i32.wrap_i64
        	i32.add
        	i32.const	count_down
        	return_call_indirect	(i32, i32) -> (i32)
        	i32.const	7
        	end_function

        	# The count of a shift is taken modulo the width, and so is a rotation's
        	.globl	shifts
        shifts:
        	.functype	shifts (i32, i32) -> (i32)
        	local.get	0
        	local.get	1
        	i32.shl
        	local.get	0
        	local.get	1
        	i32.shr_u
        	i32.xor
        	local.get	0
        	local.get	1
        	i32.rotl
        	i32.add
        	end_function

        	.globl	shifts64
        shifts64:
        	.functype	shifts64 (i64, i64) -> (i64)
        	local.get	0
        	local.get	1
        	i64.shl
        	local.get	0
        	local.get	1
        	i64.shr_s
        	i64.xor
        	local.get	0
        	local.get	1
        	i64.rotr
        	i64.add
        	end_function

        	.globl	bits
        bits:
        	.functype	bits (i32, i64) -> (i64)
        	local.get	0
        	i32.clz
        	local.get	0
        	i32.ctz
        	i32.const	8
        	i32.shl
        	i32.or
        	local.get	0
        	i32.popcnt
        	i32.const	16
        	i32.shl
        	i32.or
        	i64.extend_i32_u
        	local.get	1
        	i64.clz
        	local.get	1
        	i64.ctz
        	i64.const	8
        	i64.shl
        	i64.or
        	local.get	1
        	i64.popcnt
        	i64.const	16
        	i64.shl
        	i64.or
        	i64.const	32
        	i64.shl
        	i64.or
        	end_function

        	# Numbers with a fraction: the smaller and the larger as WebAssembly has them, and the nearest integer
        	.globl	smaller
        smaller:
        	.functype	smaller (f64, f64) -> (f64)
        	local.get	0
        	local.get	1
        	f64.min
        	end_function

        	.globl	largest_of
        largest_of:
        	.functype	largest_of (f32, f32) -> (f32)
        	local.get	0
        	local.get	1
        	f32.max
        	end_function

        	.globl	nearest
        nearest:
        	.functype	nearest (f64) -> (f64)
        	local.get	0
        	f64.nearest
        	end_function

        	.globl	root_of_sum
        root_of_sum:
        	.functype	root_of_sum (f32, f64) -> (f64)
        	local.get	0
        	f64.promote_f32
        	local.get	1
        	f64.add
        	f64.sqrt
        	f64.const	0.5
        	f64.copysign
        	f64.const	-2.5
        	f64.abs
        	f64.mul
        	end_function

        	.globl	whole
        whole:
        	.functype	whole (f64) -> (i32)
        	local.get	0
        	f64.floor
        	i32.trunc_f64_s
        	local.get	0
        	f64.ceil
        	f64.trunc
        	i64.trunc_f64_s
        	i32.wrap_i64
        	i32.const	100
        	i32.mul
        	i32.add
        	end_function

        	.globl	pages
        pages:
        	.functype	pages () -> (i32)
        	memory.size	0
        	end_function
        """;

    private const string C =
        """
        int noted;
        int twice(int value) { return value * 2; }
        int thrice(int value) { return value * 3; }
        void note(int value) { noted += value; }
        int (*address_of_thrice(void))(int) { return thrice; }
        """;

    /// <summary>The object and the C beside it, compiled once for all the tests.</summary>
    public sealed class Compiled : IDisposable
    {
        public CompiledProgram Program { get; } = CompiledProgram.Build(
        [
            WasmObjectReader.Read(Clang.Run(Assembly, "input.S", ["-mtail-call", "-Wa,--no-type-check"], Clang.Triple32), "input.S"),
            Clang.CompileToModule(C, Clang.Triple32, []),
        ]);

        public void Dispose() => Program.Dispose();
    }

    private readonly CompiledProgram _program;

    public WasmCodeTests(Compiled compiled) => _program = compiled.Program;

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(10, 55)]
    [InlineData(100, 5050)]
    public void RunsALoopWhoseLocalsChange(int count, int sum) => Assert.Equal(sum, _program.Call<int>("sum_to", count));

    [Theory]
    [InlineData(-5, -1)]
    [InlineData(0, 0)]
    [InlineData(7, 1)]
    public void TakesTheValueOfTheSideOfAnIfThatRan(int value, int sign) => Assert.Equal(sign, _program.Call<int>("sign", value));

    [Theory]
    [InlineData(3, 3)]
    [InlineData(10, 10)]
    [InlineData(11, 10)]
    [InlineData(1000, 10)]
    [InlineData(-4, -4)]
    public void KeepsALocalWhereAnIfWithoutAnElseDidNotRun(int value, int result) =>
        Assert.Equal(result, _program.Call<int>("at_most_ten", value));

    [Theory]
    [InlineData(0, 10)]
    [InlineData(1, 21)]
    [InlineData(2, 31)]
    [InlineData(3, 10)]
    [InlineData(4, 10)]
    [InlineData(-1, 10)]
    public void BranchesByATableAndCarriesAValueOutOfABlock(int index, int result) =>
        Assert.Equal(result, _program.Call<int>("pick", index));

    /// <summary>WebAssembly's <c>unreachable</c> is an instruction that stops the program, not a place that nothing comes to.</summary>
    [Fact]
    public void BranchesByATableToATrap()
    {
        Assert.Equal([7, 11, 13], Enumerable.Range(0, 3).Select(index => _program.Call<int>("one_of_three", index)));
        Assert.All([3, 5, 100, -1], index => Assert.Throws<TrapException>(() => _program.Call<int>("one_of_three", index)));
    }

    [Theory]
    [InlineData(6, 7, 42)]
    [InlineData(0, 9, 0)]
    [InlineData(9, 0, 0)]
    [InlineData(12, 12, 144)]
    public void RunsALoopInALoopAndPassesOverCodeThatIsNeverRun(int left, int right, int product) =>
        Assert.Equal(product, _program.Call<int>("product", left, right));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(100, 128)]
    [InlineData(1024, 1024)]
    [InlineData(1025, 2048)]
    public void CarriesAValueByAConditionalBranch(int value, int power) =>
        Assert.Equal(power, _program.Call<int>("power_of_two", value));

    [Fact]
    public void KeepsAValueOnTheStackOverABlockAndALoop()
    {
        long noted = _program.AddressOf("noted");
        _program.Memory.WriteInt32(noted, 0);

        Assert.Equal(1005, _program.Call<int>("over_a_block", 0));
        Assert.Equal(1005, _program.Call<int>("over_a_block", 3));
        Assert.Equal(1010, _program.Call<int>("over_a_block", 9));

        // The block's call is passed over where the argument is zero
        Assert.Equal(12, _program.Memory.ReadInt32(noted));
    }

    [Theory]
    [InlineData(3L, -4L, 3L)]
    [InlineData(-3L, 4L, 4L)]
    [InlineData(long.MaxValue, long.MinValue, long.MaxValue)]
    public void Selects(long left, long right, long larger) => Assert.Equal(larger, _program.Call<long>("larger", left, right));

    [Fact]
    public void CallsThroughTheTable()
    {
        Assert.Equal(42, _program.Call<int>("apply_twice", 21));
        Assert.Equal(42, _program.Call<int>("apply", _program.Call<int>("address_of_thrice"), 14));
    }

    /// <summary>
    /// A function that is more than the JIT optimizes is several methods. It gives its frame back by its own instructions, which is no reason to leave it whole.
    /// </summary>
    [Fact]
    public void AFunctionWithAFrameMayBeSeveralMethods()
    {
        string cases = string.Concat(Enumerable.Range(0, 24).Select(static k => $"case {k}: {string.Concat(Enumerable.Range(k, 8).Select(static i => $"x = x * {i + 3} ^ x >> {(i % 7) + 1};"))} at[x & 7] += {k}; break;\n"));
        string source = $$"""
            __attribute__((noinline)) static unsigned f(int op, unsigned x, int times)
            {
                volatile unsigned at[8] = { 1, 2, 3, 4, 5, 6, 7, 8 };
                while (times-- > 0) switch ((op + times) % 24) { {{cases}} }
                return x + at[0] * 3 + at[5];
            }
            __attribute__((visibility("default"))) unsigned run(int op) { return f(op, op * 77 + 1, 5) ^ f(op, 3, 2); }
            """;
        byte[] compiled = Clang.Run(source, "input.c", ["-O1"], Clang.Triple32);
        CompiledProgram Build(int instructions) => CompiledProgram.Build([WasmObjectReader.Read(compiled, "input.o")], new CompiledProgram.Options
        {
            Compile = options => (options.MethodLimits.Instructions, options.MethodLimits.SmallestPart) = (instructions, 12),
        });

        using var whole = Build(20_000);
        using var parted = Build(1200);
        Assert.Equal(0, Parts(whole));
        Assert.NotEqual(0, Parts(parted));
        for (int op = 0; op < 24; op++)
        {
            Assert.Equal((op, whole.Call<int>("run", op)), (op, parted.Call<int>("run", op)));
        }

        static int Parts(CompiledProgram program) => program.Assembly.GetTypes()
            .Sum(static type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Count(static method => method.Name.Contains('$', StringComparison.Ordinal)));
    }

    /// <summary>
    /// Where pointers have 64 bits the instruction still takes 32: a pointer that is an address of the host is found by its lower half.
    /// </summary>
    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void CallsThroughTheLowerHalfOfAPointer(AddressModel model)
    {
        using var program = CompiledProgram.Build(
            [
                WasmObjectReader.Read(
                    Clang.Run(
                        """
                        	.functype	twice (i32) -> (i32)
                        	.tabletype	__indirect_function_table, funcref
                        	.section	.text,"",@

                        	.globl	apply
                        apply:
                        	.functype	apply (i64, i32) -> (i32)
                        	local.get	1
                        	local.get	0
                        	i32.wrap_i64
                        	call_indirect	(i32) -> (i32)
                        	end_function

                        	.globl	apply_half
                        apply_half:
                        	.functype	apply_half (i32, i32) -> (i32)
                        	local.get	1
                        	local.get	0
                        	call_indirect	(i32) -> (i32)
                        	end_function

                        	# The function that is called is another one after the first round
                        	.globl	apply_by_turns
                        apply_by_turns:
                        	.functype	apply_by_turns (i64, i64, i32) -> (i32)
                        	.local	i32, i32
                        	local.get	0
                        	i32.wrap_i64
                        	local.set	3
                        	i32.const	1
                        	local.set	4
                        	loop
                        	local.get	4
                        	local.get	3
                        	call_indirect	(i32) -> (i32)
                        	local.set	4
                        	local.get	1
                        	i32.wrap_i64
                        	local.set	3
                        	local.get	2
                        	i32.const	1
                        	i32.sub
                        	local.tee	2
                        	br_if	0
                        	end_loop
                        	local.get	4
                        	end_function
                        """,
                        "input.S",
                        ["-Wa,--no-type-check"],
                        Clang.Triple),
                    "input.S"),
                Clang.CompileToModule(C + " long number_of(int i) { return (long)(i == 2 ? twice : thrice); }", Clang.Triple, []),
            ],
            new CompiledProgram.Options { Link = options => options.AddressModel = model });
        long twice = program.Call<long>("number_of", 2), thrice = program.Call<long>("number_of", 3);

        Assert.Equal(42, program.Call<int>("apply", twice, 21));
        Assert.Equal(42, program.Call<int>("apply", thrice, 14));
        Assert.Equal(42, program.Call<int>("apply", twice ^ (1L << 56), 21));
        Assert.Equal(42, program.Call<int>("apply_half", (int)twice, 21));
        Assert.Equal(42, program.Call<int>("apply_half", (int)thrice, 14));
        Assert.Equal(18, program.Call<int>("apply_by_turns", twice, thrice, 3));

        // (null, and what is of no function's type: the data)
        if (model == AddressModel.Host)
        {
            Assert.Throws<NullReferenceException>(() => program.Call<int>("apply", 0L, 1));
            Assert.Throws<NullReferenceException>(() => program.Call<int>("apply_half", 0, 1));
        }
        else
        {
            Assert.Throws<TrapException>(() => program.Call<int>("apply", 0L, 1));
            Assert.Throws<TrapException>(() => program.Call<int>("apply_half", 0, 1));
        }
    }

    [Fact]
    public void ACallThatReturnsGivesUpItsFrame() => Assert.Equal(7_000_003, _program.Call<int>("count_down", 1_000_000, 3));

    [Theory]
    [InlineData(0x12345678, 4, 1168869992)]
    [InlineData(0x12345678, 36, 1168869992)]
    [InlineData(-2, 31, int.MinValue)]
    [InlineData(1, 32, 1)]
    public void TakesTheCountOfAShiftModuloTheWidth(int value, int count, int result) =>
        Assert.Equal(result, _program.Call<int>("shifts", value, count));

    [Theory]
    [InlineData(0x123456789abcdef0, 8L, 2618422221707610556)]
    [InlineData(0x123456789abcdef0, 72L, 2618422221707610556)]
    [InlineData(-2L, 63L, -4L)]
    public void TakesTheCountOfAShiftOf64BitsModuloTheWidth(long value, long count, long result) =>
        Assert.Equal(result, _program.Call<long>("shifts64", value, count));

    [Theory]
    [InlineData(0, 0L, 0x0000_4040_0000_2020)]
    [InlineData(1, 1L, 0x0001_003F_0001_001F)]
    [InlineData(0x00f00000, 0x0000f00000000000, 0x0004_2C10_0004_1408)]
    [InlineData(-1, -1L, 0x0040_0000_0020_0000)]
    public void CountsBits(int narrow, long wide, long counts) => Assert.Equal(counts, _program.Call<long>("bits", narrow, wide));

    [Fact]
    public void TakesTheSmallerAndTheLargerAsWebAssemblyHasThem()
    {
        Assert.Equal(-2.5, _program.Call<double>("smaller", 1.5, -2.5));
        Assert.Equal(1.5f, _program.Call<float>("largest_of", 1.5f, -2.5f));

        // One that is no number makes the result none, and the zero below zero is the smaller of the two zeros
        Assert.True(double.IsNaN(_program.Call<double>("smaller", double.NaN, 1.0)));
        Assert.True(float.IsNaN(_program.Call<float>("largest_of", 3f, float.NaN)));
        Assert.True(double.IsNegative(_program.Call<double>("smaller", 0.0, -0.0)));
        Assert.False(float.IsNegative(_program.Call<float>("largest_of", -0f, 0f)));
    }

    [Theory]
    [InlineData(0.5, 0.0)]
    [InlineData(1.5, 2.0)]
    [InlineData(2.5, 2.0)]
    [InlineData(-1.5, -2.0)]
    [InlineData(2.4999, 2.0)]
    [InlineData(1e300, 1e300)]
    public void RoundsToTheNearestWithTiesToTheEven(double value, double nearest) =>
        Assert.Equal(nearest, _program.Call<double>("nearest", value));

    [Fact]
    public void ComputesWithNumbersThatHaveAFraction()
    {
        Assert.Equal(5.0, _program.Call<double>("root_of_sum", 1.5f, 2.5));
        Assert.Equal(10.0, _program.Call<double>("root_of_sum", 7f, 9.0));

        Assert.Equal(302, _program.Call<int>("whole", 2.5));
        Assert.Equal(-203, _program.Call<int>("whole", -2.5));
        Assert.Equal(707, _program.Call<int>("whole", 7.0));
        Assert.Equal(-1, _program.Call<int>("whole", -0.25));
    }

    [Fact]
    public void TellsTheSizeOfTheMemoryInPages() =>
        Assert.Equal((int)(_program.Memory.Size >> 16), _program.Call<int>("pages"));

    [Fact]
    public void TranslatesEveryFunction()
    {
        // A function that is not translated is one instruction that is not supported
        var module = WasmObjectReader.Read(Clang.Run(Assembly, "input.S", ["-mtail-call", "-Wa,--no-type-check"], Clang.Triple32), "input.S");
        Assert.DoesNotContain(module.Functions, f => f.Blocks.Any(b => b.Instructions.Any(i => i is UnsupportedInst)));
    }
}
