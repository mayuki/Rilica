using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The address of a table or of an array in the frame that a loop looks numbers up in is computed before the loop (<c>TablesBeforeLoops</c>), for Arm64 alone: how
/// often the code asks for the processor, once where the address is computed and twice at each element, and that the functions compute
/// what the IR says.
/// </summary>
public unsafe class TablesBeforeLoopsTests
{
    private const string Target = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    private static CompiledProgram Build(string functions, AddressModel model = AddressModel.Host) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Target + functions), "tables.ll")], new CompiledProgram.Options
        {
            Link = options => options.AddressModel = model,
        });

    /// <summary>For how many addresses and elements the code asks which processor it is on.</summary>
    private static int Questions(CompiledProgram program, string function) => MethodCode.CallsOf(program, function).Count(static name => name == "get_IsSupported");

    private static string Numbers(string type, IEnumerable<int> numbers) => $"[{string.Join(", ", numbers.Select(number => $"{type} {number}"))}]";

    private static int Element(int table, int index) => ((table + 1) * 1_000_003) ^ (index * 77);

    /// <summary>A loop over bytes, each of which is looked up in several tables.</summary>
    /// <param name="call">Whether every round calls a function, which does nothing to the sum.</param>
    private static string Loop(int tables, bool call = false)
    {
        var text = new StringBuilder();
        for (int t = 0; t < tables; t++)
        {
            text.Append($"@t{t} = internal constant [256 x i32] {Numbers("i32", Enumerable.Range(0, 256).Select(i => Element(t, i)))}, align 4\n");
        }

        text.Append("""
            define i32 @run(ptr %text, i64 %n) {
              br label %loop
            loop:
              %i = phi i64 [ 0, %0 ], [ %next, %loop ]
              %s0 = phi i32 [ 0, %0 ], [ %end, %loop ]
              %from = getelementptr inbounds i8, ptr %text, i64 %i
              %byte = load i8, ptr %from, align 1
              %index = zext i8 %byte to i64

            """);
        for (int t = 0; t < tables; t++)
        {
            text.Append($"""
                  %p{t} = getelementptr inbounds [256 x i32], ptr @t{t}, i64 0, i64 %index
                  %v{t} = load i32, ptr %p{t}, align 4
                  %m{t} = mul i32 %s{t}, 31
                  %s{t + 1} = add i32 %m{t}, %v{t}

                """);
        }

        string same = call ? $"call i32 @same(i32 %s{tables})" : $"add i32 %s{tables}, 0";
        return text.Append($$"""
              %same = {{same}}
              %end = add i32 %same, 1
              %next = add i64 %i, 1
              %again = icmp ult i64 %next, %n
              br i1 %again, label %loop, label %done
            done:
              ret i32 %end
            }
            define internal i32 @same(i32 %x) noinline {
              ret i32 %x
            }
            """).ToString();
    }

    private static void AssertLoop(CompiledProgram program, int tables)
    {
        byte[] text = [.. Enumerable.Range(0, 300).Select(static i => (byte)(i * 73))];
        int sum = 0;
        foreach (byte index in text)
        {
            for (int t = 0; t < tables; t++)
            {
                sum = unchecked((sum * 31) + Element(t, index));
            }

            sum = unchecked(sum + 1);
        }

        fixed (byte* p = text)
        {
            Assert.Equal(sum, program.Call<int>("run", (nint)p, (long)text.Length));
        }
    }

    [Fact]
    public void TheAddressOfATableIsComputedBeforeTheLoop()
    {
        foreach (int tables in (int[])[1, 4, 8])
        {
            using var program = Build(Loop(tables));
            Assert.Equal(3 * tables, Questions(program, "run"));
            AssertLoop(program, tables);
        }
    }

    /// <summary>
    /// Nothing else is added to such an address, so that the access scales an index that is some bits of a number: Arm64 takes the bits in one
    /// instruction, and would shift and mask in two to have them where the size of an element puts them. It is better to have them there if they
    /// are already, or if less than an element is read, for which Arm64 does not scale.
    /// </summary>
    [Theory]
    [InlineData("i16", "i16", 7, true)]
    [InlineData("i32", "i32", 7, true)]
    [InlineData("i64", "i64", 7, true)]
    [InlineData("i32", "i32", 7, true, false)]
    [InlineData("i32", "i32", 1, true)]
    [InlineData("i16", "i16", 1, false)]
    [InlineData("i32", "i32", 2, false)]
    [InlineData("i64", "i64", 3, false)]
    [InlineData("i32", "i32", 2, false, false)]
    [InlineData("{ i32, i32 }", "i32", 7, false)]
    [InlineData("{ i32, i32 }", "i32", 7, false, false)]
    public void TheAccessScalesTheBitsOfANumber(string type, string read, int by, bool isScaledByAccess, bool isConstant = true)
    {
        string table = isConstant ? "@table" : "%table";
        string Function(string name, string index) => $$"""
            define i64 @{{name}}(ptr %numbers, i64 %n) {
              {{(isConstant ? "" : $"%table = alloca [64 x {type}], align 8")}}
              br label %fill
            fill:
              %f = phi i64 [ 0, %0 ], [ %g, %fill ]
              {{(isConstant ? "" : $"%o = mul i64 %f, 5\n  %e = trunc i64 %o to i32\n  %to = getelementptr [64 x {type}], ptr %table, i64 0, i64 %f\n  store i32 %e, ptr %to, align 4")}}
              %g = add i64 %f, 1
              %filled = icmp eq i64 %g, 64
              br i1 %filled, label %loop, label %fill
            loop:
              %i = phi i64 [ 0, %fill ], [ %next, %loop ]
              %s = phi i64 [ 0, %fill ], [ %t, %loop ]
              %from = getelementptr i64, ptr %numbers, i64 %i
              %x = load i64, ptr %from, align 8
              {{index}}
              %p = getelementptr [64 x {{type}}], ptr {{table}}, i64 0, i64 %index
              %v = load {{read}}, ptr %p, align 2
              {{(read == "i64" ? "%w = add i64 %v, 0" : $"%w = zext {read} %v to i64")}}
              %left = shl i64 %s, 1
              %t = xor i64 %left, %w
              %next = add i64 %i, 1
              %again = icmp ult i64 %next, %n
              br i1 %again, label %loop, label %done
            done:
              ret i64 %t
            }

            """;
        string Element(int number) => type == read ? $"{type} {number}" : $"{type} {{ i32 {number}, i32 -1 }}";
        using var program = Build(
            (isConstant ? $"@table = internal constant [64 x {type}] [{string.Join(", ", Enumerable.Range(0, 64).Select(static i => i * 5).Select(Element))}], align 8\n" : "") +
            Function("bits", $"%h = lshr i64 %x, {by}\n  %index = and i64 %h, 63") + Function("whole", "%index = add i64 %x, 0"));
        static int Products(CompiledProgram program, string function) => MethodCode.Of(program, function).Count(static code => code == OpCodes.Mul);
        Assert.InRange(Questions(program, "bits"), 3, 6);
        Assert.Equal(Products(program, "whole") - (isScaledByAccess ? 0 : 1), Products(program, "bits"));
        int scale = type switch { "i16" => 1, "i32" => 2, _ => 3 };
        Assert.Equal(by != scale, MethodCode.Of(program, "bits").Contains(OpCodes.Shr_Un));

        ulong[] numbers = [0, 127, 128, 63 << 7, 64 << 7, 0x0123_4567_89AB_CDEF, ulong.MaxValue, 1UL << 63];
        long expected = numbers.Aggregate(0L, (sum, x) => (sum << 1) ^ ((long)((x >> by) & 63) * 5));
        fixed (ulong* p = numbers)
        {
            Assert.Equal(expected, program.Call<long>("bits", (nint)p, (long)numbers.Length));
        }
    }

    [Fact]
    public void NoMoreTablesAreHeldThanThereAreRegisters()
    {
        const int Tables = 60;
        using var program = Build(Loop(Tables));
        Assert.InRange(Questions(program, "run"), 3 * 15, 3 * 26);
        AssertLoop(program, Tables);
    }

    [Fact]
    public void ALoopThatCallsHoldsAsManyAsCallsKeep()
    {
        const int Tables = 60;
        using var program = Build(Loop(Tables, call: true));
        Assert.InRange(Questions(program, "run"), 3 * 3, 3 * 10);
        AssertLoop(program, Tables);
    }

    [Fact]
    public void AMemoryOfTheProgramsOwnIsAsBefore()
    {
        using var program = Build(Loop(4), AddressModel.Isolated);
        Assert.Equal(0, Questions(program, "run"));
    }

    [Fact]
    public void ElementsOfEverySortAreWhereTheyAre()
    {
        using var program = Build($$"""
            %pair = type { i32, i16, i16, i32 }
            @bytes = internal constant [32 x i8] {{Numbers("i8", Enumerable.Range(0, 32).Select(static i => (i * 7) - 100))}}, align 1
            @shorts = internal constant [4 x [8 x i16]] [{{string.Join(", ", Enumerable.Range(0, 4).Select(static r => "[8 x i16] " + Numbers("i16", Enumerable.Range(0, 8).Select(i => (r * 1000) + i))))}}], align 2
            @pairs = internal constant [8 x %pair] [{{string.Join(", ", Enumerable.Range(0, 8).Select(static i => $"%pair {{ i32 {i * 11}, i16 {i * 13}, i16 {i * 17}, i32 {i * 19} }}"))}}], align 4
            @counts = internal global [8 x i64] zeroinitializer, align 8
            @own = internal thread_local global [8 x i32] zeroinitializer, align 4

            ; An index of 32 bits with its sign, from the table's middle
            define i64 @bytes_near(i32 %n) {
            entry:
              br label %loop
            loop:
              %i = phi i32 [ -16, %entry ], [ %next, %loop ]
              %sum = phi i64 [ 0, %entry ], [ %more, %loop ]
              %wide = sext i32 %i to i64
              %place = getelementptr inbounds i8, ptr getelementptr inbounds (i8, ptr @bytes, i64 16), i64 %wide
              %byte = load i8, ptr %place, align 1
              %value = sext i8 %byte to i64
              %three = mul i64 %sum, 3
              %more = add i64 %three, %value
              %next = add nsw i32 %i, 1
              %again = icmp slt i32 %next, %n
              br i1 %again, label %loop, label %done
            done:
              ret i64 %more
            }

            ; A row that is known and one that is not, the second in a loop within the first's
            define i64 @rows(i64 %n) {
            entry:
              br label %outer
            outer:
              %r = phi i64 [ 0, %entry ], [ %r1, %after ]
              %s = phi i64 [ 0, %entry ], [ %s3, %after ]
              br label %inner
            inner:
              %i = phi i64 [ 0, %outer ], [ %i1, %inner ]
              %s1 = phi i64 [ %s, %outer ], [ %s2, %inner ]
              %known = getelementptr inbounds [4 x [8 x i16]], ptr @shorts, i64 0, i64 2, i64 %i
              %a = load i16, ptr %known, align 2
              %any = getelementptr inbounds [4 x [8 x i16]], ptr @shorts, i64 0, i64 %r, i64 %i
              %b = load i16, ptr %any, align 2
              %ab = mul i16 %a, %b
              %w = zext i16 %ab to i64
              %s2 = add i64 %s1, %w
              %i1 = add i64 %i, 1
              %more = icmp ult i64 %i1, 8
              br i1 %more, label %inner, label %after
            after:
              %low = and i64 %s2, 7
              %last = getelementptr inbounds [4 x [8 x i16]], ptr @shorts, i64 0, i64 2, i64 %low
              %c = load i16, ptr %last, align 2
              %cw = zext i16 %c to i64
              %s3 = add i64 %s2, %cw
              %r1 = add i64 %r, 1
              %again = icmp ult i64 %r1, %n
              br i1 %again, label %outer, label %done
            done:
              ret i64 %s3
            }

            ; Structures of 12 bytes: the first field, the last, and the address as a number and in a phi
            define i64 @structures(i64 %n) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %next, %loop ]
              %sum = phi i64 [ 0, %entry ], [ %more, %loop ]
              %was = phi ptr [ @pairs, %entry ], [ %whole, %loop ]
              %other = xor i64 %i, 5
              %whole = getelementptr inbounds [8 x %pair], ptr @pairs, i64 0, i64 %other
              %a = load i32, ptr %whole, align 4
              %field = getelementptr inbounds [8 x %pair], ptr @pairs, i64 0, i64 %other, i32 3
              %b = load i32, ptr %field, align 4
              %at = ptrtoint ptr %whole to i64
              %from = ptrtoint ptr %was to i64
              %step = sub i64 %at, %from
              %x = load i32, ptr %was, align 4
              %ab = add i32 %a, %b
              %abx = add i32 %ab, %x
              %wide = zext i32 %abx to i64
              %one = add i64 %wide, %step
              %five = mul i64 %sum, 5
              %more = add i64 %five, %one
              %next = add i64 %i, 1
              %again = icmp ult i64 %next, %n
              br i1 %again, label %loop, label %done
            done:
              ret i64 %more
            }

            ; Elements that are written, one of them a thread's own, and what is left of them after the loop
            define i64 @written(ptr %text, i64 %n) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %next, %loop ]
              %from = getelementptr inbounds i8, ptr %text, i64 %i
              %byte = load i8, ptr %from, align 1
              %few = and i8 %byte, 7
              %index = zext i8 %few to i64
              %place = getelementptr inbounds [8 x i64], ptr @counts, i64 0, i64 %index
              %count = load i64, ptr %place, align 8
              %up = add i64 %count, %i
              store i64 %up, ptr %place, align 8
              %mine = getelementptr inbounds [8 x i32], ptr @own, i64 0, i64 %index
              %old = load i32, ptr %mine, align 4
              %new = add i32 %old, 1
              store i32 %new, ptr %mine, align 4
              %next = add i64 %i, 1
              %again = icmp ult i64 %next, %n
              br i1 %again, label %loop, label %done
            done:
              %last = load i64, ptr getelementptr inbounds ([8 x i64], ptr @counts, i64 0, i64 5), align 8
              %own = load i32, ptr getelementptr inbounds ([8 x i32], ptr @own, i64 0, i64 5), align 4
              %wide = zext i32 %own to i64
              %r = mul i64 %last, %wide
              ret i64 %r
            }

            ; No loop
            define i32 @once(i64 %i) {
              %place = getelementptr inbounds [8 x %pair], ptr @pairs, i64 0, i64 %i
              %a = load i32, ptr %place, align 4
              ret i32 %a
            }
            """);

        Assert.Equal(3, Questions(program, "bytes_near"));
        long sum = 0;
        for (int i = 0; i < 32; i++)
        {
            sum = unchecked((sum * 3) + (i * 7) - 100);
        }

        Assert.Equal(sum, program.Call<long>("bytes_near", 16));

        // (the table with two indices is left as it is)
        Assert.Equal(5, Questions(program, "rows"));
        sum = 0;
        for (int r = 0; r < 4; r++)
        {
            for (int i = 0; i < 8; i++)
            {
                sum += (ushort)((2000 + i) * ((r * 1000) + i));
            }

            sum += 2000 + (sum & 7);
        }

        Assert.Equal(sum, program.Call<long>("rows", 4L));

        Assert.Equal(3, Questions(program, "structures"));
        sum = 0;
        for (int i = 0, before = 0; i < 8; i++)
        {
            int other = i ^ 5;
            sum = (sum * 5) + (other * 30) + (before * 11) + (12 * (other - before));
            before = other;
        }

        Assert.Equal(sum, program.Call<long>("structures", 8L));

        Assert.Equal(3, Questions(program, "written"));
        byte[] text = [.. Enumerable.Range(0, 200).Select(static i => (byte)(i * 73))];
        long five = 0, times = 0;
        for (int i = 0; i < text.Length; i++)
        {
            (five, times) = (text[i] & 7) == 5 ? (five + i, times + 1) : (five, times);
        }

        Assert.True(times > 1);
        fixed (byte* p = text)
        {
            Assert.Equal(five * times, program.Call<long>("written", (nint)p, (long)text.Length));
        }

        Assert.Equal(0, Questions(program, "once"));
        Assert.Equal(33, program.Call<int>("once", 3L));
    }

    /// <summary>
    /// Arrays of the function's frame, one of which begins where the frame does and one behind it, filled in one loop and read in another: the
    /// address is computed before each, and for an element behind a constant number of others too.
    /// </summary>
    [Theory]
    [InlineData("i8", 1)]
    [InlineData("i16", 2)]
    [InlineData("i32", 4)]
    [InlineData("i64", 8)]
    public void TheAddressOfAnArrayInTheFrameIsComputedBeforeTheLoop(string type, int align)
    {
        string wide = type == "i64" ? "%w = add i64 %i, 3\n  %x = mul i64 %w, %w" : $"%w = add i64 %i, 3\n  %y = mul i64 %w, %w\n  %x = trunc i64 %y to {type}";
        string back = type == "i64" ? "%u = add i64 %a, 0\n  %v = add i64 %b, 0" : $"%u = zext {type} %a to i64\n  %v = zext {type} %b to i64";
        using var program = Build($$"""
            define i64 @run(i64 %n) {
              %first = alloca [40 x {{type}}], align {{align}}
              %second = alloca [41 x {{type}}], align {{align}}
              br label %fill
            fill:
              %i = phi i64 [ 0, %0 ], [ %j, %fill ]
              {{wide}}
              %p = getelementptr inbounds [40 x {{type}}], ptr %first, i64 0, i64 %i
              store {{type}} %x, ptr %p, align {{align}}
              %j = add i64 %i, 1
              %q = getelementptr inbounds [41 x {{type}}], ptr %second, i64 0, i64 %j
              store {{type}} %x, ptr %q, align {{align}}
              %again = icmp ult i64 %j, %n
              br i1 %again, label %fill, label %read
            read:
              %k = phi i64 [ 0, %fill ], [ %l, %read ]
              %s = phi i64 [ 0, %fill ], [ %t, %read ]
              %f = getelementptr inbounds [40 x {{type}}], ptr %first, i64 0, i64 %k
              %a = load {{type}}, ptr %f, align {{align}}
              %l = add i64 %k, 1
              %e = getelementptr inbounds [41 x {{type}}], ptr %second, i64 0, i64 %k
              %g = getelementptr inbounds {{type}}, ptr %e, i64 1
              %b = load {{type}}, ptr %g, align {{align}}
              {{back}}
              %m = mul i64 %s, 5
              %o = add i64 %m, %u
              %r = mul i64 %v, 3
              %t = add i64 %o, %r
              %more = icmp ult i64 %l, %n
              br i1 %more, label %read, label %done
            done:
              ret i64 %t
            }
            """);
        Assert.InRange(Questions(program, "run"), 3 * 4, 3 * 5);
        long expected = 0;
        for (long i = 0; i < 40; i++)
        {
            long number = (i + 3) * (i + 3);
            number = type switch { "i8" => (byte)number, "i16" => (ushort)number, _ => number };
            expected = unchecked((expected * 5) + number + (3 * number));
        }

        Assert.Equal(expected, program.Call<long>("run", 40L));
    }

    /// <summary>A variable whose size only the function's run tells has no place in the frame, and its address is a value already.</summary>
    [Fact]
    public void AnArrayOfAnyLengthIsAsBefore()
    {
        using var program = Build("""
            define i64 @run(i64 %n) {
              %array = alloca i64, i64 %n, align 8
              br label %fill
            fill:
              %i = phi i64 [ 0, %0 ], [ %j, %fill ]
              %p = getelementptr inbounds i64, ptr %array, i64 %i
              store i64 %i, ptr %p, align 8
              %j = add i64 %i, 1
              %again = icmp ult i64 %j, %n
              br i1 %again, label %fill, label %done
            done:
              %q = getelementptr inbounds i64, ptr %array, i64 7
              %v = load i64, ptr %q, align 8
              ret i64 %v
            }
            """);
        Assert.Equal(0, Questions(program, "run"));
        Assert.Equal(7, program.Call<long>("run", 20L));
    }

    /// <summary>Thousands of loops, each with tables of its own.</summary>
    [Fact]
    public void AFunctionMayHaveAnyNumberOfLoops()
    {
        const int Loops = 1_500, Tables = 40;
        var text = new StringBuilder();
        for (int t = 0; t < Tables; t++)
        {
            text.Append($"@t{t} = internal constant [4 x i32] {Numbers("i32", Enumerable.Range(0, 4).Select(i => (t * 10) + i))}, align 4\n");
        }

        text.Append("define i32 @run(i64 %n) {\n  br label %l0\n");
        for (int l = 0; l < Loops; l++)
        {
            string before = l == 0 ? "0" : $"l{l - 1}", sum = l == 0 ? "0" : $"%s{l - 1}";
            int first = l % Tables, second = (l * 7) % Tables;
            text.Append($"""
                l{l}:
                  %i{l} = phi i64 [ 0, %{before} ], [ %j{l}, %l{l} ]
                  %b{l} = phi i32 [ {sum}, %{before} ], [ %s{l}, %l{l} ]
                  %p{l} = getelementptr inbounds [4 x i32], ptr @t{first}, i64 0, i64 %i{l}
                  %q{l} = getelementptr inbounds [4 x i32], ptr @t{second}, i64 0, i64 %i{l}
                  %v{l} = load i32, ptr %p{l}, align 4
                  %w{l} = load i32, ptr %q{l}, align 4
                  %x{l} = mul i32 %b{l}, 3
                  %y{l} = xor i32 %v{l}, %x{l}
                  %s{l} = add i32 %y{l}, %w{l}
                  %j{l} = add i64 %i{l}, 1
                  %c{l} = icmp ult i64 %j{l}, %n
                  br i1 %c{l}, label %l{l}, label %{(l == Loops - 1 ? "end" : $"l{l + 1}")}

                """);
        }

        text.Append($"end:\n  ret i32 %s{Loops - 1}\n}}\n");
        using var program = Build(text.ToString());
        int expected = 0;
        for (int l = 0; l < Loops; l++)
        {
            for (int i = 0; i < 4; i++)
            {
                expected = unchecked((((l % Tables * 10) + i) ^ (expected * 3)) + (l * 7 % Tables * 10) + i);
            }
        }

        Assert.Equal(expected, program.Call<int>("run", 4L));
    }
}
