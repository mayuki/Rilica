using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A comparison, the lower half of a number, and an address a constant number of bytes from a pointer are computed where they
/// are used (<c>ValuesAtUses</c>), and not kept from where the IR has them: that the code has them there, and that the
/// functions compute what the IR says, with every place that such a value can be used in.
/// </summary>
public unsafe class ValuesAtUsesTests
{
    private const string Functions = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        ; Two jumps by one comparison, far from it
        define i64 @compared(i64 %a, i64 %b) {
          %less = icmp slt i64 %a, %b
          %sum = add i64 %a, %b
          br i1 %less, label %first, label %second
        first:
          %twice = mul i64 %sum, 3
          br label %second
        second:
          %x = phi i64 [ %sum, %0 ], [ %twice, %first ]
          %y = xor i64 %x, 85
          br i1 %less, label %third, label %end
        third:
          %z = sub i64 %y, %a
          br label %end
        end:
          %r = phi i64 [ %y, %second ], [ %z, %third ]
          ret i64 %r
        }

        ; The lower half of a number, in the block that computes it and in another
        define i32 @halves(i64 %a, i64 %b) {
          %product = mul i64 %a, %b
          %low = trunc i64 %product to i32
          %odd = and i32 %low, 1
          %is = icmp eq i32 %odd, 0
          br i1 %is, label %even, label %end
        even:
          %more = add i32 %low, 7
          br label %end
        end:
          %r = phi i32 [ %low, %0 ], [ %more, %even ]
          ret i32 %r
        }

        ; Addresses that follow each other, of which each is compared, and what the next one is made of
        define i32 @row(ptr %p, ptr %q) {
          %p1 = getelementptr inbounds i32, ptr %p, i64 1
          %p3 = getelementptr inbounds i32, ptr %p1, i64 2
          %p2 = getelementptr inbounds i32, ptr %p3, i64 -1
          %near = icmp ult ptr %q, %p2
          br i1 %near, label %first, label %second
        first:
          %is1 = icmp eq ptr %q, %p1
          %a = load i32, ptr %p1, align 4
          %b = load i32, ptr %p2, align 4
          %r1 = select i1 %is1, i32 %a, i32 %b
          ret i32 %r1
        second:
          %is2 = icmp eq ptr %q, %p2
          %c = load i32, ptr %p2, align 4
          %d = load i32, ptr %p3, align 4
          %r2 = select i1 %is2, i32 %c, i32 %d
          ret i32 %r2
        }

        ; Two tables in a structure, each read by an index at two places, and a field between them
        define i32 @tables(ptr %state, i64 %i, i64 %j) {
          %first = getelementptr inbounds i8, ptr %state, i64 8
          %second = getelementptr inbounds i8, ptr %state, i64 32
          %a = getelementptr inbounds i16, ptr %first, i64 %i
          %b = load i16, ptr %a, align 2
          %is = icmp ugt i16 %b, 9
          br i1 %is, label %more, label %end
        more:
          %c = getelementptr inbounds i16, ptr %first, i64 %j
          %d = load i16, ptr %c, align 2
          %e = getelementptr inbounds i16, ptr %second, i64 %j
          %f = load i16, ptr %e, align 2
          %g = add i16 %d, %f
          br label %end
        end:
          %h = phi i16 [ %b, %0 ], [ %g, %more ]
          %k = getelementptr inbounds i16, ptr %second, i64 %i
          %l = load i16, ptr %k, align 2
          %m = add i16 %h, %l
          %r = zext i16 %m to i32
          ret i32 %r
        }

        ; The next place is the loop's, is read, and is what remains after it
        define i64 @length(ptr %text) {
        entry:
          br label %loop
        loop:
          %at = phi ptr [ %text, %entry ], [ %next, %loop ]
          %next = getelementptr inbounds i8, ptr %at, i64 1
          %byte = load i8, ptr %next, align 1
          %ends = icmp eq i8 %byte, 0
          br i1 %ends, label %done, label %loop
        done:
          %end = phi ptr [ %next, %loop ]
          %first = ptrtoint ptr %text to i64
          %last = ptrtoint ptr %end to i64
          %n = sub i64 %last, %first
          ret i64 %n
        }

