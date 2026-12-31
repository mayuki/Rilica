using System.Reflection.Emit;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The checksum instructions of AArch64, as intrinsics and as the assembly that zlib and others write
/// (<c>Programs/AArch64/crc32.c</c>); and loops of one of them, many turns of which are done at a time
/// (<c>ChecksumLoops</c>).
/// </summary>
public unsafe class Crc32Tests
{
    private static CompiledProgram.Options Options(string level, AddressModel addresses = AddressModel.Host) => new()
    {
        Triple = Clang.TripleAArch64,
        ClangOptions = [level, "-march=armv8-a+crc", "-nostdlibinc", "-ffreestanding"],
        Link = options => options.AddressModel = addresses,
    };

    [Theory]
    [InlineData("-O0", AddressModel.Host)]
    [InlineData("-O2", AddressModel.Host)]
    [InlineData("-O1", AddressModel.Isolated)]
    public void EveryFormGivesTheRemainder(string level, AddressModel addresses)
    {
        using var program = CompiledProgram.Build(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Programs", "AArch64", "crc32.c")), Options(level, addresses));

        int line = program.Call<int>("wrong");
        Assert.True(line == 0, $"crc32.c, line {line}");
    }

    [Fact]
    public void AStatementMayHaveItsEndAndACommentWithIt()
    {
        using var program = CompiledProgram.Build(
            """
            unsigned plain(unsigned sum, unsigned long data) { __asm__("crc32x %w0, %w0, %x1" : "+r"(sum) : "r"(data)); return sum; }
            unsigned ended(unsigned sum, unsigned long data) { __asm__("crc32x %w0, %w0, %x1; // the sum" : "+r"(sum) : "r"(data)); return sum; }
            """,
            Options("-O2"));
        Assert.Equal(program.Call<int>("plain", 5, 0x123456789ABCDEFL), program.Call<int>("ended", 5, 0x123456789ABCDEFL));
    }

    /// <summary>What is no instruction of these, or has its registers otherwise, is an error, as other assembly is.</summary>
    [Theory]
    [InlineData("""__asm__("crc32b %w0, %w0, %w0" : "+r"(sum));""")]
    [InlineData("""__asm__("crc32b %w0, %w0, %x1" : "+r"(sum) : "r"(data));""")]
    [InlineData("""__asm__("crc32x %w0, %w0, %w1" : "+r"(sum) : "r"(data));""")]
    [InlineData("""__asm__("crc32x %x0, %w0, %x1" : "+r"(sum) : "r"(data));""")]
    [InlineData("""__asm__("crc32x %w1, %w0, %x1" : "+r"(sum) : "r"(data));""")]
    [InlineData("""__asm__("crc32x %w0, %w0, %x1" : "=r"(sum) : "r"(data), "r"(sum));""")]
    [InlineData("""__asm__("crc32x %w0, %w0, %x1" : "+r"(sum) : "m"(data));""")]
    [InlineData("""__asm__("crc32x %w0, %w0, %x1; crc32x %w0, %w0, %x1" : "+r"(sum) : "r"(data));""")]
    [InlineData("""__asm__("crc32q %w0, %w0, %x1" : "+r"(sum) : "r"(data));""")]
    public void AnotherFormIsReported(string assembly)
    {
        var error = Assert.Throws<CompileException>(() => CompiledProgram.Build(
            $"unsigned checksum(unsigned sum, unsigned long data) {{ {assembly} return sum; }}", Options("-O2")));
        Assert.Contains("inline assembly that is not supported: \"crc32", error.Message);
    }

    // ---- Sums in 64 bits ----

    [Theory]
    [InlineData("-O0", AddressModel.Host)]
    [InlineData("-O1", AddressModel.Host)]
    [InlineData("-O2", AddressModel.Host)]
    [InlineData("-O3", AddressModel.Host)]
    [InlineData("-O2", AddressModel.Isolated)]
    public void ASumIn64BitsIsWhatItIsToTheProgram(string level, AddressModel addresses)
    {
        using var program = CompiledProgram.Build(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Programs", "AArch64", "crc32_sums.c")), Options(level, addresses));

        int line = program.Call<int>("wrong");
        Assert.True(line == 0, $"crc32_sums.c, line {line}");
    }

    /// <summary>
    /// A sum goes from one instruction to the next as the 32 bits that it is, and is widened where it is used as more: on
    /// AArch64 the JIT has an instruction for that, which the next checksum would wait for.
    /// </summary>
    [Theory]
    [InlineData("three")]
    [InlineData("two_a_turn")]
    [InlineData("like_zlib")]
    public void ASumIn64BitsIsNotWidenedOnTheWay(string function)
    {
        using var program = CompiledProgram.Build(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Programs", "AArch64", "crc32_sums.c")), Options("-O2"));
        Assert.Equal(0, MethodCode.Of(program, function).CountOf(OpCodes.Call, OpCodes.Conv_U8));
        Assert.Equal(function == "like_zlib", IsAtOnce(program, function));
    }

    /// <summary>The same of the intrinsic, of a sum that goes through two phis and is begun by another's.</summary>
    [Theory]
    [InlineData("4294967295", true)]
    [InlineData("4294967296", false)]
    public void ASumThatMayHaveMoreBitsStaysInThem(string mask, bool isNarrow)
    {
        using var program = BuildLoop($$"""
            define i64 @loop(i64 %sum, ptr %words, i64 %count, i64 %twice) {
            entry:
              %start = and i64 %sum, {{mask}}
              br label %outer
            outer:
              %round = phi i64 [ 0, %entry ], [ %round.next, %last ]
              %t = phi i64 [ %start, %entry ], [ %s.next, %last ]
              br label %turn
            turn:
              %i = phi i64 [ 0, %outer ], [ %i.next, %turn ]
              %s = phi i64 [ %t, %outer ], [ %s.next, %turn ]
              %word = getelementptr i64, ptr %words, i64 %i
              %data = load i64, ptr %word, align 1
              %half = trunc i64 %s to i32
              %checksum = call i32 @llvm.aarch64.crc32x(i32 %half, i64 %data)
              %s.next = zext i32 %checksum to i64
              %i.next = add i64 %i, 1
              %ends = icmp eq i64 %i.next, %count
              br i1 %ends, label %last, label %turn
            last:
              %round.next = add i64 %round, 1
              %all = icmp eq i64 %round.next, %twice
              br i1 %all, label %exit, label %outer
            exit:
              %high = shl i64 %s.next, 13
              %result = xor i64 %high, %t
              ret i64 %result
            }
            """);
        Assert.True(IsAtOnce(program, "loop"));
        Assert.Equal(isNarrow ? 0 : 2, MethodCode.Of(program, "loop").CountOf(OpCodes.Call, OpCodes.Conv_U8));

        long sum = 0x1_2345_6789;
        long[] words = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        fixed (long* first = words)
        {
            long start = sum & long.Parse(mask, System.Globalization.CultureInfo.InvariantCulture);
            uint once = (uint)words.Aggregate((int)start, Ops.Crc32X), again = (uint)words.Aggregate((int)once, Ops.Crc32X);
            Assert.Equal(((long)once << 13) ^ start, program.Call<long>("loop", sum, (nint)first, 10L, 1L));
            Assert.Equal(((long)again << 13) ^ once, program.Call<long>("loop", sum, (nint)first, 10L, 2L));
        }
    }

    // ---- Loops ----

    /// <summary>The loops of <c>Programs/AArch64/crc32_loops.c</c> that are nothing but the words of memory one after another.</summary>
    private static readonly string[] s_loopsAtOnce =
        ["counted", "bytes_left", "to_an_end", "before_an_end", "down_to_zero", "with_a_sign", "at_least_one"];

    private static readonly string[] s_otherLoops =
    [
        "writes", "every_other", "backwards", "overlapping", "the_same", "volatile_words", "atomic_words", "calls",
        "uses_the_one_before", "adds_them", "until_it_is", "of_changed_words", "castagnoli",
    ];

    private static bool IsAtOnce(CompiledProgram program, string function) => MethodCode.CallsOf(program, function).Contains(nameof(Ops.Crc32Words));

    [Theory]
    [InlineData("-O1")]
    [InlineData("-O2")]
    [InlineData("-O3")]
    public void ALoopOfWordsIsDoneAtOnceAndGivesTheSame(string level)
    {
        using var program = CompiledProgram.Build(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Programs", "AArch64", "crc32_loops.c")), Options(level));
        Assert.All(s_loopsAtOnce, name => Assert.True(IsAtOnce(program, name), name));
        Assert.All(s_otherLoops, name => Assert.False(IsAtOnce(program, name), name));

        // The words end where the memory does: to read more than the loop would is to end the process
        using var memory = LinearMemory.Allocate(1 << 16);
        var random = new Random(20261226);
        random.NextBytes(new Span<byte>((void*)memory.Pointer, 1 << 16));
        nint end = memory.Pointer + (1 << 16);
        int[] counts = [.. Enumerable.Range(0, 40), 63, 64, 65, 100, 1001];
        foreach (int count in counts)
        {
            for (int before = 0; before < 8; before += count < 20 ? 1 : 7)
            {
                nint words = end - before - 8 * Math.Max(count, 1);
                int sum = random.Next(int.MinValue, int.MaxValue), expected = program.Call<int>("one_by_one", sum, words, (long)count);
                foreach (string name in s_loopsAtOnce)
                {
                    int least = name == "at_least_one" && count == 0 ? program.Call<int>("one_by_one", sum, words, 1L) : expected;
                    int actual = name is "down_to_zero" or "with_a_sign" ? program.Call<int>(name, sum, words, count) : program.Call<int>(name, sum, words, (long)count);
                    Assert.True(least == actual, $"{name} of {count} words, {before} bytes before the end");
                }
            }
        }

        // (a count below zero is none)
        Assert.Equal(17, program.Call<int>("with_a_sign", 17, (nint)0, -5));
        Assert.Equal(17, program.Call<int>("before_an_end", 17, end, -5L));
    }

    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"
        declare i32 @llvm.aarch64.crc32x(i32, i64)

        """;

    private static CompiledProgram BuildLoop(string ir, AddressModel addresses = AddressModel.Host) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + ir), "loop.ll")], new CompiledProgram.Options { Link = options => options.AddressModel = addresses });

    /// <summary>Whatever else a turn adds to is as far after the loop as the turns take it.</summary>
    [Fact]
    public void WhatATurnAddsToIsAsFarAfterTheLoop()
    {
        using var program = BuildLoop("""
            define i64 @loop(i32 %sum, ptr %words, i64 %count, i32 %from) {
            entry:
              br label %turn
            turn:
              %i = phi i64 [ 0, %entry ], [ %i.next, %turn ]
              %s = phi i32 [ %sum, %entry ], [ %s.next, %turn ]
              %narrow = phi i32 [ %from, %entry ], [ %narrow.next, %turn ]
              %place = phi ptr [ %words, %entry ], [ %place.next, %turn ]
              %word = getelementptr i64, ptr %words, i64 %i
              %data = load i64, ptr %word, align 1
              %s.next = call i32 @llvm.aarch64.crc32x(i32 %s, i64 %data)
              %i.next = add i64 %i, 1
              %narrow.next = add i32 %narrow, -7
              %place.next = getelementptr i8, ptr %place, i64 -3
              %ends = icmp uge i64 %i.next, %count
              br i1 %ends, label %exit, label %turn
            exit:
              %a = ptrtoint ptr %place.next to i64
              %b = ptrtoint ptr %words to i64
              %c = sub i64 %b, %a
              %d = zext i32 %narrow to i64
              %e = mul i64 %i, 1000003
              %f = add i64 %c, %d
              %g = add i64 %e, %f
              %h = shl i64 %data, 1
              %j = xor i64 %g, %h
              ret i64 %j
            }
            """);
        Assert.True(IsAtOnce(program, "loop"));

        long[] words = [.. Enumerable.Range(0, 100).Select(static i => i * 0x123456789ABCDEFL)];
        fixed (long* first = words)
        {
            for (int count = 1; count < 100; count++)
            {
                long expected = ((3L * count) + (uint)(5 - (7 * (count - 1))) + ((count - 1) * 1000003L)) ^ (words[count - 1] << 1);
                Assert.Equal(expected, program.Call<long>("loop", 1, (nint)first, (long)count, 5));
            }
        }
    }

    /// <summary>A way past the loop that is not for its count: the words are not read then.</summary>
    [Theory]
    [InlineData("label %turn, label %exit", 1)]
    [InlineData("label %exit, label %turn", 0)]
    public void ALoopThatIsNotEnteredReadsNothing(string ways, int enters)
    {
        using var program = BuildLoop($$"""
            define i32 @loop(i32 %sum, ptr %words, i64 %count, i32 %enters) {
            entry:
              %asked = icmp ne i32 %enters, 0
              br i1 %asked, {{ways}}
            turn:
              %left = phi i64 [ %count, %entry ], [ %left.next, %turn ]
              %s = phi i32 [ %sum, %entry ], [ %s.next, %turn ]
              %place = phi ptr [ %words, %entry ], [ %place.next, %turn ]
              %data = load i64, ptr %place, align 1
              %s.next = call i32 @llvm.aarch64.crc32x(i32 %s, i64 %data)
              %place.next = getelementptr i8, ptr %place, i64 8
              %left.next = add i64 %left, -1
              %ends = icmp eq i64 %left.next, 0
              br i1 %ends, label %exit, label %turn
            exit:
              %result = phi i32 [ %sum, %entry ], [ %s.next, %turn ]
              ret i32 %result
            }
            """);
        Assert.True(IsAtOnce(program, "loop"));
        Assert.Equal(3, program.Call<int>("loop", 3, (nint)0, 1000L, 1 - enters));

        long[] words = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        fixed (long* first = words)
        {
            Assert.Equal(words.Aggregate(3, Ops.Crc32X), program.Call<int>("loop", 3, (nint)first, 10L, enters));
        }
    }

    /// <summary>What is tested has 32 bits, and is as much further each turn as is left of the product in those: 0, or 8.</summary>
    [Theory]
    [InlineData(0x20000000, 0, 1, false)]
    [InlineData(0x20000001, 80, 10, true)]
    public void WhatIsTestedWrapsAroundAtItsOwnWidth(int times, int bound, int turns, bool isAtOnce)
    {
        using var program = BuildLoop($$"""
            define i32 @loop(i32 %sum, ptr %words, i32 %bound) {
            entry:
              br label %turn
            turn:
              %i = phi i32 [ 0, %entry ], [ %i.next, %turn ]
              %s = phi i32 [ %sum, %entry ], [ %s.next, %turn ]
              %place = phi ptr [ %words, %entry ], [ %place.next, %turn ]
              %data = load i64, ptr %place, align 1
              %s.next = call i32 @llvm.aarch64.crc32x(i32 %s, i64 %data)
              %place.next = getelementptr i8, ptr %place, i64 8
              %i.next = add i32 %i, 8
              %tested = mul i32 %i.next, {{times}}
              %again = icmp ult i32 %tested, %bound
              br i1 %again, label %turn, label %exit
            exit:
              ret i32 %s.next
            }
            """);
        Assert.Equal(isAtOnce, IsAtOnce(program, "loop"));

        long[] words = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        fixed (long* first = words)
        {
            Assert.Equal(words.Take(turns).Aggregate(3, Ops.Crc32X), program.Call<int>("loop", 3, (nint)first, bound));
        }
    }

    /// <summary>A shift by a byte from before the loop, which is not cut off in the loop.</summary>
    [Fact]
    public void ALoopMayShiftByAByte()
    {
        using var program = BuildLoop("""
            define i32 @loop(i32 %sum, ptr %words, i8 %by, i32 %bound) {
            entry:
              %count = zext i8 %by to i32
              br label %turn
            turn:
              %i = phi i32 [ 0, %entry ], [ %i.next, %turn ]
              %s = phi i32 [ %sum, %entry ], [ %s.next, %turn ]
              %place = phi ptr [ %words, %entry ], [ %place.next, %turn ]
              %data = load i64, ptr %place, align 1
              %s.next = call i32 @llvm.aarch64.crc32x(i32 %s, i64 %data)
              %place.next = getelementptr i8, ptr %place, i64 8
              %i.next = add i32 %i, 1
              %shifted = shl i32 %i.next, %count
              %again = icmp ult i32 %i.next, %bound
              br i1 %again, label %turn, label %exit
            exit:
              ret i32 %s.next
            }
            """);
        Assert.True(IsAtOnce(program, "loop"));

        long[] words = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        fixed (long* first = words)
        {
            Assert.Equal(words.Aggregate(3, Ops.Crc32X), program.Call<int>("loop", 3, (nint)first, (byte)3, 10));
        }
    }

    /// <summary>What is beside a masked pointer may be at the other end of the memory.</summary>
    [Fact]
    public void AMemoryOfTheProgramsOwnIsReadByTheLoop()
    {
        const string Loop = """
            define i32 @loop(i32 %sum, ptr %words, ptr %end) {
            entry:
              br label %turn
            turn:
              %s = phi i32 [ %sum, %entry ], [ %s.next, %turn ]
              %place = phi ptr [ %words, %entry ], [ %place.next, %turn ]
              %data = load i64, ptr %place, align 1
              %s.next = call i32 @llvm.aarch64.crc32x(i32 %s, i64 %data)
              %place.next = getelementptr i8, ptr %place, i64 8
              %ends = icmp eq ptr %place.next, %end
              br i1 %ends, label %exit, label %turn
            exit:
              ret i32 %s.next
            }
            """;
        using var host = BuildLoop(Loop);
        Assert.True(IsAtOnce(host, "loop"));
        using var isolated = BuildLoop(Loop, AddressModel.Isolated);
        Assert.False(IsAtOnce(isolated, "loop"));
    }

    /// <summary>The loop is left as it is on a processor that has the instruction, and on one that has no other way.</summary>
    [Fact]
    public void TurnsAreDoneAtOnceWhereThatIsFaster() =>
        Assert.Equal(!Crc32.IsSupported && Pclmulqdq.IsSupported ? 1000 : 0, Ops.Crc32Turns(1001));
}
