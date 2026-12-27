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

    /// <summary>The order that blocks are written in is any: one may take what another computes that is written after it.</summary>
    [Theory]
    [MemberData(nameof(Shapes))]
    public void BlocksMayBeWrittenBeforeThoseThatLeadToThem(int ways, int count, string element)
    {
        int size = SizeOf(element), each = count * size, total = ways * count;
        string points = $"<{total} x {element}>", vector = $"<{count} x {element}>";
        using var program = Build($$"""
            define void @apart(ptr %to, ptr %from) {
              br label %read
            taken:
              %v = shufflevector {{points}} %points, {{points}} poison, <{{count}} x i32> {{Mask(Split(ways, count, ways - 1))}}
              store {{vector}} %v, ptr %to, align 1
              ret void
            read:
              %points = load {{points}}, ptr %from, align 1
              br label %taken
            }
            define void @computed(ptr %to, ptr %from) {
              br label %read
            taken:
              %v = shufflevector {{points}} %points, {{points}} poison, <{{count}} x i32> {{Mask(Split(ways, count, 0))}}
              store {{vector}} %v, ptr %to, align 1
              ret void
            combined:
              %points = shufflevector {{points}} %a, {{points}} %b, <{{total}} x i32> {{Mask(Enumerable.Range(0, total).Select(i => i % 2 == 0 ? i : i + total))}}
              br label %taken
            read:
              %a = load {{points}}, ptr %from, align 1
              %p = getelementptr i8, ptr %from, i64 {{ways * each}}
              %b = load {{points}}, ptr %p, align 1
              br label %combined
            }
            define void @together(ptr %to, ptr %from) {
              br label %read
            stored:
              store {{points}} %points, ptr %to, align 1
              ret void
            joined:
              %points = shufflevector {{points}} %all, {{points}} poison, <{{total}} x i32> {{Mask(Join(ways, count))}}
              br label %stored
            read:
              %all = load {{points}}, ptr %from, align 1
              br label %joined
            }
            """);
        byte[] from = Bytes(2 * ways * each);
        Assert.Equal(Taken(from, size, Split(ways, count, ways - 1)), Made(program, "apart", each, from));
        Assert.Equal(Taken(from, size, Split(ways, count, 0).Select(i => i % 2 == 0 ? i : i + total)), Made(program, "computed", each, from));
        Assert.Equal(Taken(from, size, Join(ways, count)), Made(program, "together", ways * each, from));
    }

    /// <summary>A program may ask for vectors of any length, of which only a part is a vector of 128 bits.</summary>
    [Theory]
    [InlineData(4, 24, "i8")]
    [InlineData(4, 40, "i8")]
    [InlineData(4, 48, "i8")]
    [InlineData(4, 12, "i16")]
    [InlineData(4, 24, "i16")]
    [InlineData(4, 12, "i32")]
    [InlineData(3, 24, "i8")]
    [InlineData(3, 48, "i8")]
    [InlineData(3, 24, "i16")]
    public void VectorsOfThreeEighthsAreAsAnyOther(int ways, int count, string element)
    {
        int size = SizeOf(element), each = count * size, total = ways * count;
        string points = $"<{total} x {element}>", vector = $"<{count} x {element}>";
        using var program = Build($$"""
            define void @apart(ptr %to, ptr %from) {
              %points = load {{points}}, ptr %from, align 1
              %v = shufflevector {{points}} %points, {{points}} poison, <{{count}} x i32> {{Mask(Split(ways, count, ways - 1))}}
              store {{vector}} %v, ptr %to, align 1
              ret void
            }
            define void @together(ptr %to, ptr %from) {
              %all = load {{points}}, ptr %from, align 1
              %points = shufflevector {{points}} %all, {{points}} poison, <{{total}} x i32> {{Mask(Join(ways, count))}}
              store {{points}} %points, ptr %to, align 1
              ret void
            }
            """);
        byte[] from = Bytes(ways * each);
        Assert.Equal(Taken(from, size, Split(ways, count, ways - 1)), Made(program, "apart", each, from));
        Assert.Equal(Taken(from, size, Join(ways, count)), Made(program, "together", ways * each, from));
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

    public static TheoryData<int, int, string> LaneShapes => new()
    {
        { 4, 8, "i8" }, { 4, 16, "i8" }, { 2, 8, "i8" }, { 2, 16, "i8" }, { 2, 4, "i16" }, { 2, 8, "i16" }, { 4, 8, "i16" }, { 4, 4, "i16" }, { 2, 4, "i32" }, { 2, 2, "float" },
        { 3, 8, "i8" }, { 3, 16, "i8" }, { 3, 4, "i16" }, { 3, 8, "i16" }, { 3, 2, "i32" }, { 3, 4, "float" }, { 3, 2, "i64" },
    };

    /// <summary>
    /// Points that are not next to each other, read one after the other into places of vectors (<c>ld4</c> of a lane), and
    /// written from there: each in one move, whichever order the places are in.
    /// </summary>
    [Theory]
    [MemberData(nameof(LaneShapes))]
    public void PointsAreReadAndWrittenOneByOne(int ways, int count, string element)
    {
        int size = SizeOf(element), point = ways * size, each = count * size;
        string vector = $"<{count} x {element}>", all = "{ " + string.Join(", ", Enumerable.Repeat(vector, ways)) + " }";
        string name = $"v{count}{(element == "float" ? "f32" : element)}.p0";
        int[] order = [.. Enumerable.Range(0, count).Select(i => i ^ 1)];

        // (the second reads other points as well, whose vectors are put after those of the first)
        string Loads(string to, int start)
        {
            var code = new StringBuilder();
            for (int i = 0; i < count; i++)
            {
                code.Append($"  %{to}p{i} = getelementptr i8, ptr %from, i64 {start + (i * (point + 3))}\n");
                code.Append($"  %{to}{i} = call {all} @llvm.aarch64.neon.ld{ways}lane.{name}(");
                code.Append(string.Join(", ", Enumerable.Range(0, ways).Select(way => i == 0 ? $"{vector} zeroinitializer" : $"{vector} %{to}{i - 1}w{way}")));
                code.Append($", i64 {order[i]}, ptr %{to}p{i})\n");
                code.Append(string.Concat(Enumerable.Range(0, ways).Select(way => $"  %{to}{i}w{way} = extractvalue {all} %{to}{i}, {way}\n")));
            }

            return code.ToString();
        }

        string wide = $"<{2 * count} x {element}>", last = $"{count - 1}w";
        string ir = $$"""
            declare {{all}} @llvm.aarch64.neon.ld{{ways}}lane.{{name}}({{string.Join(", ", Enumerable.Repeat(vector, ways))}}, i64, ptr)
            declare void @llvm.aarch64.neon.st{{ways}}lane.{{name}}({{string.Join(", ", Enumerable.Repeat(vector, ways))}}, i64, ptr)
            define void @one(ptr %to, ptr %from) {
            {{Loads("a", 0)}}
            {{string.Join("\n", Enumerable.Range(0, ways).Select(way => $"  %t{way} = getelementptr i8, ptr %to, i64 {way * each}\n  store {vector} %a{last}{way}, ptr %t{way}, align 1"))}}
              ret void
            }
            define void @both(ptr %to, ptr %from) {
            {{Loads("a", 0)}}
            {{Loads("b", 1)}}
            {{string.Join("\n", Enumerable.Range(0, ways).Select(way => $"  %r{way} = shufflevector {vector} %a{last}{way}, {vector} %b{last}{way}, <{2 * count} x i32> {Mask(Enumerable.Range(0, 2 * count))}\n  %t{way} = getelementptr i8, ptr %to, i64 {2 * way * each}\n  store {wide} %r{way}, ptr %t{way}, align 1"))}}
              ret void
            }
            define void @stored(ptr %to, ptr %from) {
            {{string.Join("\n", Enumerable.Range(0, ways).Select(way => $"  %f{way} = getelementptr i8, ptr %from, i64 {way * each}\n  %v{way} = load {vector}, ptr %f{way}, align 1"))}}
            {{string.Join("\n", order.Select(i => $"  %t{i} = getelementptr i8, ptr %to, i64 {i * point}\n  call void @llvm.aarch64.neon.st{ways}lane.{name}({string.Join(", ", Enumerable.Range(0, ways).Select(way => $"{vector} %v{way}"))}, i64 {i}, ptr %t{i})"))}}
              ret void
            }
            """;
        using var program = Build(ir);
        byte[] from = Bytes(1 + (count * (point + 3)));
        byte[] Read(int start) => [.. Enumerable.Range(0, ways).SelectMany(way => Enumerable.Range(0, count).SelectMany(place =>
            from.Skip(start + (Array.IndexOf(order, place) * (point + 3)) + (way * size)).Take(size)))];
        byte[] first = Read(0), second = Read(1);
        Assert.Equal(first, Made(program, "one", ways * each, from));
        Assert.Equal(first.Chunk(each).Zip(second.Chunk(each)).SelectMany(static pair => (byte[])[.. pair.First, .. pair.Second]), Made(program, "both", 2 * ways * each, from));
        Assert.Equal(Taken(from, size, Join(ways, count)), Made(program, "stored", ways * each, from));

        // (a point of two or four is an element of its bits, one of three with each number of up to 32 is stored in one step)
        bool isStep = ways == 3 && size < 8;
        Assert.Equal(ways == 3 ? 3 * count : count, MethodCode.CallsOf(program, "one").Count(static call => call == "VectorLoadElement"));
        Assert.Equal(isStep ? count : 0, MethodCode.CallsOf(program, "stored").Count(static call => call == "VectorStorePoint"));
        Assert.Equal(isStep ? 0 : ways == 3 ? 3 * count : count, MethodCode.CallsOf(program, "stored").Count(static call => call == "VectorStoreElement"));
        Assert.DoesNotContain("GetElement", MethodCode.CallsOf(program, "stored"));
        Assert.DoesNotContain("WithElement", MethodCode.CallsOf(program, "both"));
    }

    /// <summary>Loads that leave a place as it was, or whose vectors are used in between, are done one element at a time.</summary>
    [Fact]
    public void PlacesThatNoLoadFillsStay()
    {
        const string All = "{ <8 x i8>, <8 x i8>, <8 x i8>, <8 x i8> }";
        using var program = Build($$"""
            declare {{All}} @llvm.aarch64.neon.ld4lane.v8i8.p0(<8 x i8>, <8 x i8>, <8 x i8>, <8 x i8>, i64, ptr)
            define void @f(ptr %to, ptr %from) {
              %v = load <8 x i8>, ptr %from, align 1
              %a = call {{All}} @llvm.aarch64.neon.ld4lane.v8i8.p0(<8 x i8> %v, <8 x i8> %v, <8 x i8> %v, <8 x i8> %v, i64 2, ptr %from)
              %a0 = extractvalue {{All}} %a, 0
              %a1 = extractvalue {{All}} %a, 1
              %a2 = extractvalue {{All}} %a, 2
              %a3 = extractvalue {{All}} %a, 3
              %p = getelementptr i8, ptr %from, i64 9
              %b = call {{All}} @llvm.aarch64.neon.ld4lane.v8i8.p0(<8 x i8> %a0, <8 x i8> %a1, <8 x i8> %a2, <8 x i8> %a3, i64 5, ptr %p)
              %b3 = extractvalue {{All}} %b, 3
              store <8 x i8> %b3, ptr %to, align 1
              %q = getelementptr i8, ptr %to, i64 8
              store <8 x i8> %a1, ptr %q, align 1
              ret void
            }
            """);
        byte[] from = Bytes(16), last = from[..8], first = from[..8];
        (last[2], last[5], first[2]) = (from[3], from[12], from[1]);
        Assert.Equal([.. last, .. first], Made(program, "f", 16, from));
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

    /// <summary>The colours of 16 points: 11 instructions on x64 for three of four, and one on Arm64.</summary>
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
        Assert.Equal(["VectorLoadPoints"], StepsOf(program, "gray"));
    }

    /// <summary>What <c>ld3</c>, <c>ld4</c>, <c>st3</c> and <c>st4</c> are for: one step each, whether a loop became vectors or the program asks for it.</summary>
    [Theory]
    [InlineData(3, 8, "i8")]
    [InlineData(3, 16, "i8")]
    [InlineData(3, 4, "i16")]
    [InlineData(3, 8, "i16")]
    [InlineData(4, 8, "i8")]
    [InlineData(4, 16, "i8")]
    [InlineData(4, 4, "i16")]
    [InlineData(4, 8, "i16")]
    [InlineData(4, 4, "i32")]
    [InlineData(4, 4, "float")]
    public void PointsInMemoryAreOneStep(int ways, int count, string element)
    {
        int size = SizeOf(element), each = count * size, total = ways * count;
        string points = $"<{total} x {element}>", vector = $"<{count} x {element}>", pair = $"<{2 * count} x {element}>", all = Mask(Enumerable.Range(0, 2 * count));
        string vectors = string.Join(", ", Enumerable.Repeat(vector, ways)), name = $"v{count}{(element == "float" ? "f32" : element)}";
        string kept = Mask(Enumerable.Range(0, 2 * count).Select(i => ways == 4 || i < count ? i : -1));
        using var program = Build($$"""
            declare { {{vectors}} } @llvm.aarch64.neon.ld{{ways}}.{{name}}.p0(ptr)
            declare void @llvm.aarch64.neon.st{{ways}}.{{name}}.p0({{vectors}}, ptr)
            declare void @llvm.aarch64.neon.st{{ways}}lane.{{name}}.p0({{vectors}}, i64, ptr)
            define void @loop(ptr %to, ptr %from) {
              %points = load {{points}}, ptr %from, align 1
              {{string.Join("\n  ", Enumerable.Range(0, ways).Select(way => $"%v{way} = shufflevector {points} %points, {points} poison, <{count} x i32> {Mask(Split(ways, count, way))}"))}}
              %first = shufflevector {{vector}} %v{{ways - 1}}, {{vector}} %v1, <{{2 * count}} x i32> {{all}}
              %second = shufflevector {{vector}} %v{{ways - 2}}, {{vector}} {{(ways == 4 ? "%v0" : "poison")}}, <{{2 * count}} x i32> {{kept}}
              %joined = shufflevector {{pair}} %first, {{pair}} %second, <{{total}} x i32> {{Mask(Join(ways, count))}}
              store {{points}} %joined, ptr %to, align 1
              ret void
            }
            define void @asked(ptr %to, ptr %from) {
              %points = call { {{vectors}} } @llvm.aarch64.neon.ld{{ways}}.{{name}}.p0(ptr %from)
              {{string.Join("\n  ", Enumerable.Range(0, ways).Select(way => $"%v{way} = extractvalue {{ {vectors} }} %points, {way}"))}}
              call void @llvm.aarch64.neon.st{{ways}}.{{name}}.p0({{string.Join(", ", Order(ways).Select(way => $"{vector} %v{way}"))}}, ptr %to)
              ret void
            }
            define void @lane(ptr %to, ptr %from) {
              %points = call { {{vectors}} } @llvm.aarch64.neon.ld{{ways}}.{{name}}.p0(ptr %from)
              {{string.Join("\n  ", Enumerable.Range(0, ways).Select(way => $"%v{way} = extractvalue {{ {vectors} }} %points, {way}"))}}
              call void @llvm.aarch64.neon.st{{ways}}lane.{{name}}.p0({{string.Join(", ", Order(ways).Select(way => $"{vector} %v{way}"))}}, i64 {{count - 1}}, ptr %to)
              ret void
            }
            """);
        byte[] from = Bytes(ways * each), expected = Taken(from, size, Enumerable.Range(0, count).SelectMany(i => Order(ways).Select(way => (i * ways) + way)));
        foreach (string function in (string[])["loop", "asked"])
        {
            Assert.Equal(expected, Made(program, function, ways * each, from));
            Assert.Equal(["VectorLoadPoints", "VectorStorePoints"], StepsOf(program, function));
        }

        Assert.Equal(expected[^(ways * size)..], Made(program, "lane", ways * size, from));
        if (ways == 3)
        {
            Assert.Equal(["VectorLoadPoints", "VectorStorePoint"], StepsOf(program, "lane"));
        }

        // (the last element of a point first)
        static int[] Order(int ways) => ways == 4 ? [3, 1, 2, 0] : [2, 1, 1];
    }

    private static string[] StepsOf(CompiledProgram program, string function) =>
        [.. MethodCode.CallsOf(program, function).Where(static name => name.StartsWith("Vector", StringComparison.Ordinal) || name is "Shuffle" or "GetLower" or "GetUpper")];
}

public class VectorGroupTestsWith128Bits() : VectorGroupTests(128);

public class VectorGroupTestsWith256Bits() : VectorGroupTests(256);

public class VectorGroupTestsWith512Bits() : VectorGroupTests(512);
