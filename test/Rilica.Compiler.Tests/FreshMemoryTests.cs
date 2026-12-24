using System.Runtime.InteropServices;
using System.Text;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Memory that nothing has touched yet, which is what a kernel's allocator hands out: a block that is written there
/// is only written. The host's kernel gives a page that is read first a page of zeroes that it shares, and the page
/// of its own at the write that follows, which is two faults for one; and where it would have given a large page,
/// it gives small ones from then on.
/// </summary>
public class FreshMemoryTests
{
    private const int PageSize = 4096;

    private const string Header =
        """
        target datalayout = "e-m:e-p:32:32-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20"
        target triple = "wasm32-unknown-unknown"

        declare void @llvm.memset.p0.i32(ptr, i8, i32, i1)
        declare void @llvm.memcpy.p0.p0.i32(ptr, ptr, i32, i1)
        declare void @llvm.memmove.p0.p0.i32(ptr, ptr, i32, i1)

        """;

    /// <summary>What each function does to a page, by its name: all of them take the same arguments.</summary>
    private static readonly (string Name, string Body)[] s_ways =
    [
        ("touch_pages", "store i8 1, ptr %page"),
        ("clear_pages", "call void @llvm.memset.p0.i32(ptr %page, i8 0, i32 4096, i1 false)"),
        ("set_pages", "call void @llvm.memset.p0.i32(ptr %page, i8 7, i32 4096, i1 false)"),
        ("fill_pages", "call void @llvm.memset.p0.i32(ptr %page, i8 %value, i32 %length, i1 false)"),
        ("copy_pages", "call void @llvm.memcpy.p0.p0.i32(ptr %page, ptr %from, i32 4096, i1 false)"),
        ("copy_bytes", "call void @llvm.memcpy.p0.p0.i32(ptr %page, ptr %from, i32 %length, i1 false)"),
        ("move_bytes", "call void @llvm.memmove.p0.p0.i32(ptr %page, ptr %from, i32 %length, i1 false)"),
    ];

    private static CompiledProgram Build()
    {
        var ir = new StringBuilder(Header);
        foreach (var (name, body) in s_ways)
        {
            // The same to each of `count` pages from `to` on, a page after the other
            ir.AppendLine(
                $$"""
                define void @{{name}}(ptr %to, ptr %from, i32 %count, i32 %length, i8 %value) {
                entry:
                  br label %loop
                loop:
                  %i = phi i32 [ 0, %entry ], [ %next, %loop ]
                  %offset = mul i32 %i, 4096
                  %page = getelementptr i8, ptr %to, i32 %offset
                  {{body}}
                  %next = add i32 %i, 1
                  %more = icmp ult i32 %next, %count
                  br i1 %more, label %loop, label %done
                done:
                  ret void
                }
                """);
        }

        var module = ModuleLoader.Load(Encoding.UTF8.GetBytes(ir.ToString()), "fresh.ll");
        return CompiledProgram.Build([module], new CompiledProgram.Options { MemorySize = 96 << 20 });
    }

    [Theory]
    [InlineData("clear_pages")]
    [InlineData("set_pages")]
    [InlineData("fill_pages")]
    [InlineData("copy_pages")]
    [InlineData("copy_bytes")]
    [InlineData("move_bytes")]
    public void APageThatABlockIsWrittenToFirstFaultsAsOneThatAByteIsWrittenTo(string way)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux is the host that is asked how often a thread's accesses to memory faulted.");
        using var program = Build();
        const int Pages = 1024;
        const int Source = 1 << 20, Warm = 2 << 20, Touched = 32 << 20, Written = 64 << 20;

        // The page that is copied from is there, and each function has run once (it is compiled, and what it calls
        // of the runtime and of the C library is bound): what is counted then is the pages' own
        program.Memory.GetSpan(Source, PageSize).Fill(0x5A);
        program.Memory.GetSpan(Warm, PageSize).Fill(1);
        program.Call("touch_pages", Warm, Source, 1, PageSize, (byte)0);
        program.Call(way, Warm, Source, 1, PageSize, (byte)0);

        long touched = FaultsOf(() => program.Call("touch_pages", Touched, Source, Pages, PageSize, (byte)0));
        long written = FaultsOf(() => program.Call(way, Written, Source, Pages, PageSize, (byte)0));

        // (Read first, each page is one fault more than a page that is only written to; with large pages, each is
        // one where the pages that are only written to are one for five hundred)
        Assert.True(
            written <= touched + Pages / 4,
            $"{way} over {Pages} pages that nothing had touched faulted {written} times, where a byte written to each of as many faulted {touched} times");

        byte expected = way switch { "clear_pages" or "fill_pages" => 0, "set_pages" => 7, _ => 0x5A };
        Assert.Equal(-1, program.Memory.GetSpan(Written, Pages * PageSize).IndexOfAnyExcept(expected));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(4096)]
    [InlineData(5000)]
    public void BlocksThatOverlapAreMovedAsIfThroughACopy(int distance)
    {
        using var program = Build();
        const int Start = 1 << 20, Length = 3 * PageSize;
        byte[] pattern = new byte[Length + distance];
        new Random(distance).NextBytes(pattern);

        // To higher addresses, where the first byte of the destination is one that is still to be read
        program.Memory.Write(Start, pattern);
        program.Call("move_bytes", Start + distance, Start, 1, Length, (byte)0);
        Assert.Equal(pattern.AsSpan(0, Length), program.Memory.GetSpan(Start + distance, Length));
        Assert.Equal(pattern.AsSpan(0, distance), program.Memory.GetSpan(Start, distance));

        // And to lower ones
        program.Memory.Write(Start, pattern);
        program.Call("move_bytes", Start, Start + distance, 1, Length, (byte)0);
        Assert.Equal(pattern.AsSpan(distance, Length), program.Memory.GetSpan(Start, Length));
        Assert.Equal(pattern.AsSpan(Length, distance), program.Memory.GetSpan(Start + Length, distance));
    }

    /// <summary>The faults of the calling thread that needed no disk (<c>ru_minflt</c>) while an action ran.</summary>
    private static long FaultsOf(Action action)
    {
        long[] before = new long[32], after = new long[32];
        Assert.Equal(0, getrusage(RusageThread, before));
        action();
        Assert.Equal(0, getrusage(RusageThread, after));
        return after[MinorFaults] - before[MinorFaults];
    }

    private const int RusageThread = 1;

    // struct rusage on 64-bit Linux: two times of two words each, then words, of which ru_minflt is the fifth
    private const int MinorFaults = 8;

    [DllImport("libc", EntryPoint = "getrusage")]
    private static extern int getrusage(int who, [Out] long[] usage);
}
