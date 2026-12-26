using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Vectors of points of three or four elements (<c>VectorGroups</c>): that each element comes from where it is, whether the
/// points are read and written or only computed with, and that no more is done for them than there is to do.
/// </summary>
public abstract unsafe class VectorGroupTests(int widest)
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    public static TheoryData<int, int, string> Shapes
    {
        get
        {
            var shapes = new TheoryData<int, int, string>();
            foreach (int ways in (int[])[3, 4])
            {
                foreach (string element in (string[])["i8", "i16", "i32", "float", "i64"])
                {
                    foreach (int bytes in (int[])[8, 16, 32])
                    {
                        if (bytes > SizeOf(element))
                        {
                            shapes.Add(ways, bytes / SizeOf(element), element);
                        }
                    }
                }
            }

            return shapes;
        }
    }

    private static int SizeOf(string element) => element switch { "i8" => 1, "i16" => 2, "i32" or "float" => 4, _ => 8 };

    private CompiledProgram Build(string ir) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + ir), "groups.ll")], new CompiledProgram.Options
        {
            Link = static options => options.AddressModel = AddressModel.Host,
            Compile = options => options.WidestVector = widest,
        });

    /// <summary>What a function writes that takes the address of so many bytes for it and that of what it reads.</summary>
    private static byte[] Made(CompiledProgram program, string function, int count, byte[] from)
    {
        // (what lies around it is seen to be left alone)
        byte[] made = [.. Enumerable.Repeat((byte)0xA5, count + 32)];
        fixed (byte* to = made, source = from)
        {
            program.Call(function, (nint)to + 16, (nint)source);
        }

        Assert.All(made[..16].Concat(made[^16..]), static each => Assert.Equal(0xA5, each));
        return made[16..^16];
    }

    private static byte[] Bytes(int count) => [.. Enumerable.Range(0, count).Select(static i => (byte)((i * 37) + (i >> 3) + 1))];

    /// <summary>The elements of all points in the order of a mask.</summary>
    private static byte[] Taken(byte[] from, int size, IEnumerable<int> mask) => [.. mask.SelectMany(index => from.Skip(index * size).Take(size))];

    private static string Mask(IEnumerable<int> places) =>
        "<" + string.Join(", ", places.Select(static place => place < 0 ? "i32 poison" : $"i32 {place}")) + ">";

    private static IEnumerable<int> Split(int ways, int count, int way) => Enumerable.Range(0, count).Select(i => (i * ways) + way);

    private static IEnumerable<int> Join(int ways, int count) => Enumerable.Range(0, ways * count).Select(i => (i % ways * count) + (i / ways));

    [Theory]
    [MemberData(nameof(Shapes))]
    public void PointsThatAreReadAreTakenApart(int ways, int count, string element)
    {
        int size = SizeOf(element), each = count * size, total = ways * count;
        string points = $"<{total} x {element}>", vector = $"<{count} x {element}>";

        // All of them; the last one alone, of points that are used as they are as well; and of points that are computed
        string ir = $$"""
            define void @all(ptr %to, ptr %from) {
              %points = load {{points}}, ptr %from, align 1
              {{string.Join("\n  ", Enumerable.Range(0, ways).Select(way => $$"""
              %v{{way}} = shufflevector {{points}} %points, {{points}} poison, <{{count}} x i32> {{Mask(Split(ways, count, way))}}
              %p{{way}} = getelementptr i8, ptr %to, i64 {{way * each}}
              store {{vector}} %v{{way}}, ptr %p{{way}}, align 1
              """))}}
              ret void
            }
            define void @one(ptr %to, ptr %from) {
              %points = load {{points}}, ptr %from, align 1
              store {{points}} %points, ptr %to, align 1
              %v = shufflevector {{points}} %points, {{points}} poison, <{{count}} x i32> {{Mask(Split(ways, count, ways - 1))}}
              %p = getelementptr i8, ptr %to, i64 {{ways * each}}
              store {{vector}} %v, ptr %p, align 1
              ret void
            }
            define void @computed(ptr %to, ptr %from) {
              %bytes = load <{{ways * each}} x i8>, ptr %from, align 1
              %other = xor <{{ways * each}} x i8> %bytes, <{{string.Join(", ", Enumerable.Repeat("i8 90", ways * each))}}>
              %points = bitcast <{{ways * each}} x i8> %other to {{points}}
              %v = shufflevector {{points}} %points, {{points}} poison, <{{count}} x i32> {{Mask(Split(ways, count, 1))}}
              store {{vector}} %v, ptr %to, align 1
              ret void
            }

            """;
        using var program = Build(ir);
        byte[] from = Bytes(ways * each);
        Assert.Equal(Taken(from, size, Enumerable.Range(0, ways).SelectMany(way => Split(ways, count, way))), Made(program, "all", ways * each, from));
        Assert.Equal([.. from, .. Taken(from, size, Split(ways, count, ways - 1))], Made(program, "one", (ways + 1) * each, from));
        Assert.Equal(Taken([.. from.Select(static each => (byte)(each ^ 90))], size, Split(ways, count, 1)), Made(program, "computed", each, from));
    }

    /// <summary>A loop may read the points in one block, and take them apart in others.</summary>
    [Theory]
    [MemberData(nameof(Shapes))]
    public void PointsAreTakenApartInOtherBlocks(int ways, int count, string element)
    {
        int size = SizeOf(element), each = count * size, total = ways * count;
        string points = $"<{total} x {element}>", vector = $"<{count} x {element}>";
        string Of(int way) => $"shufflevector {points} %points, {points} poison, <{count} x i32> {Mask(Split(ways, count, way))}";
        using var program = Build($$"""
            define void @apart(ptr %to, ptr %from) {
              %points = load {{points}}, ptr %from, align 1
              %first = load i8, ptr %from, align 1
              %is = icmp eq i8 %first, 1
              br i1 %is, label %one, label %other
            one:
              %a = {{Of(0)}}
              store {{vector}} %a, ptr %to, align 1
              br label %end
            other:
              %b = {{Of(1)}}
              store {{vector}} %b, ptr %to, align 1
              br label %end
            end:
              %c = {{Of(2)}}
              %p = getelementptr i8, ptr %to, i64 {{each}}
              store {{vector}} %c, ptr %p, align 1
              ret void
            }
            """);
        byte[] from = Bytes(ways * each);
        Assert.Equal(Taken(from, size, Split(ways, count, 0).Concat(Split(ways, count, 2))), Made(program, "apart", 2 * each, from));
        from[0] = 2;
        Assert.Equal(Taken(from, size, Split(ways, count, 1).Concat(Split(ways, count, 2))), Made(program, "apart", 2 * each, from));
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void PointsArePutTogether(int ways, int count, string element)
    {
        int size = SizeOf(element), each = count * size, total = ways * count;
        string vector = $"<{count} x {element}>", pair = $"<{2 * count} x {element}>", points = $"<{total} x {element}>";
        string loads = string.Join("\n  ", Enumerable.Range(0, ways).Select(way => $$"""
              %p{{way}} = getelementptr i8, ptr %from, i64 {{way * each}}
              %v{{way}} = load {{vector}}, ptr %p{{way}}, align 1
              """));
        string all = Mask(Enumerable.Range(0, 2 * count));
        string rest = ways == 4
            ? $"shufflevector {vector} %v2, {vector} %v3, <{2 * count} x i32> {all}"
            : $"shufflevector {vector} %v2, {vector} poison, <{2 * count} x i32> {Mask(Enumerable.Range(0, 2 * count).Select(i => i < count ? i : -1))}";
        string pairs = $$"""
              %first = shufflevector {{vector}} %v0, {{vector}} %v1, <{{2 * count}} x i32> {{all}}
              %second = {{rest}}
            """;

        // As they come, and with an element of each point that is anything; stored, and computed with first
        using var program = Build($$"""
            define void @stored(ptr %to, ptr %from) {
              {{loads}}
            {{pairs}}
              %points = shufflevector {{pair}} %first, {{pair}} %second, <{{total}} x i32> {{Mask(Join(ways, count))}}
              store {{points}} %points, ptr %to, align 1
              ret void
            }
            define void @some(ptr %to, ptr %from) {
              {{loads}}
            {{pairs}}
              %points = shufflevector {{pair}} %first, {{pair}} %second, <{{total}} x i32> {{Mask(Join(ways, count).Select((place, i) => i % ways == 1 ? -1 : place))}}
              store {{points}} %points, ptr %to, align 1
              ret void
            }
            define void @computed(ptr %to, ptr %from) {
              {{loads}}
            {{pairs}}
              %points = shufflevector {{pair}} %first, {{pair}} %second, <{{total}} x i32> {{Mask(Join(ways, count))}}
              %bytes = bitcast {{points}} %points to <{{ways * each}} x i8>
              %other = xor <{{ways * each}} x i8> %bytes, <{{string.Join(", ", Enumerable.Repeat("i8 90", ways * each))}}>
              store <{{ways * each}} x i8> %other, ptr %to, align 1
              ret void
            }
            """);
        byte[] from = Bytes(ways * each), expected = Taken(from, size, Join(ways, count));
        Assert.Equal(expected, Made(program, "stored", ways * each, from));
        Assert.Equal(expected.Select(static each => (byte)(each ^ 90)), Made(program, "computed", ways * each, from));
        byte[] some = Made(program, "some", ways * each, from);
        for (int i = 0; i < some.Length; i++)
        {
            Assert.True(i / size % ways == 1 || some[i] == expected[i], $"byte {i}");
        }
    }

    /// <summary>A load and a store that are volatile are one each, or as many as there are vectors of the widest type.</summary>
    [Fact]
    public void WhatIsVolatileStaysWhole()
    {
        string ir = $$"""
            define void @f(ptr %to, ptr %from) {
              %points = load volatile <64 x i8>, ptr %from, align 1
              %v = shufflevector <64 x i8> %points, <64 x i8> poison, <16 x i32> {{Mask(Split(4, 16, 2))}}
              %first = shufflevector <16 x i8> %v, <16 x i8> %v, <32 x i32> {{Mask(Enumerable.Range(0, 32))}}
              %joined = shufflevector <32 x i8> %first, <32 x i8> %first, <64 x i32> {{Mask(Join(4, 16))}}
              store volatile <64 x i8> %joined, ptr %to, align 1
              ret void
            }
            """;
        using var program = Build(ir);
        byte[] from = Bytes(64);
        Assert.Equal(from.Index().Where(static each => each.Index % 4 == 2).SelectMany(static each => Enumerable.Repeat(each.Item, 4)), Made(program, "f", 64, from));
        Assert.Equal(2 * 512 / widest, MethodCode.Of(program, "f").CountOf(OpCodes.Volatile));
    }

    /// <summary>The colours of 16 points: 11 instructions on x64 for three of four, and seven on Arm64.</summary>
    [Fact]
    public void ThreeColoursOfFourAreSharedWork()
    {
        string ir = $$"""
            define void @gray(ptr %to, ptr %from) {
              %points = load <64 x i8>, ptr %from, align 1
              %a = shufflevector <64 x i8> %points, <64 x i8> poison, <16 x i32> {{Mask(Split(4, 16, 0))}}
              %b = shufflevector <64 x i8> %points, <64 x i8> poison, <16 x i32> {{Mask(Split(4, 16, 1))}}
              %c = shufflevector <64 x i8> %points, <64 x i8> poison, <16 x i32> {{Mask(Split(4, 16, 2))}}
              %d = add <16 x i8> %a, %b
              %e = add <16 x i8> %d, %c
              store <16 x i8> %e, ptr %to, align 1
              ret void
            }
            """;
        using var program = Build(ir);
        byte[] from = Bytes(64);
        Assert.Equal(Enumerable.Range(0, 16).Select(i => (byte)(from[4 * i] + from[(4 * i) + 1] + from[(4 * i) + 2])), Made(program, "gray", 16, from));
        string[] calls = [.. MethodCode.CallsOf(program, "gray").Where(static name => name.StartsWith("Vector", StringComparison.Ordinal) || name is "Shuffle" or "GetLower" or "GetUpper")];
        Assert.Equal(4, calls.Count(static name => name == "VectorArrange"));
        Assert.Equal(11, calls.Length);
    }
}

public class VectorGroupTestsWith128Bits() : VectorGroupTests(128);

public class VectorGroupTestsWith256Bits() : VectorGroupTests(256);

public class VectorGroupTestsWith512Bits() : VectorGroupTests(512);