        ; A pointer as a number and a number as a pointer, each used at several places
        define i64 @casts(ptr %p, i64 %n) {
          %number = ptrtoint ptr %p to i64
          %place = add i64 %number, 4
          %pointer = inttoptr i64 %place to ptr
          %a = load i32, ptr %pointer, align 4
          %is = icmp ugt i32 %a, 9
          br i1 %is, label %more, label %end
        more:
          %q = getelementptr inbounds i32, ptr %pointer, i64 %n
          %b = load i32, ptr %q, align 4
          %over = and i64 %number, 3
          br label %end
        end:
          %x = phi i32 [ %a, %0 ], [ %b, %more ]
          %y = phi i64 [ %number, %0 ], [ %over, %more ]
          %c = load i32, ptr %pointer, align 4
          %w = zext i32 %x to i64
          %z = zext i32 %c to i64
          %back = sub i64 %y, %number
          %r1 = add i64 %w, %z
          %r2 = select i1 %is, i64 %number, i64 0
          %r3 = add i64 %back, %r2
          %r = add i64 %r1, %r3
          ret i64 %r
        }

        ; The same, and what the casts are made of is needed after them
        define i64 @casts_there(ptr %p, i64 %n) {
          %number = ptrtoint ptr %p to i64
          %place = add i64 %number, 4
          %pointer = inttoptr i64 %place to ptr
          %a = load i32, ptr %pointer, align 4
          %is = icmp ugt i32 %a, 9
          br i1 %is, label %more, label %end
        more:
          %q = getelementptr inbounds i32, ptr %pointer, i64 %n
          %b = load i32, ptr %q, align 4
          %over = and i64 %number, 3
          br label %end
        end:
          %x = phi i32 [ %a, %0 ], [ %b, %more ]
          %y = phi i64 [ %number, %0 ], [ %over, %more ]
          %c = load i32, ptr %pointer, align 4
          %w = zext i32 %x to i64
          %z = zext i32 %c to i64
          %back = sub i64 %y, %number
          %r1 = add i64 %w, %z
          %r2 = select i1 %is, i64 %number, i64 0
          %r3 = add i64 %back, %r2
          %r4 = add i64 %r1, %r3
          %first = load i32, ptr %p, align 4
          %more4 = mul i64 %place, 3
          %r5 = sext i32 %first to i64
          %r6 = add i64 %r5, %more4
          %r = add i64 %r4, %r6
          ret i64 %r
        }

        ; One value for two ways into a block, and twice in one instruction
        define i32 @ways(i64 %a, i32 %which) {
          %low = trunc i64 %a to i32
          switch i32 %which, label %other [ i32 0, label %end
                                            i32 1, label %end
                                            i32 2, label %square ]
        square:
          %s = mul i32 %low, %low
          br label %end
        other:
          %n = sub i32 0, %low
          br label %end
        end:
          %r = phi i32 [ %low, %0 ], [ %low, %0 ], [ %s, %square ], [ %n, %other ]
          ret i32 %r
        }

        ; A value that the block before a loop has, and one that a turn of it hands to the next
        define i32 @turns(i64 %a, i32 %n) {
        entry:
          %low = trunc i64 %a to i32
          br label %loop
        loop:
          %i = phi i32 [ 0, %entry ], [ %next, %loop ]
          %was = phi i1 [ false, %entry ], [ %is, %loop ]
          %sum = phi i32 [ %low, %entry ], [ %more, %loop ]
          %is = icmp ult i32 %sum, %low
          %one = select i1 %was, i32 3, i32 5
          %two = select i1 %is, i32 1000003, i32 70000
          %three = mul i32 %one, %two
          %more = add i32 %sum, %three
          %next = add i32 %i, 1
          %again = icmp ult i32 %next, %n
          br i1 %again, label %loop, label %done
        done:
          %r = select i1 %is, i32 %more, i32 %sum
          ret i32 %r
        }

