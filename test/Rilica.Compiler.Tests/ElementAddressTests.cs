using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Loops that go from one element of a table to the next by an index computed of what was loaded: that the index is held
/// where the JIT for Arm64 leaves it to the instruction that loads, that it is not where that gains nothing, and that the
/// loops compute what the IR says in either case.
/// </summary>
public unsafe class ElementAddressTests
{
    /// <summary>
    /// A loop that takes at most <c>%n</c> steps through a table as long as what it finds is more than <c>%limit</c>, and
    /// adds up what it found. <c>%i</c> is the index of the next element, made of the one before, <c>%x</c>, of 32 bits.
    /// </summary>
    private static string Loop(string load, string more = "") => $$"""
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        define i32 @walk(ptr %table, i32 %from, i32 %y, i32 %limit, i32 %n) {
          br label %loop
        loop:
          %x = phi i32 [ %from, %0 ], [ %v, %next ]
          %left = phi i32 [ %n, %0 ], [ %less, %next ]
          %sum = phi i32 [ 0, %0 ], [ %all, %next ]
          {{load}}
          %goes = icmp sgt i32 %v, %limit
          br i1 %goes, label %next, label %end
        next:
          %found = add i32 %sum, %v
          {{(more.Length > 0 ? more : "%all = xor i32 %found, 1")}}
          %less = add i32 %left, -1
          %again = icmp ne i32 %less, 0
          br i1 %again, label %loop, label %end
        end:
          %r = phi i32 [ %sum, %loop ], [ %all, %next ]
          ret i32 %r
        }
        """;

    /// <summary>Compiles a loop, compares what it gives with C#'s for some tables, and tells whether it holds its index.</summary>
    private static bool Holds<T>(string code, Func<int, int, int, int> index, Func<int, int, int, int>? more = null, AddressModel model = AddressModel.Host)
        where T : unmanaged, IConvertible
    {
        using var program = CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(code), "walk.ll")], new CompiledProgram.Options
        {
            Link = options => options.AddressModel = model,
        });
        if (model == AddressModel.Host)
        {
            // What an element holds is a number that leads to another, of 64: the indices are from -32 to 31, or from 0
            var random = new Random(1);
            var table = new T[128];
            fixed (T* start = table)
            {
                for (int round = 0; round < 50; round++)
                {
                    for (int i = 0; i < table.Length; i++)
                    {
                        table[i] = (T)Convert.ChangeType(random.Next(0, 32), typeof(T));
                    }

                    int from = random.Next(0, 32), y = random.Next(1, 32), limit = random.Next(-1, 3), n = random.Next(1, 100);
                    int x = from, sum = 0;
                    for (int left = n; left != 0; left--)
                    {
                        int v = table[64 + index(x, y, left)].ToInt32(null);
                        if (v <= limit)
                        {
                            break;
                        }

                        sum = more is null ? (sum + v) ^ 1 : more(sum + v, x, v);
                        x = v;
                    }

                    Assert.Equal(sum, program.Call<int>("walk", (nint)(start + 64), from, y, limit, n));
                }
            }
        }

        var written = MethodCode.Of(program, "walk");
        return written.CountOf(OpCodes.Conv_Ovf_U8_Un, OpCodes.Pop) + written.CountOf(OpCodes.Conv_Ovf_I8, OpCodes.Pop) > 0;
    }

    private const string Masked = "%i = and i32 %x, %y\n%w = zext i32 %i to i64\n";
    private const string Shorts = "%p = getelementptr inbounds i16, ptr %table, i64 %w\n%h = load i16, ptr %p, align 2\n%v = zext i16 %h to i32";

    [Fact]
    public void AnIndexOfTwoValuesIsHeld()
    {
        // As zlib's search goes along the chain of the places that hash alike, with elements of each size; the element is the
        // next index as it is, or extended before
        Assert.True(Holds<ushort>(Loop(Masked + Shorts), static (x, y, _) => x & y));
        Assert.True(Holds<sbyte>(Loop(Masked + "%p = getelementptr inbounds i8, ptr %table, i64 %w\n%h = load i8, ptr %p, align 1\n%v = sext i8 %h to i32"), static (x, y, _) => x & y));
        Assert.True(Holds<int>(Loop(Masked + "%p = getelementptr inbounds i32, ptr %table, i64 %w\n%v = load i32, ptr %p, align 4"), static (x, y, _) => x & y));
        Assert.True(Holds<int>(Loop(Masked + "%p = getelementptr inbounds [64 x i32], ptr %table, i64 0, i64 %w\n%v = load volatile i32, ptr %p, align 4"), static (x, y, _) => x & y));
    }

    [Fact]
    public void AnIndexWithASignIsHeld() =>
        Assert.True(Holds<ushort>(Loop("%i = sub i32 %x, %y\n%w = sext i32 %i to i64\n" + Shorts), static (x, y, _) => x - y));

    [Fact]
    public void AnElementThatIsUsedAgainIsKept()
    {
        // The one that led here is still used after the next is loaded: each has a local of its own
        Assert.False(Holds<ushort>(Loop(Masked + Shorts, "%z = mul i32 %x, 5\n%all = add i32 %found, %z"), static (x, y, _) => x & y, static (sum, x, _) => sum + (x * 5)));
    }

    [Fact]
    public void WhatTheJitOrdersAnywayIsNotHeld()
    {
        // An index that takes no more registers than the table's address: the element itself, and one with a constant
        Assert.False(Holds<ushort>(Loop("%w = zext i32 %x to i64\n" + Shorts), static (x, _, _) => x));
        Assert.False(Holds<ushort>(Loop("%i = and i32 %x, 15\n%w = zext i32 %i to i64\n" + Shorts), static (x, _, _) => x & 15));
    }

    [Fact]
    public void WhatNoInstructionHasIsNotHeld()
    {
        // Elements further apart than what is loaded is long, and a constant added to the address
        Assert.False(Holds<int>(Loop(Masked + "%p = getelementptr inbounds i32, ptr %table, i64 %w\n%h = load i16, ptr %p, align 2\n%v = zext i16 %h to i32"), static (x, y, _) => x & y));
        Assert.False(Holds<ushort>(Loop(Masked + "%o = getelementptr inbounds i16, ptr %table, i64 %w\n%p = getelementptr inbounds i8, ptr %o, i64 2\n%h = load i16, ptr %p, align 2\n%v = zext i16 %h to i32"), static (x, y, _) => (x & y) + 1));
    }

    [Fact]
    public void AnIndexThatNoElementLeadsToIsNotHeld() =>
        Assert.False(Holds<ushort>(Loop("%i = and i32 %left, %y\n%w = zext i32 %i to i64\n" + Shorts), static (_, y, left) => left & y));

    [Fact]
    public void AMemoryOfTheProgramsOwnHasOtherAddresses() =>
        Assert.False(Holds<ushort>(Loop(Masked + Shorts), static (x, y, _) => x & y, model: AddressModel.Isolated));
}
