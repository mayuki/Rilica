using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The least or the greatest of numbers that a block has in vectors (<c>ExtremesOfVectors</c>): that it is taken from these vectors, that it is not where they
/// hold something else or too little, and that the results are those of comparing the numbers one by one.
/// </summary>
public unsafe class ExtremesOfVectorsTests
{
    private const int Count = 13;

    private static readonly int[] s_numbers = [0, 1, 2, 100, 255, 32767, 32768, 65535, 65536, int.MaxValue, int.MinValue, int.MinValue + 1, -65536, -32769, -32768, -100, -2, -1];

    public static TheoryData<string> Kinds => ["smin", "smax", "umin", "umax"];

    /// <summary>
    /// A loop that has numbers <c>%n0</c> to <c>%n12</c> in each turn and computes <c>%v</c> of them, which it writes; and the sum of what the vectors in
    /// <paramref name="kept"/> hold.
    /// </summary>
    private static CompiledProgram Build(string kind, string code, params (string Vector, int Count)[] kept) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            {{string.Join("\n", Kinds.Select(static each => $"declare i32 @llvm.{each.Data}.i32(i32, i32)"))}}
            declare i32 @llvm.vector.reduce.add.v4i32(<4 x i32>)
            declare i32 @llvm.vector.reduce.add.v2i32(<2 x i32>)
            define void @run(ptr %from, ptr %to, i64 %n) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %j, %loop ]
              %row = getelementptr [{{Count}} x i32], ptr %from, i64 %i
              {{string.Join("\n", Enumerable.Range(0, Count).Select(static i => $"%p{i} = getelementptr i32, ptr %row, i64 {i}\n%n{i} = load i32, ptr %p{i}"))}}
              {{code.Replace("extreme", $"call i32 @llvm.{kind}.i32", StringComparison.Ordinal)}}
              %pv = getelementptr [2 x i32], ptr %to, i64 %i
              store i32 %v, ptr %pv
              {{string.Join("\n", kept.Select(static (each, i) => $"%sum{i} = call i32 @llvm.vector.reduce.add.v{each.Count}i32(<{each.Count} x i32> {each.Vector})\n%all{i} = add i32 {(i == 0 ? "0" : $"%all{i - 1}")}, %sum{i}"))}}
              %ps = getelementptr i32, ptr %pv, i64 1
              store i32 {{(kept.Length == 0 ? "0" : $"%all{kept.Length - 1}")}}, ptr %ps
              %j = add i64 %i, 1
              %again = icmp ult i64 %j, %n
              br i1 %again, label %loop, label %done
            done:
              ret void
            }
            """), "extremes.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    /// <summary>A vector of the numbers with these places.</summary>
    private static string Vector(string name, params int[] places) => string.Concat(places.Select((place, i) =>
        $"{(i == places.Length - 1 ? name : $"{name}.{i}")} = insertelement <{places.Length} x i32> {(i == 0 ? "poison" : $"{name}.{i - 1}")}, i32 %n{place}, i64 {i}\n"));

    /// <summary>The numbers with these places compared one after another, <c>%v</c> in the end.</summary>
    private static string Compared(params int[] places) => string.Concat(places.Skip(1).Select((place, i) =>
        $"{(i == places.Length - 2 ? "%v" : $"%c{i}")} = extreme(i32 %n{place}, i32 {(i == 0 ? $"%n{places[0]}" : $"%c{i - 1}")})\n"));

    /// <summary>Runs the loop over many numbers, and compares with what the numbers with these places have as their least or greatest.</summary>
    private static void HasResults(CompiledProgram program, string kind, int[] compared, int[] summed)
    {
        const int Rows = 200;
        var random = new Random(7);
        int[] from = new int[Rows * Count], to = new int[Rows * 2];
        for (int i = 0; i < from.Length; i++)
        {
            from[i] = random.Next(3) == 0 ? random.Next(int.MinValue, int.MaxValue) : s_numbers[random.Next(s_numbers.Length)];
        }

        fixed (int* a = from, b = to)
        {
            program.Call("run", (nint)a, (nint)b, (long)Rows);
        }

        for (int row = 0; row < Rows; row++)
        {
            var numbers = compared.Select(place => from[(row * Count) + place]);
            int expected = kind switch { "smin" => numbers.Min(), "smax" => numbers.Max(), "umin" => (int)numbers.Min(static x => (uint)x), _ => (int)numbers.Max(static x => (uint)x) };
            Assert.Equal((expected, summed.Aggregate(0, (sum, place) => sum + from[(row * Count) + place])), (to[row * 2], to[(row * 2) + 1]));
        }
    }

    /// <summary>How often a vector's least or greatest element is taken.</summary>
    private static int TakenFromVectors(CompiledProgram program) => MethodCode.CallsOf(program, "run").Count(static name => name is "VectorMinAcross" or "VectorMaxAcross");

    private static int ComparedAlone(CompiledProgram program) => MethodCode.Of(program, "run").Count(static code => code.FlowControl is System.Reflection.Emit.FlowControl.Cond_Branch) - 1;

    /// <summary>As LLVM leaves it of a filter that looks at twelve points around one: vectors of four and of two, and one with the number itself in all places.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public void NumbersInVectorsAreNotComparedOneByOne(string kind)
    {
        string vectors = Vector("%a", 1, 2, 3, 4) + Vector("%b", 5, 6, 7, 8) + Vector("%c", 9, 10) + Vector("%d", 11, 12) +
            "%e.0 = insertelement <4 x i32> poison, i32 %n0, i64 0\n%e = shufflevector <4 x i32> %e.0, <4 x i32> poison, <4 x i32> zeroinitializer\n";
        int[] order = [0, 9, 11, 1, 2, 3, 4, 10, 12, 5, 6, 7, 8];
        using var program = Build(kind, vectors + Compared(order), ("%a", 4), ("%b", 4), ("%c", 2), ("%d", 2), ("%e", 4));
        Assert.Equal((1, 0), (TakenFromVectors(program), ComparedAlone(program)));
        HasResults(program, kind, order, [.. Enumerable.Range(1, 12), 0, 0, 0, 0]);
    }

    /// <summary>What is in no vector is compared with what these give, and a number that is in two vectors or twice among those compared counts once.</summary>
    [Theory]
    [MemberData(nameof(Kinds))]
    public void OtherNumbersAreComparedWithTheResult(string kind)
    {
        using var program = Build(kind, Vector("%a", 1, 2, 3, 4) + Vector("%b", 4, 5, 5, 2) + Compared(0, 1, 2, 3, 4, 5, 3, 6), ("%a", 4), ("%b", 4));
        Assert.Equal((1, 2), (TakenFromVectors(program), ComparedAlone(program)));
        HasResults(program, kind, [0, 1, 2, 3, 4, 5, 6], [1, 2, 3, 4, 4, 5, 5, 2]);
    }

    /// <summary>Of a tree of comparisons as of a chain, and both the least and the greatest of the same numbers.</summary>
    [Fact]
    public void SeveralAreTakenFromTheSameVectors()
    {
        using var program = Build(
            "smax",
            Vector("%a", 1, 2, 3, 4) + """
            %x = extreme(i32 %n1, i32 %n3)
            %y = extreme(i32 %n4, i32 %n2)
            %most = extreme(i32 %x, i32 %y)
            %l1 = call i32 @llvm.smin.i32(i32 %n1, i32 %n3)
            %l2 = call i32 @llvm.smin.i32(i32 %l1, i32 %n4)
            %least = call i32 @llvm.smin.i32(i32 %l2, i32 %n2)
            %least.also = xor i32 %least, %n0
            %most.also = xor i32 %most, %n0
            %v = extreme(i32 %least.also, i32 %most.also)
            """,
            ("%a", 4));
        Assert.Equal((2, 1), (TakenFromVectors(program), ComparedAlone(program)));
        int[] from = [0, -5, 7, 100, 3, 0, 0, 0, 0, 0, 0, 0, 0], to = new int[2];
        fixed (int* a = from, b = to)
        {
            program.Call("run", (nint)a, (nint)b, 1L);
            Assert.Equal((100, 105), (to[0], to[1]));
            from[0] = -1;
            program.Call("run", (nint)a, (nint)b, 1L);
            Assert.Equal((4, 105), (to[0], to[1]));
        }
    }

    public static TheoryData<string, string, int[], int[], int> LeftAlone => new()
    {
        { "fewer than four in vectors", Vector("%a", 1, 2) + Compared(0, 1, 2, 3, 4), [0, 1, 2, 3, 4], [1, 2], 2 },
        { "a vector with another number", Vector("%a", 1, 2, 3, 5) + Compared(0, 1, 2, 3, 4), [0, 1, 2, 3, 4], [1, 2, 3, 5], 4 },
        { "a vector that comes after", Compared(0, 1, 2, 3, 4) + Vector("%a", 1, 2, 3, 4), [0, 1, 2, 3, 4], [1, 2, 3, 4], 4 },
        { "a vector that is not full", "%a.0 = insertelement <4 x i32> zeroinitializer, i32 %n1, i64 1\n%a.1 = insertelement <4 x i32> %a.0, i32 %n2, i64 2\n%a = insertelement <4 x i32> %a.1, i32 %n3, i64 3\n" + Compared(0, 1, 2, 3), [0, 1, 2, 3], [1, 2, 3], 4 },
    };

    [Theory]
    [MemberData(nameof(LeftAlone))]
    public void OthersAreComparedOneByOne(string because, string code, int[] compared, int[] summed, int count)
    {
        using var program = Build("umin", code, ("%a", count));
        Assert.True(TakenFromVectors(program) == 0, because);
        HasResults(program, "umin", compared, summed);
    }

    /// <summary>What another instruction takes as well has to be there, so that only what is compared before it and after it is taken together.</summary>
    [Fact]
    public void AResultOnTheWayStays()
    {
        const string Code = """
            %x1 = extreme(i32 %n1, i32 %n2)
            %x2 = extreme(i32 %x1, i32 %n3)
            %x3 = extreme(i32 %x2, i32 %n4)
            %x4 = extreme(i32 %x3, i32 %n5)
            %is = icmp eq i32 %x3, %x4
            %v = select i1 %is, i32 %x4, i32 -7
            """;
        using var program = Build("smin", Vector("%a", 1, 2, 3, 4) + Vector("%b", 1, 2, 3, 5) + Code, ("%a", 4), ("%b", 4));
        Assert.Equal(1, TakenFromVectors(program));
        int[] from = [0, 9, 8, 7, 6, 6, 0, 0, 0, 0, 0, 0, 0], to = new int[2];
        fixed (int* a = from, b = to)
        {
            program.Call("run", (nint)a, (nint)b, 1L);
            Assert.Equal(6, to[0]);
            from[5] = 5;
            program.Call("run", (nint)a, (nint)b, 1L);
            Assert.Equal(-7, to[0]);
        }
    }

    /// <summary>In a block that nothing leads to a vector may be put together from itself, so that it has no first element.</summary>
    [Theory]
    [InlineData("%a = insertelement <4 x i32> %a, i32 %n, i64 0")]
    [InlineData("%a = insertelement <4 x i32> %b, i32 %n, i64 0\n%b = insertelement <4 x i32> %a, i32 %n, i64 1")]
    public void AVectorPutTogetherFromItself(string vectors)
    {
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes($$"""
                target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                target triple = "aarch64-unknown-linux-musl"

                declare i32 @llvm.umin.i32(i32, i32)
                define i32 @run(i32 %n) {
                  ret i32 %n
                lost:
                  {{vectors}}
                  %x = call i32 @llvm.umin.i32(i32 %n, i32 1)
                  %y = call i32 @llvm.umin.i32(i32 %x, i32 2)
                  %z = call i32 @llvm.umin.i32(i32 %y, i32 3)
                  ret i32 %z
                }
                """), "itself.ll")],
            new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });
        Assert.Equal(5, program.Call("run", 5));
    }
}