        ; An address that is called stays a value of its own
        @table = internal constant [2 x ptr] [ptr @one, ptr @two]
        define internal i32 @one(i32 %x) noinline {
          %r = add i32 %x, 1
          ret i32 %r
        }
        define internal i32 @two(i32 %x) noinline {
          %r = add i32 %x, 2
          ret i32 %r
        }
        define i32 @called(i32 %x, i64 %which) {
          %place = getelementptr inbounds ptr, ptr @table, i64 %which
          %function = load ptr, ptr %place, align 8
          %same = getelementptr i8, ptr %function, i64 0
          %a = call i32 %same(i32 %x)
          %b = call i32 %same(i32 %a)
          ret i32 %b
        }
        """;

    private static CompiledProgram Build(AddressModel model = AddressModel.Host) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Functions), "values.ll")], new CompiledProgram.Options
        {
            Link = options => options.AddressModel = model,
        });

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void AComparisonIsMadeByEachJump(AddressModel model)
    {
        // With addresses of the host each jump compares. A program with a memory of its own is compiled as before: the result is
        // a number that is kept
        using var program = Build(model);
        var code = MethodCode.Of(program, "compared");
        bool isAtUses = model == AddressModel.Host;
        Assert.Equal(isAtUses ? 2 : 0, code.CountOf(OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Blt_S));
        Assert.Equal(isAtUses ? 0 : 1, code.CountOf(OpCodes.Clt, OpCodes.Stloc_0) + code.CountOf(OpCodes.Clt, OpCodes.Stloc_1));

        foreach (long a in (long[])[0, 1, -1, 77, long.MinValue, long.MaxValue])
        {
            foreach (long b in (long[])[0, 1, -1, 77, long.MinValue, long.MaxValue])
            {
                long y = unchecked((a < b ? (a + b) * 3 : a + b) ^ 85);
                Assert.Equal(unchecked(a < b ? y - a : y), program.Call<long>("compared", a, b));
            }
        }
    }

    [Fact]
    public void TheLowerHalfIsTakenOfTheNumberAtEachUse()
    {
        using var program = Build();
        Assert.Equal(3, MethodCode.Of(program, "halves").CountOf(OpCodes.Ldloc_0, OpCodes.Conv_I4));
        foreach (var (a, b) in (ReadOnlySpan<(long, long)>)[(3, 5), (4, 5), (0x1_0000_0001, 7), (0x1_0000_0002, -3), (-1, -1)])
        {
            int low = unchecked((int)(a * b));
            Assert.Equal(low % 2 == 0 ? low + 7 : low, program.Call<int>("halves", a, b));
        }
    }

    [Fact]
    public void AnAddressIsAPointerAndAConstantAtEachUse()
    {
        // Also one that is reached over several others, forth and back: none is held in a local
        using var program = Build();
        var code = MethodCode.Of(program, "row");
        Assert.Equal(7, code.CountOf(OpCodes.Ldarg_0));
        Assert.DoesNotContain(OpCodes.Stloc_0, code.TakeWhile(static op => op != OpCodes.Ldind_I4));
        int[] numbers = [100, 20, 7, 3], expected = [7, 20, 7, 3];
        fixed (int* p = numbers)
        {
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i], program.Call<int>("row", (nint)p, (nint)(p + i)));
            }
        }
    }

    [Fact]
    public void APointerIsTheNumberThatItIs()
    {
        // Where what is cast is needed later too, the number is the argument wherever it is used, and the pointer the number that is
        // made of it. Otherwise it would be held longer for that, and each stays one value
        using var program = Build();
        var there = MethodCode.Of(program, "casts_there");
        Assert.Equal(6, there.CountOf(OpCodes.Ldarg_0));
        Assert.Equal(2, there.CountOf(OpCodes.Ldloc_0, OpCodes.Conv_U));
        Assert.Equal(1, MethodCode.Of(program, "casts").CountOf(OpCodes.Ldarg_0));
        int[] numbers = [100, 20, 7, 3];
        fixed (int* p = numbers)
        {
            for (int i = 0; i < 3; i++)
            {
                bool isMore = numbers[i + 1] > 9;
                long place = (long)(p + i), expected = isMore ? numbers[i + 2] + numbers[i + 1] + (place & 3) : 2 * numbers[i + 1];
                Assert.Equal(expected, program.Call<long>("casts", (nint)(p + i), 1L));
                Assert.Equal(expected + numbers[i] + (3 * (place + 4)), program.Call<long>("casts_there", (nint)(p + i), 1L));
            }
        }
    }

    /// <summary>
    /// One pointer with tens of thousands of uses: to look at all of them for each number that is made of it would take minutes.
    /// </summary>
    [Fact]
    public void APointerMayHaveAnyNumberOfUses()
    {
        const int Numbers = 20_000, Ways = 4_000;
        var text = new StringBuilder("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            define i64 @numbers(ptr %p) {
              %s0 = add i64 0, 0

            """);
        for (int i = 0; i < Numbers; i++)
        {
            text.Append($"  %q{i} = getelementptr i8, ptr %p, i64 {i}\n  %n{i} = ptrtoint ptr %q{i} to i64\n");
            text.Append($"  %t{i} = mul i64 %s{i}, %n{i}\n  %s{i + 1} = xor i64 %t{i}, %n{i}\n");
        }

        // A phi that takes the pointer from thousands of blocks, each of which makes a number of it as well
        text.Append($"  ret i64 %s{Numbers}\n}}\ndefine i64 @ways(ptr %p, i32 %w) {{\n  switch i32 %w, label %none [ ");
        text.AppendJoin(' ', Enumerable.Range(0, Ways).Select(static i => $"i32 {i}, label %b{i}")).Append(" ]\nnone:\n  ret i64 0\n");
        for (int i = 0; i < Ways; i++)
        {
            text.Append($"b{i}:\n  %n{i} = ptrtoint ptr %p to i64\n  %a{i} = add i64 %n{i}, {i}\n  %x{i} = mul i64 %a{i}, %n{i}\n  br label %end\n");
        }

        text.Append("end:\n  %q = phi ptr [ ").AppendJoin(" ], [ ", Enumerable.Range(0, Ways).Select(static i => $"%p, %b{i}")).Append(" ]\n  %x = phi i64 [ ");
        text.AppendJoin(" ], [ ", Enumerable.Range(0, Ways).Select(static i => $"%x{i}, %b{i}")).Append(" ]\n  %n = ptrtoint ptr %q to i64\n  %r = xor i64 %x, %n\n  ret i64 %r\n}\n");

        using var program = CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(text.ToString()), "uses.ll")], new CompiledProgram.Options
        {
            Link = static options => options.AddressModel = AddressModel.Host,
        });
        long pointer = 0x1234_5678, all = 0;
        for (int i = 0; i < Numbers; i++)
        {
            all = unchecked((all * (pointer + i)) ^ (pointer + i));
        }

        Assert.Equal(all, program.Call<long>("numbers", (nint)pointer));
        Assert.Equal(((pointer + 3_999) * pointer) ^ pointer, program.Call<long>("ways", (nint)pointer, 3_999));
    }

    [Fact]
    public void AnAddressThatAnIndexIsAddedToIsKept()
    {
        // The start of a table in a structure: AArch64 has an address of a register and an index, and none with a constant too
        using var program = Build();
        Assert.Equal(2, MethodCode.Of(program, "tables").CountOf(OpCodes.Ldarg_0));
        short[] state = new short[24];
        for (int i = 0; i < 8; i++)
        {
            (state[4 + i], state[16 + i]) = ((short)(i * 3), (short)(1000 * i));
        }

        fixed (short* p = state)
        {
            for (long i = 0; i < 8; i++)
            {
                for (long j = 0; j < 8; j++)
                {
                    int first = (int)i * 3;
                    Assert.Equal((first > 9 ? ((int)j * 3) + (1000 * (int)j) : first) + (1000 * (int)i), program.Call<int>("tables", (nint)p, i, j));
                }
            }
        }
    }

    /// <summary>
    /// Adds up the numbers of tables in a structure in a loop that calls a function, each read at two places, and tells how many times
    /// the code takes the pointer to the structure.
    /// </summary>
    /// <param name="others">How many numbers the loop holds beside them.</param>
    /// <param name="calls">The chance of a call in a turn, in percent.</param>
    /// <param name="turns">How often the numbers are read in a turn, by a loop of its own without a call if that is more than once.</param>
    private static int AddUpAndCompare(int tables, int others = 0, int calls = 100, int turns = 1)
    {
        var text = new StringBuilder("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            define internal i64 @step(i64 %x) noinline {
              %r = xor i64 %x, 29
              ret i64 %r
            }
            define i64 @sum(ptr %state, i64 %n) {

            """);
        for (int i = 0; i < tables; i++)
        {
            text.Append($"  %t{i} = getelementptr inbounds i8, ptr %state, i64 {(i * 64) + 32}\n");
        }

        text.Append("  br label %loop\nloop:\n  %i = phi i64 [ 0, %0 ], [ %next, %last ]\n  %a = phi i64 [ 0, %0 ], [ %e, %last ]\n");
        for (int i = 0; i < others; i++)
        {
            text.Append($"  %o{i} = phi i64 [ {i}, %0 ], [ %m{i}, %last ]\n");
        }

        text.Append("  %j = xor i64 %i, 1\n  br label %inner\ninner:\n");
        text.Append(turns == 1 ? "  %s0 = add i64 %a, 1\n" : $"  %b = phi i64 [ %a, %loop ], [ %s{tables}, %inner ]\n  %k = phi i64 [ 0, %loop ], [ %l, %inner ]\n  %s0 = add i64 %b, 1\n");
        for (int i = 0; i < tables; i++)
        {
            text.Append($"""
                  %p{i} = getelementptr inbounds i64, ptr %t{i}, i64 %i
                  %v{i} = load i64, ptr %p{i}, align 8
                  %q{i} = getelementptr inbounds i64, ptr %t{i}, i64 %j
                  %w{i} = load i64, ptr %q{i}, align 8
                  %x{i} = mul i64 %v{i}, %w{i}
                  %s{i + 1} = add i64 %s{i}, %x{i}

                """);
        }

        text.Append(turns == 1 ? "  br label %rest\n" : $"  %l = add i64 %k, 1\n  %more = icmp ne i64 %l, {turns}\n  br i1 %more, label %inner, label %rest\n");
        text.Append($"""
            rest:
              %low = and i64 %i, 7
              %is = icmp ult i64 %low, {(calls == 100 ? 8 : 1)}
              br i1 %is, label %call, label %last, !prof !0
            call:
              %c = call i64 @step(i64 %s{tables})
              br label %last
            last:
              %e = phi i64 [ %s{tables}, %rest ], [ %c, %call ]

            """);
        for (int i = 0; i < others; i++)
        {
            text.Append($"  %m{i} = mul i64 %o{(i + 1) % others}, {(2 * i) + 3}\n");
        }

        text.Append("  %next = add i64 %i, 1\n  %again = icmp ne i64 %next, %n\n  br i1 %again, label %loop, label %done\ndone:\n  %r0 = add i64 %e, 0\n");
        for (int i = 0; i < others; i++)
        {
            text.Append($"  %r{i + 1} = xor i64 %r{i}, %m{i}\n");
        }

        text.Append($$"""
              ret i64 %r{{others}}
            }
            !0 = !{!"branch_weights", i32 {{calls}}, i32 {{100 - calls}}}

            """);
        using var program = CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(text.ToString()), "sum.ll")], new CompiledProgram.Options
        {
            Link = static options => options.AddressModel = AddressModel.Host,
        });
        long[] state = [.. Enumerable.Range(0, 4 + (8 * tables)).Select(static i => (i * 7L) + 3)];
        long expected = 0;
        long[] values = [.. Enumerable.Range(0, others)];
        for (int i = 0; i < 8; i++)
        {
            for (int turn = 0; turn < turns; turn++)
            {
                expected++;
                for (int table = 0; table < tables; table++)
                {
                    expected += state[4 + (table * 8) + i] * state[4 + (table * 8) + (i ^ 1)];
                }
            }

            expected = calls == 100 || i == 0 ? expected ^ 29 : expected;
            values = [.. values.Select((_, k) => unchecked(values[(k + 1) % others] * ((2 * k) + 3)))];
        }

        fixed (long* p = state)
        {
            Assert.Equal(values.Aggregate(expected, static (all, one) => all ^ one), program.Call<long>("sum", (nint)p, 8L));
        }

        return MethodCode.Of(program, "sum").CountOf(OpCodes.Ldarg_0);
    }

    [Fact]
    public void ATableInAStructureIsAtEachUseWhereCallsLeaveNoRegisters()
    {
        // A call keeps ten registers of Arm64: the tables would be in memory over it, and what the loop changes too
        Assert.Equal(2 * 12, AddUpAndCompare(tables: 12));
        Assert.Equal(2 * 3, AddUpAndCompare(tables: 3, others: 8));
    }

    [Fact]
    public void ATableInAStructureIsKeptInOtherLoops()
    {
        // Where there are registers for all, where a call is rare, in a loop without calls inside of one with them, and where the pointer to
        // the structure would be held in the place of its one table
        Assert.Equal(4, AddUpAndCompare(tables: 4));
        Assert.Equal(12, AddUpAndCompare(tables: 12, calls: 5));
        Assert.Equal(12, AddUpAndCompare(tables: 12, turns: 3));
        Assert.Equal(1, AddUpAndCompare(tables: 1, others: 14));
    }

    /// <summary>
    /// Counts the numbers of a list in a table (<c>table[list[i]] += i</c>), beside other values that the loop needs in every turn, and
    /// tells how many times the code multiplies an index by the size of an element.
    /// </summary>
    /// <param name="more">Code between the load and the store of an element, whose address is <c>%place</c>.</param>
    private static int CountAndCompare(string table, int others = 0, string more = "")
    {
        var text = new StringBuilder($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"
            @own = internal global [16 x i32] zeroinitializer, align 4

            define i64 @count(ptr %table, ptr %list, i64 %n) {
              br label %loop
            loop:
              %i = phi i64 [ 0, %0 ], [ %next, %loop ]

            """);
        for (int i = 0; i < others; i++)
        {
            text.Append($"  %o{i} = phi i64 [ {i}, %0 ], [ %m{i}, %loop ]\n");
        }

        text.Append($"""
              %from = getelementptr inbounds i8, ptr %list, i64 %i
              %byte = load i8, ptr %from, align 1
              %index = zext i8 %byte to i64
              %place = getelementptr inbounds i32, ptr {table}, i64 %index
              %was = load i32, ptr %place, align 4
              {more}
              %now = trunc i64 %i to i32
              %is = add i32 %was, %now
              store i32 %is, ptr %place, align 4

            """);
        for (int i = 0; i < others; i++)
        {
            text.Append($"  %m{i} = mul i64 %o{(i + 1) % others}, {(2 * i) + 3}\n");
        }

        text.Append("  %next = add i64 %i, 1\n  %again = icmp ne i64 %next, %n\n  br i1 %again, label %loop, label %done\ndone:\n  %s0 = add i64 0, 0\n");
        for (int i = 0; i < others; i++)
        {
            text.Append($"  %s{i + 1} = xor i64 %s{i}, %m{i}\n");
        }

        text.Append($"  ret i64 %s{others}\n}}\n");
        if (table != "%table")
        {
            text.Append("define i32 @look(i64 %i) {\n  %p = getelementptr i32, ptr @own, i64 %i\n  %r = load i32, ptr %p\n  ret i32 %r\n}\n");
        }

        using var program = CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(text.ToString()), "count.ll")], new CompiledProgram.Options
        {
            Link = static options => options.AddressModel = AddressModel.Host,
        });
        byte[] list = [3, 1, 3, 15, 0, 3, 1, 9];
        int[] counts = new int[16], expected = new int[16];
        long[] values = [.. Enumerable.Range(0, others)];
        for (int i = 0; i < list.Length; i++)
        {
            expected[list[i]] += i;
            values = [.. values.Select((_, k) => unchecked(values[(k + 1) % others] * ((2 * k) + 3)))];
        }

        fixed (int* t = counts)
        fixed (byte* l = list)
        {
            Assert.Equal(values.Aggregate(0L, static (all, one) => all ^ one), program.Call<long>("count", (nint)t, (nint)l, (long)list.Length));
        }

        Assert.Equal(expected, table == "%table" ? counts : [.. Enumerable.Range(0, 16).Select(i => program.Call<int>("look", (long)i))]);
        return MethodCode.Of(program, "count").CountOf(OpCodes.Mul, OpCodes.Add);
    }

    [Fact]
    public void AnElementIsFoundByItsIndexInEachAccess()
    {
        // The index is held and not the address, which the instructions that load and store compute
        Assert.Equal(2, CountAndCompare("%table"));
        Assert.Equal(3, CountAndCompare("%table", more: "store i32 7, ptr %place, align 4"));
        Assert.Equal(2, CountAndCompare("%table", others: 16));
    }

    [Fact]
    public void TheAddressOfAnElementIsHeldWhereThatIsBetter()
    {
        // Where the loop holds more than there are registers for, the pointer to the table would have to be loaded once more. An access of
        // another size has no instruction that multiplies so, the address itself may be what is used, and that of the program's
        // own table is a constant away from what is held (its one address is a product more there: TablesBeforeLoops)
        Assert.Equal(1, CountAndCompare("%table", others: 32));
        Assert.Equal(1, CountAndCompare("%table", more: "%half = load volatile i16, ptr %place, align 2"));
        Assert.Equal(1, CountAndCompare("%table", more: "%number = ptrtoint ptr %place to i64\n  %odd = icmp eq i64 %number, 3\n  call void @llvm.assume(i1 %odd)"));
        Assert.Equal(1 + 1, CountAndCompare("@own"));
    }

    [Fact]
    public void AValueIsWhatItWasForEveryWayOutOfABlock()
    {
        using var program = Build();
        fixed (byte* text = "-some text\0"u8)
        {
            Assert.Equal(10L, program.Call<long>("length", (nint)text));
            Assert.Equal(1L, program.Call<long>("length", (nint)(text + 9)));
        }

        int low = unchecked((int)0x9ABCDEF0);
        foreach (var (which, expected) in (ReadOnlySpan<(int, int)>)[(0, low), (1, low), (2, unchecked(low * low)), (3, unchecked(-low))])
        {
            Assert.Equal(expected, program.Call<int>("ways", 0x1234_5678_9ABC_DEF0, which));
        }
    }

    [Fact]
    public void AComparisonOfTheTurnBeforeIsThatTurns()
    {
        using var program = Build();
        foreach (long a in (long[])[0, 5, 0x1_FFFF_FFF0, 0x7FFF_FF00, -1])
        {
            foreach (int n in (int[])[1, 2, 3, 10, 5000])
            {
                Assert.Equal(Turns(a, n), program.Call<int>("turns", a, n));
            }
        }

        static int Turns(long a, int n)
        {
            uint low = unchecked((uint)a), sum = low;
            bool was = false;
            for (int i = 1; ; i++)
            {
                bool wraps = sum < low;
                uint more = unchecked(sum + ((was ? 3u : 5u) * (wraps ? 1000003u : 70000u)));
                if (i >= n)
                {
                    return unchecked((int)(wraps ? more : sum));
                }

                (was, sum) = (wraps, more);
            }
        }
    }

    [Fact]
    public void AnAddressThatIsCalledIsOneValue()
    {
        using var program = Build();
        Assert.Equal(12, program.Call<int>("called", 10, 0L));
        Assert.Equal(14, program.Call<int>("called", 10, 1L));
    }

    /// <summary>Comparisons of comparisons, each of which takes the one before twice: they are not copied, or the code would double at each.</summary>
    [Fact]
    public void AComparisonOfComparisonsIsMadeOnce()
    {
        const int Length = 200;
        var ir = new StringBuilder("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            define i1 @chain(i64 %a, i64 %b, i64 %c) {
              %t0 = icmp ult i64 %a, %b
              %other = icmp ult i64 %b, %c

            """);
        for (int i = 1; i <= Length; i++)
        {
            ir.AppendLine($"  %s{i} = icmp {(i % 3 == 0 ? "ult" : "eq")} i1 %t{i - 1}, %other");
            ir.AppendLine($"  %t{i} = icmp ne i1 %s{i}, %t{i - 1}");
        }

        ir.AppendLine($"  ret i1 %t{Length}\n}}");
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes(ir.ToString()), "chain.ll")], new CompiledProgram.Options { Link = static options => options.AddressModel = AddressModel.Host });
        foreach (var (a, b, c) in (ReadOnlySpan<(long, long, long)>)[(1, 2, 3), (2, 1, 3), (1, 3, 2), (3, 2, 1)])
        {
            bool value = a < b, other = b < c;
            for (int i = 1; i <= Length; i++)
            {
                value ^= i % 3 == 0 ? !value && other : value == other;
            }

            Assert.Equal(value, (program.Call<int>("chain", a, b, c) & 1) != 0);
        }

        Assert.InRange(MethodCode.Of(program, "chain").Length, Length, 20 * Length);
    }
}
