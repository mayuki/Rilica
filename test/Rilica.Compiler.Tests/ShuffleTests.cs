using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// <c>shufflevector</c> of up to 128 bits: that each byte comes from where the masks say, whatever does it
/// (<c>ShufflePlan</c>) and whichever shuffles before are looked through (<c>ShuffleCombining</c>), and that what a
/// processor has one instruction for is one.
/// </summary>
public abstract unsafe class ShuffleTests(int widest)
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    /// <summary>A vector of the IR while a test writes it: its name, and which byte of the operands (0 to 31) each byte is.</summary>
    /// <remarks>-1 is a byte that is not defined, and -2 one that is zero.</remarks>
    private sealed record Vector(string Name, string Element, int Size, int[] Bytes)
    {
        public int Count => Bytes.Length / Size;
        public string Type => $"<{Count} x {Element}>";
    }

    /// <summary>Writes a function of two vectors of 16 bytes in memory that stores one that it makes of them.</summary>
    private sealed class Writer(string name)
    {
        private readonly StringBuilder _code = new($$"""
            define void @{{name}}(ptr %from, ptr %to) {
              %first = load <16 x i8>, ptr %from, align 1
              %next = getelementptr i8, ptr %from, i64 16
              %second = load <16 x i8>, ptr %next, align 1

            """);

        private int _count;

        public string Name => name;
        public Vector First { get; } = new("%first", "i8", 1, [.. Enumerable.Range(0, 16)]);
        public Vector Second { get; } = new("%second", "i8", 1, [.. Enumerable.Range(16, 16)]);
        public int[] Expected { get; private set; } = [];

        public Vector As(Vector vector, string element)
        {
            int size = SizeOf(element);
            if (vector.Element == element)
            {
                return vector;
            }

            var made = new Vector(vector.Name == "zeroinitializer" ? vector.Name : $"%v{_count++}", element, size, vector.Bytes);
            if (made.Name != vector.Name)
            {
                _code.AppendLine($"  {made.Name} = bitcast {vector.Type} {vector.Name} to {made.Type}");
            }

            return made;
        }

        public Vector Shuffle(Vector first, Vector? second, params int[] mask)
        {
            int size = first.Size, count = first.Count;
            var bytes = new int[mask.Length * size];
            for (int i = 0; i < bytes.Length; i++)
            {
                int element = mask[i / size];
                bytes[i] = element < 0 ? -1 : element < count ? first.Bytes[(element * size) + (i % size)]
                    : second is null ? -1 : second.Bytes[((element - count) * size) + (i % size)];
            }

            var made = new Vector($"%v{_count++}", first.Element, size, bytes);
            string places = string.Join(", ", mask.Select(static index => index < 0 ? "i32 poison" : $"i32 {index}"));
            _code.AppendLine($"  {made.Name} = shufflevector {first.Type} {first.Name}, {first.Type} {second?.Name ?? "poison"}, <{mask.Length} x i32> <{places}>");
            return made;
        }

        public string Store(Vector result)
        {
            Expected = result.Bytes;
            return _code.Append($"  store {result.Type} {result.Name}, ptr %to, align 1\n  ret void\n}}\n").ToString();
        }
    }

    private static int SizeOf(string element) => element switch { "i8" => 1, "i16" => 2, "i32" or "float" => 4, _ => 8 };

    private CompiledProgram Build(string ir) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + ir), "shuffles.ll")], new CompiledProgram.Options
        {
            Link = static options => options.AddressModel = AddressModel.Host,
            Compile = options => options.WidestVector = widest,
        });

    private static void Check(CompiledProgram program, Writer function)
    {
        Span<byte> from = stackalloc byte[32], to = stackalloc byte[16];
        for (int i = 0; i < from.Length; i++)
        {
            from[i] = (byte)(0x81 + (5 * i));
        }

        fixed (byte* source = from, target = to)
        {
            program.Call(function.Name, (nint)source, (nint)target);
        }

        for (int i = 0; i < function.Expected.Length; i++)
        {
            int place = function.Expected[i];
            Assert.True(
                place == -1 || to[i] == (place == -2 ? 0 : from[place]),
                $"{function.Name}: byte {i} is {to[i]:X2} and not the one at {place}: {string.Join(' ', function.Expected)}");
        }
    }

    /// <summary>The masks of one instruction, whichever vector is the first and whatever part of them is not defined.</summary>
    [Theory]
    [InlineData("i8")]
    [InlineData("i16")]
    [InlineData("i32")]
    [InlineData("float")]
    [InlineData("i64")]
    [InlineData("double")]
    public void ElementsOfTwoVectorsArePutTogether(string element)
    {
        int count = 16 / SizeOf(element);
        var masks = new Dictionary<string, (string Method, Func<int, int> Place)>
        {
            ["zip1"] = ("VectorZipLow", i => (i / 2) + ((i & 1) * count)),
            ["zip2"] = ("VectorZipHigh", i => ((count + i) / 2) + ((i & 1) * count)),
            ["uzp1"] = (count == 2 ? "VectorZipLow" : "VectorUnzipEven", static i => 2 * i),
            ["uzp2"] = (count == 2 ? "VectorZipHigh" : "VectorUnzipOdd", static i => (2 * i) + 1),
            ["trn1"] = (count == 2 ? "VectorZipLow" : "VectorTransposeEven", i => (i & ~1) + ((i & 1) * count)),
            ["trn2"] = (count == 2 ? "VectorZipHigh" : "VectorTransposeOdd", i => (i | 1) + ((i & 1) * count)),
            ["select"] = (count == 2 ? "VectorLowerAndUpper" : "ConditionalSelect", i => i + ((i * 5 / 3 & 1) * count)),
            ["reverse"] = (count == 2 ? "VectorPermuteExtract" : "Shuffle", i => count - 1 - i),
            ["any"] = (count == 2 ? "VectorExtract" : "VectorLookUp", i => i == 0 ? count - 1 : i == 1 ? count : ((7 * i) + 3) % (2 * count)),
        };
        for (int start = 1; start < count; start++)
        {
            int from = start;
            masks[$"ext{start}"] = ("VectorExtract", i => from + i);
        }

        if (count == 4)
        {
            masks["halves"] = ("VectorHalves", static i => (int[])[3, 1, 4, 6] is var places ? places[i] : 0);
        }

        var ir = new StringBuilder();
        var functions = new List<(Writer Writer, string? Method)>();
        foreach (var (name, (method, place)) in masks)
        {
            // Whole, the two the other way round, one of them alone, and with a third of the elements not defined
            Add("", method, place);
            Add("_swapped", method, i => place(i) ^ count);
            Add("_first", count > 2 ? WithItself(method) : null, i => place(i) & (count - 1));
            Add("_second", null, i => place(i) | count);
            for (int hole = 0; hole < 3; hole++)
            {
                int without = hole;
                Add($"_without{hole}", null, i => i % 3 == without ? -1 : place(i));
            }

            // (what Arm64 has an instruction for that takes one vector twice)
            static string? WithItself(string method) => method is "VectorHalves" or "VectorLookUp" || !method.StartsWith("Vector", StringComparison.Ordinal)
                ? null
                : "VectorPermute" + method["Vector".Length..];

            void Add(string variant, string? wanted, Func<int, int> at)
            {
                var writer = new Writer(name + variant);
                var made = writer.Shuffle(writer.As(writer.First, element), writer.As(writer.Second, element), [.. Enumerable.Range(0, count).Select(at)]);
                ir.Append(writer.Store(made));
                functions.Add((writer, wanted));
            }
        }

        using var program = Build(ir.ToString());
        foreach (var (writer, method) in functions)
        {
            Check(program, writer);
            if (method is not null)
            {
                Assert.Contains(method, MethodCode.CallsOf(program, writer.Name));
            }
        }
    }

    /// <summary>What assembly has in a register of which it has written the lower half: zeros above it, for which none are made.</summary>
    [Theory]
    [InlineData("i8")]
    [InlineData("i32")]
    [InlineData("i64")]
    [InlineData("double")]
    public void AHalfWithZerosAboveItIsOneInstruction(string element)
    {
        int count = 16 / SizeOf(element);
        var writer = new Writer("lower");
        var zero = new Vector("zeroinitializer", "i8", 1, [.. Enumerable.Repeat(-2, 16)]);
        string ir = writer.Store(writer.Shuffle(writer.As(writer.Second, element), writer.As(zero, element), [.. Enumerable.Range(0, count).Select(i => i < count / 2 ? i : i + count)]));
        using var program = Build(ir);
        Check(program, writer);
        string[] calls = MethodCode.CallsOf(program, "lower");

        Assert.Contains("VectorLower", calls);
        Assert.DoesNotContain("Create", calls);
        Assert.DoesNotContain("VectorZipLow", calls);
    }

    /// <summary>Shuffles of shuffles, of elements that change their width in between.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ShufflesThatFollowEachOtherComputeTheSame(int seed)
    {
        var random = new Random(seed);
        string[] elements = ["i8", "i16", "i32", "i64", "float", "double"];
        var ir = new StringBuilder();
        var functions = new List<Writer>();
        for (int number = 0; number < 300; number++)
        {
            var writer = new Writer($"f{number}");
            var vectors = new List<Vector> { writer.First, writer.Second };
            if (number % 4 == 0)
            {
                vectors.Add(new Vector("zeroinitializer", "i8", 1, [.. Enumerable.Repeat(-2, 16)]));
            }

            int steps = random.Next(2, 9);
            for (int step = 0; step < steps; step++)
            {
                // Of a vector and another as long, more often of late ones
                string element = elements[random.Next(elements.Length)];
                int size = SizeOf(element);
                var first = vectors[Math.Max(random.Next(vectors.Count), random.Next(vectors.Count))];
                var others = vectors.Where(other => other.Bytes.Length == first.Bytes.Length).ToArray();
                var second = random.Next(4) == 0 ? null : others[random.Next(others.Length)];
                int count = first.Bytes.Length / size, results = (random.Next(3) == 0 ? 8 : 16) / size;
                int start = random.Next(2 * count);
                int[] mask = random.Next(5) switch
                {
                    0 => [.. Enumerable.Range(0, results).Select(i => ((i / 2) + ((i & 1) * count)) % (2 * count))],
                    1 => [.. Enumerable.Range(0, results).Select(i => (((count + i) / 2) + ((i & 1) * count)) % (2 * count))],
                    2 => [.. Enumerable.Range(0, results).Select(i => (start + i) % (2 * count))],
                    3 => [.. Enumerable.Range(0, results).Select(i => i % (2 * count))],
                    _ => [.. Enumerable.Range(0, results).Select(_ => random.Next(-1, 2 * count))],
                };
                if (results * size == 8 && size == 8)
                {
                    // (a vector of one element is none that there is)
                    continue;
                }

                vectors.Add(writer.Shuffle(writer.As(first, element), second is null ? null : writer.As(second, element), mask));
            }

            ir.Append(writer.Store(vectors[^1]));
            functions.Add(writer);
        }

        using var program = Build(ir.ToString());
        functions.ForEach(function => Check(program, function));
    }

    /// <summary>
    /// What <c>arm_neon.h</c> writes: vectors cut in halves, those zipped and put together, and elements taken as wider ones.
    /// </summary>
    [Fact]
    public void HalvesThatAreZippedAndPutTogetherAreOneInstruction()
    {
        // vcombine(vzip(vget_low(a), vget_low(b)))
        var zip = new Writer("zip");
        Vector a = zip.Shuffle(zip.First, null, 0, 1, 2, 3, 4, 5, 6, 7), b = zip.Shuffle(zip.Second, null, 0, 1, 2, 3, 4, 5, 6, 7);
        Vector low = zip.Shuffle(a, b, 0, 8, 1, 9, 2, 10, 3, 11), high = zip.Shuffle(a, b, 4, 12, 5, 13, 6, 14, 7, 15);
        string ir = zip.Store(zip.Shuffle(low, high, [.. Enumerable.Range(0, 16)]));

        // vuzp(vzip(a, b)): one of them again, as elements of another width in between
        var back = new Writer("back");
        Vector first = back.As(back.First, "i16"), second = back.As(back.Second, "i16");
        Vector half = back.Shuffle(first, second, 0, 8, 1, 9, 2, 10, 3, 11), rest = back.Shuffle(first, second, 4, 12, 5, 13, 6, 14, 7, 15);
        ir += back.Store(back.Shuffle(back.As(half, "i8"), back.As(rest, "i8"), 2, 3, 6, 7, 10, 11, 14, 15, 18, 19, 22, 23, 26, 27, 30, 31));

        // Pairs of pairs, each of which is one instruction that needs no constant: three at once would need two
        var pairs = new Writer("pairs");
        first = pairs.As(pairs.First, "i16");
        second = pairs.As(pairs.Second, "i16");
        half = pairs.Shuffle(first, second, 0, 8, 1, 9, 2, 10, 3, 11);
        rest = pairs.Shuffle(first, second, 4, 12, 5, 13, 6, 14, 7, 15);
        ir += pairs.Store(pairs.Shuffle(pairs.As(half, "i64"), pairs.As(rest, "i64"), 0, 2));

        // Vectors of 64 bits, and upper halves, with their elements in any order: next to each other, and those permuted
        var small = new Writer("small");
        a = small.Shuffle(small.First, null, 0, 1, 2, 3, 4, 5, 6, 7);
        b = small.Shuffle(small.Second, null, 0, 1, 2, 3, 4, 5, 6, 7);
        ir += small.Store(small.Shuffle(a, b, 7, 8, 9, 10, 11, 12, 13, 14));
        var upper = new Writer("upper");
        ir += upper.Store(upper.Shuffle(upper.First, upper.Second, 31, 8, 24, 9, 10, 25, 11, 26, 15, 27, 28, 14, 13, 29, 30, 12));

        using var program = Build(ir);
        Check(program, zip);
        Check(program, back);
        Check(program, pairs);
        Check(program, small);
        Check(program, upper);
        Assert.Equal(["VectorZipLow", "VectorPermuteExtract"], ShufflesOf(program, "small"));
        Assert.Equal(["VectorZipHigh", "Shuffle"], ShufflesOf(program, "upper"));
        Assert.Equal(["VectorZipLow"], ShufflesOf(program, "zip"));
        Assert.Empty(ShufflesOf(program, "back"));
        Assert.Equal(["VectorZipLow", "VectorZipHigh", "VectorZipLow"], ShufflesOf(program, "pairs"));

        static string[] ShufflesOf(CompiledProgram program, string function) =>
            [.. MethodCode.CallsOf(program, function).Where(static name => name.StartsWith("VectorZip", StringComparison.Ordinal) || name is "Shuffle" or "VectorPermuteExtract")];
    }

    /// <summary>
    /// What newer versions of clang make of vectors of one element (<c>int64x1_t</c>): the bits of a vector of 64 bits as a
    /// number that is the first element of another. It is a shuffle, and nothing leaves a register of vectors for it.
    /// </summary>
    [Fact]
    public void AVectorThatIsANumberInBetweenIsAVector()
    {
        using var program = Build("""
            define void @joined(ptr %from, ptr %to) {
              %a = load <4 x i16>, ptr %from, align 2
              %next = getelementptr i8, ptr %from, i64 16
              %b = load <2 x float>, ptr %next, align 4
              %x = bitcast <4 x i16> %a to i64
              %one = insertelement <1 x i64> poison, i64 %x, i64 0
              %y = bitcast <2 x float> %b to i64
              %other = insertelement <1 x i64> undef, i64 %y, i64 0
              %both = shufflevector <1 x i64> %other, <1 x i64> %one, <2 x i32> <i32 0, i32 1>
              store <2 x i64> %both, ptr %to, align 8
              ret void
            }

            define i64 @first(ptr %from, ptr %to) {
              %a = load <8 x i8>, ptr %from, align 2
              %x = bitcast <8 x i8> %a to double
              %one = insertelement <2 x double> poison, double %x, i64 0
              %next = getelementptr i8, ptr %from, i64 16
              %b = load <2 x double>, ptr %next, align 8
              %both = shufflevector <2 x double> %b, <2 x double> %one, <2 x i32> <i32 1, i32 2>
              store <2 x double> %both, ptr %to, align 8
              %number = bitcast double %x to i64
              ret i64 %number
            }
            """);
        byte[] from = [.. Enumerable.Range(1, 32).Select(static i => (byte)(i * 7))], to = new byte[16];
        fixed (byte* source = from, result = to)
        {
            program.Call("joined", (nint)source, (nint)result);
            Assert.Equal([.. from[16..24], .. from[..8]], to);
            Assert.Equal(BitConverter.ToInt64(from), program.Call("first", (nint)source, (nint)result));
            Assert.Equal([.. from[24..], .. from[..8]], to);
        }

        // (the function that returns the number too takes it from the vector for that alone)
        Assert.DoesNotContain("ToScalar", MethodCode.CallsOf(program, "joined"));
        Assert.Single(MethodCode.CallsOf(program, "first"), static call => call == "ToScalar");
    }
}

public class ShuffleTestsWith128Bits() : ShuffleTests(128);

public class ShuffleTestsWith256Bits() : ShuffleTests(256);

public class ShuffleTestsWith512Bits() : ShuffleTests(512);
