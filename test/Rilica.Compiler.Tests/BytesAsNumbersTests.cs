using System.Buffers.Binary;
using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Numbers that a program reads and writes byte by byte (<c>BytesAsNumbers</c>): how many loads and stores are left of it, and that the
/// results are those of the bytes. Beside them is what looks like it and has to stay as it is.
/// </summary>
public unsafe class BytesAsNumbersTests
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        declare void @llvm.memset.p0.i64(ptr, i8, i64, i1)

        """;

    private static readonly byte[] s_bytes = [0x81, 0x72, 0xF3, 0x04, 0x95, 0x66, 0xE7, 0x18, 0xA9, 0x5A, 0xCB, 0x3C, 0x8D, 0x2E, 0xDF, 0x10];

    private static CompiledProgram Build(string code) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + code), "bytes.ll")],
        new CompiledProgram.Options { Link = static options => (options.ExportAllFunctions, options.AddressModel) = (true, AddressModel.Host) });

    private static int LoadsOf(CompiledProgram program, string function) => MethodCode.Of(program, function).Count(static op => op.Name!.StartsWith("ldind", StringComparison.Ordinal));

    private static int StoresOf(CompiledProgram program, string function) => MethodCode.Of(program, function).Count(static op => op.Name!.StartsWith("stind", StringComparison.Ordinal));

    private static bool TurnsBytes(CompiledProgram program, string function) =>
        MethodCode.CallsOf(program, function).Any(static name => name.StartsWith("ReverseEndianness", StringComparison.Ordinal));

    /// <summary>The code that puts a number together of bytes, each from an offset and to a bit of it.</summary>
    private static string Assemble(int bits, params (int Offset, int Shift)[] bytes)
    {
        var code = new StringBuilder();
        string? sum = null;
        for (int i = 0; i < bytes.Length; i++)
        {
            var (offset, shift) = bytes[i];
            code.AppendLine($"%p{i} = getelementptr inbounds i8, ptr %p, i64 {offset}")
                .AppendLine($"%b{i} = load i8, ptr %p{i}, align 1")
                .AppendLine($"%z{i} = zext i8 %b{i} to i{bits}")
                .AppendLine($"%s{i} = shl i{bits} %z{i}, {shift}");
            if (sum is not null)
            {
                code.AppendLine($"%o{i} = or i{bits} {sum}, %s{i}");
            }

            sum = sum is null ? $"%s{i}" : $"%o{i}";
        }

        return code.AppendLine($"ret i{bits} {sum}").ToString();
    }

    [Theory]
    [InlineData(16, 2, false, 1)]
    [InlineData(16, 2, true, 1)]
    [InlineData(32, 2, true, 1)]
    [InlineData(32, 3, false, 2)]
    [InlineData(32, 3, true, 2)]
    [InlineData(32, 4, false, 1)]
    [InlineData(32, 4, true, 1)]
    [InlineData(64, 4, true, 1)]
    [InlineData(64, 5, false, 2)]
    [InlineData(64, 7, true, 3)]
    [InlineData(64, 8, false, 1)]
    [InlineData(64, 8, true, 1)]
    public void ANumberIsReadAtOnce(int bits, int count, bool isBig, int loads)
    {
        // In any order: the first byte first, and the last
        var bytes = Enumerable.Range(0, count).Select(i => (i + 3, 8 * (isBig ? count - 1 - i : i))).ToArray();
        using var program = Build($$"""
            define i{{bits}} @up(ptr %p) {
            {{Assemble(bits, bytes)}}
            }
            define i{{bits}} @down(ptr %p) {
            {{Assemble(bits, [.. Enumerable.Reverse(bytes)])}}
            }
            """);
        ulong expected = bytes.Aggregate(0UL, static (sum, each) => sum | ((ulong)s_bytes[each.Item1] << each.Item2));
        fixed (byte* p = s_bytes)
        {
            foreach (string name in (string[])["up", "down"])
            {
                Assert.Equal(expected, Bits(program.Call(name, (nint)p)!) & (ulong.MaxValue >> (64 - bits)));
                Assert.Equal(loads, LoadsOf(program, name));
                Assert.Equal(isBig, TurnsBytes(program, name));
            }
        }
    }

    private static object Argument(int bits, ulong number) => bits == 32 ? (int)number : (object)(long)number;

    private static ulong Bits(object number) => number switch { int small => (uint)small, long large => (ulong)large, _ => throw new InvalidOperationException() };

    /// <summary>What the number is put together of besides, and where only a part of it is from bytes.</summary>
    [Fact]
    public void TheRestOfANumberStays()
    {
        using var program = Build("""
            define i32 @flags(ptr %p, i32 %x) {
              %b0 = load i8, ptr %p, align 1
              %p1 = getelementptr i8, ptr %p, i64 1
              %b1 = load i8, ptr %p1, align 1
              %z0 = zext i8 %b0 to i32
              %z1 = zext i8 %b1 to i32
              %s0 = shl i32 %z0, 24
              %s1 = shl i32 %z1, 16
              %f = or i32 %s0, %x
              %r = or i32 %f, %s1
              ret i32 %r
            }
            ; The sign of the first byte is that of the number
            define i64 @signed(ptr %p) {
              %b0 = load i8, ptr %p, align 1
              %p1 = getelementptr i8, ptr %p, i64 1
              %b1 = load i8, ptr %p1, align 1
              %z0 = sext i8 %b0 to i64
              %z1 = zext i8 %b1 to i64
              %s0 = shl i64 %z0, 8
              %r = or i64 %s0, %z1
              ret i64 %r
            }
            ; It ends in the middle of the number, where the half is made longer
            define i64 @half(ptr %p) {
              %b0 = load i8, ptr %p, align 1
              %p1 = getelementptr i8, ptr %p, i64 1
              %b1 = load i8, ptr %p1, align 1
              %z0 = sext i8 %b0 to i32
              %z1 = zext i8 %b1 to i32
              %s0 = shl i32 %z0, 8
              %h = or i32 %s0, %z1
              %r = zext i32 %h to i64
              %t = or i64 %r, 4611686018427387904
              ret i64 %t
            }
            ; The upper bits of the byte are cut off
            define i16 @cut(ptr %p) {
              %b0 = load i8, ptr %p, align 1
              %p1 = getelementptr i8, ptr %p, i64 1
              %b1 = load i8, ptr %p1, align 1
              %z0 = zext i8 %b0 to i16
              %z1 = zext i8 %b1 to i16
              %s0 = shl i16 %z0, 12
              %s1 = shl i16 %z1, 4
              %r = or i16 %s0, %s1
              ret i16 %r
            }
            ; Halves of 16 bits, and one of 32
            define i64 @halves(ptr %p) {
              %a = load i16, ptr %p, align 2
              %p1 = getelementptr i8, ptr %p, i64 2
              %b = load i16, ptr %p1, align 2
              %p2 = getelementptr i8, ptr %p, i64 4
              %c = load i32, ptr %p2, align 4
              %za = zext i16 %a to i32
              %zb = zext i16 %b to i32
              %sb = shl i32 %zb, 16
              %l = or i32 %sb, %za
              %zl = zext i32 %l to i64
              %zc = zext i32 %c to i64
              %sc = shl i64 %zc, 32
              %r = or i64 %sc, %zl
              ret i64 %r
            }
            """);
        fixed (byte* p = s_bytes)
        {
            Assert.Equal(unchecked((int)0x81720055), program.Call<int>("flags", (nint)p, 0x55));
            Assert.Equal((1, true), (LoadsOf(program, "flags"), TurnsBytes(program, "flags")));
            Assert.Equal(unchecked((short)0x8172), program.Call<long>("signed", (nint)p));
            Assert.Equal((1, true), (LoadsOf(program, "signed"), TurnsBytes(program, "signed")));
            Assert.Equal(0x40000000_FFFF8172, program.Call<long>("half", (nint)p));
            Assert.Equal(0x1000 | 0x720, program.Call<int>("cut", (nint)p) & 0xFFFF);
            Assert.Equal(BinaryPrimitives.ReadInt64LittleEndian(s_bytes), program.Call<long>("halves", (nint)p));
            Assert.Equal(1, LoadsOf(program, "halves"));
        }
    }

    /// <summary>An address that is computed with an index, and where the bytes are at one that is an index and some more.</summary>
    [Fact]
    public void AnIndexIsAPlace()
    {
        using var program = Build("""
            define i32 @at(ptr %p, i64 %i) {
              %a = getelementptr i8, ptr %p, i64 %i
              %a1 = getelementptr i8, ptr %a, i64 1
              %j = add i64 %i, 2
              %a2 = getelementptr i8, ptr %p, i64 %j
              %q = getelementptr i8, ptr %p, i64 3
              %a3 = getelementptr i8, ptr %q, i64 %i
              %b0 = load i8, ptr %a, align 1
              %b1 = load i8, ptr %a1, align 1
              %b2 = load i8, ptr %a2, align 1
              %b3 = load i8, ptr %a3, align 1
              %z0 = zext i8 %b0 to i32
              %z1 = zext i8 %b1 to i32
              %z2 = zext i8 %b2 to i32
              %z3 = zext i8 %b3 to i32
              %s0 = shl i32 %z0, 24
              %s1 = shl i32 %z1, 16
              %s2 = shl i32 %z2, 8
              %x = or i32 %s0, %s1
              %y = or i32 %s2, %z3
              %r = or i32 %x, %y
              ret i32 %r
            }
            ; Two indices are two places
            define i32 @apart(ptr %p, i64 %i, i64 %j) {
              %a = getelementptr i8, ptr %p, i64 %i
              %c = getelementptr i8, ptr %p, i64 %j
              %a1 = getelementptr i8, ptr %c, i64 1
              %b0 = load i8, ptr %a, align 1
              %b1 = load i8, ptr %a1, align 1
              %z0 = zext i8 %b0 to i32
              %z1 = zext i8 %b1 to i32
              %s1 = shl i32 %z1, 8
              %r = or i32 %z0, %s1
              ret i32 %r
            }
            """);
        fixed (byte* p = s_bytes)
        {
            Assert.Equal(BinaryPrimitives.ReadInt32BigEndian(s_bytes.AsSpan(5)), program.Call<int>("at", (nint)p, 5L));
            Assert.Equal(1, LoadsOf(program, "at"));
            Assert.Equal(s_bytes[2] | (s_bytes[8] << 8), program.Call<int>("apart", (nint)p, 2L, 7L));
            Assert.Equal(2, LoadsOf(program, "apart"));
        }
    }

    [Theory]
    [InlineData("store i8 7, ptr %q, align 1", 2)]
    [InlineData("call void @llvm.memset.p0.i64(ptr %q, i8 7, i64 1, i1 false)", 2)]
    [InlineData("fence seq_cst", 2)]
    [InlineData("%n = load atomic i8, ptr %q acquire, align 1", 3)]
    [InlineData("%n = load i8, ptr %q, align 1", 1)]
    public void NothingWritesBetweenTheBytes(string between, int loads)
    {
        using var program = Build($$"""
            define i32 @read(ptr %p, ptr %q) {
              %b0 = load i8, ptr %p, align 1
              {{between}}
              %p1 = getelementptr i8, ptr %p, i64 1
              %b1 = load i8, ptr %p1, align 1
              %z0 = zext i8 %b0 to i32
              %z1 = zext i8 %b1 to i32
              %s1 = shl i32 %z1, 8
              %r = or i32 %z0, %s1
              ret i32 %r
            }
            """);
        byte[] bytes = [.. s_bytes];
        fixed (byte* p = bytes)
        {
            // (the byte that is written is the first, which was read before)
            Assert.Equal(0x7281, program.Call<int>("read", (nint)p, (nint)p));
            Assert.Equal(loads, LoadsOf(program, "read"));
        }
    }

    [Theory]
    [InlineData("load volatile i8, ptr %p, align 1")]
    [InlineData("load atomic i8, ptr %p monotonic, align 1")]
    public void ALoadThatIsMoreThanAByteStays(string load)
    {
        using var program = Build($$"""
            define i32 @read(ptr %p) {
              %b0 = {{load}}
              %p1 = getelementptr i8, ptr %p, i64 1
              %b1 = load i8, ptr %p1, align 1
              %z0 = zext i8 %b0 to i32
              %z1 = zext i8 %b1 to i32
              %s1 = shl i32 %z1, 8
              %r = or i32 %z0, %s1
              ret i32 %r
            }
            """);
        fixed (byte* p = s_bytes)
        {
            Assert.Equal(0x7281, program.Call<int>("read", (nint)p));
        }

        Assert.Equal(2, LoadsOf(program, "read"));
    }

    /// <summary>A byte that something else wants as well is loaded anyway.</summary>
    [Fact]
    public void AByteThatIsWantedByItselfStays()
    {
        using var program = Build("""
            define i32 @read(ptr %p) {
              %b0 = load i8, ptr %p, align 1
              %p1 = getelementptr i8, ptr %p, i64 1
              %b1 = load i8, ptr %p1, align 1
              %z0 = zext i8 %b0 to i32
              %z1 = zext i8 %b1 to i32
              %s1 = shl i32 %z1, 8
              %r = or i32 %z0, %s1
              %t = mul i32 %r, %z0
              ret i32 %t
            }
            """);
        fixed (byte* p = s_bytes)
        {
            Assert.Equal(0x7281 * 0x81, program.Call<int>("read", (nint)p));
        }

        Assert.Equal(2, LoadsOf(program, "read"));
    }

    // ---- What is written ----

    [Theory]
    [InlineData(32, 2, false, 1)]
    [InlineData(32, 2, true, 1)]
    [InlineData(32, 3, true, 2)]
    [InlineData(32, 4, false, 1)]
    [InlineData(32, 4, true, 1)]
    [InlineData(64, 4, true, 1)]
    [InlineData(64, 8, false, 1)]
    [InlineData(64, 8, true, 1)]
    public void ANumberIsWrittenAtOnce(int bits, int count, bool isBig, int stores)
    {
        var bytes = Enumerable.Range(0, count).Select(i => (Offset: i + 3, Shift: 8 * (isBig ? count - 1 - i : i))).ToArray();
        string Store((int Offset, int Shift) each, int i) => $"""
              %p{i} = getelementptr inbounds i8, ptr %p, i64 {each.Offset}
              %s{i} = lshr i{bits} %x, {each.Shift}
              %t{i} = trunc i{bits} %s{i} to i8
              store i8 %t{i}, ptr %p{i}, align 1
            """;
        using var program = Build($$"""
            define void @up(ptr %p, i{{bits}} %x) {
            {{string.Join("\n", bytes.Select(Store))}}
              ret void
            }
            define void @down(ptr %p, i{{bits}} %x) {
            {{string.Join("\n", Enumerable.Reverse(bytes).Select(Store))}}
              ret void
            }
            """);
        const ulong Number = 0x8172F3049566E718;
        foreach (string name in (string[])["up", "down"])
        {
            byte[] expected = new byte[16], found = new byte[16];
            foreach (var (offset, shift) in bytes)
            {
                expected[offset] = (byte)((bits == 32 ? Number & uint.MaxValue : Number) >> shift);
            }

            fixed (byte* p = found)
            {
                program.Call(name, (nint)p, Argument(bits, Number));
            }

            Assert.Equal(expected, found);
            Assert.Equal(stores, StoresOf(program, name));
            Assert.Equal(isBig, TurnsBytes(program, name));
        }
    }

    /// <summary>Four stores or eight are a vector, whose elements are shifted by as many counts.</summary>
    [Theory]
    [InlineData(4, 32, 8, "24, 16, 8, 0", "ReverseEndianness32")]
    [InlineData(4, 32, 8, "0, 8, 16, 24", null)]
    [InlineData(4, 64, 8, "56, 48, 40, 32", "ReverseEndianness32")]
    [InlineData(8, 64, 8, "56, 48, 40, 32, 24, 16, 8, 0", "ReverseEndianness64")]
    [InlineData(4, 64, 16, "0, 16, 32, 48", null)]
    public void AVectorOfItsBytesIsANumber(int count, int bits, int part, string shifts, string? turned)
    {
        int[] by = [.. shifts.Split(", ").Select(int.Parse)];
        using var program = Build($$"""
            define void @put(ptr %p, i{{bits}} %x) {
              %i = insertelement <{{count}} x i{{bits}}> poison, i{{bits}} %x, i64 0
              %v = shufflevector <{{count}} x i{{bits}}> %i, <{{count}} x i{{bits}}> poison, <{{count}} x i32> zeroinitializer
              %s = lshr <{{count}} x i{{bits}}> %v, <{{string.Join(", ", by.Select(shift => $"i{bits} {shift}"))}}>
              %t = trunc <{{count}} x i{{bits}}> %s to <{{count}} x i{{part}}>
              store <{{count}} x i{{part}}> %t, ptr %p, align 1
              ret void
            }
            """);
        const ulong Number = 0x8172F3049566E718;
        byte[] expected = new byte[16], found = new byte[16];
        for (int i = 0; i < count * part / 8; i++)
        {
            expected[i] = (byte)((bits == 32 ? Number & uint.MaxValue : Number) >> (by[i * 8 / part] + (i * 8 % part)));
        }

        fixed (byte* p = found)
        {
            program.Call("put", (nint)p, Argument(bits, Number));
        }

        Assert.Equal(expected, found);
        Assert.Equal(1, StoresOf(program, "put"));
        Assert.Equal(turned is null ? [] : [turned], MethodCode.CallsOf(program, "put"));
    }

    [Theory]
    [InlineData("%n = load i8, ptr %q, align 1\nstore i8 %n, ptr %r, align 1")]
    [InlineData("store i8 7, ptr %q, align 1")]
    [InlineData("%n = udiv i32 %x, %z\n%m = trunc i32 %n to i8\nstore i8 %m, ptr %r, align 1")]
    public void NothingReadsBetweenTheStores(string between)
    {
        using var program = Build($$"""
            define void @put(ptr %p, i32 %x, ptr %q, ptr %r, i32 %z) {
              %t0 = trunc i32 %x to i8
              store i8 %t0, ptr %p, align 1
              {{between}}
              %s = lshr i32 %x, 8
              %t1 = trunc i32 %s to i8
              %p1 = getelementptr i8, ptr %p, i64 1
              store i8 %t1, ptr %p1, align 1
              ret void
            }
            """);
        byte[] bytes = new byte[8];
        fixed (byte* p = bytes)
        {
            program.Call("put", (nint)p, 0x1234, (nint)(p + 1), (nint)(p + 4), 0x1000);
        }

        Assert.Equal((0x34, 0x12), (bytes[0], bytes[1]));
        Assert.Equal(3, StoresOf(program, "put"));
    }

    /// <summary>What is written there twice is what was written last, and other places of a structure are no matter.</summary>
    [Fact]
    public void StoresToOnePlaceKeepTheirOrder()
    {
        using var program = Build("""
            define void @twice(ptr %p, i32 %x, i32 %y) {
              %p1 = getelementptr i8, ptr %p, i64 1
              %x0 = trunc i32 %x to i8
              %xs = lshr i32 %x, 8
              %x1 = trunc i32 %xs to i8
              %y1 = trunc i32 %y to i8
              store i8 %x1, ptr %p1, align 1
              store i8 %y1, ptr %p1, align 1
              store i8 %x0, ptr %p, align 1
              ret void
            }
            define void @among(ptr %p, i32 %x, i32 %y) {
              %p1 = getelementptr i8, ptr %p, i64 1
              %p2 = getelementptr i8, ptr %p, i64 2
              %p4 = getelementptr i8, ptr %p, i64 4
              %x0 = trunc i32 %x to i8
              %xs = lshr i32 %x, 8
              %x1 = trunc i32 %xs to i8
              %y1 = trunc i32 %y to i8
              store i8 %x0, ptr %p1, align 1
              store i32 %y, ptr %p4, align 4
              store i8 %y1, ptr %p2, align 1
              store i8 %x1, ptr %p, align 1
              ret void
            }
            """);
        byte[] bytes = new byte[8];
        fixed (byte* p = bytes)
        {
            program.Call("twice", (nint)p, 0x1234, 0x5678);
            Assert.Equal<byte>([0x34, 0x78, 0, 0, 0, 0, 0, 0], bytes);
            program.Call("among", (nint)p, 0x1234, 0x5678);
            Assert.Equal<byte>([0x12, 0x34, 0x78, 0, 0x78, 0x56, 0, 0], bytes);
            Assert.Equal(3, StoresOf(program, "among"));
        }
    }

    /// <summary>A chain that is longer than anything is put together of is compiled all the same.</summary>
    [Fact]
    public void ALongChainEnds()
    {
        var code = new StringBuilder("define i64 @chain(ptr %p) {\n%o0 = load i64, ptr %p, align 1\n");
        for (int i = 1; i <= 5000; i++)
        {
            code.AppendLine($"%p{i} = getelementptr i8, ptr %p, i64 {i % 16}\n%b{i} = load i8, ptr %p{i}, align 1\n%z{i} = zext i8 %b{i} to i64\n%s{i} = shl i64 %z{i}, {i % 56}\n%o{i} = or i64 %o{i - 1}, %s{i}");
        }

        using var program = Build(code.AppendLine("ret i64 %o5000\n}").ToString());
        ulong expected = BinaryPrimitives.ReadUInt64LittleEndian(s_bytes);
        for (int i = 1; i <= 5000; i++)
        {
            expected |= (ulong)s_bytes[i % 16] << (i % 56);
        }

        fixed (byte* p = s_bytes)
        {
            Assert.Equal((long)expected, program.Call<long>("chain", (nint)p));
        }
    }

    /// <summary>Numbers of random parts, which are only sometimes such that follow each other, against the parts one by one.</summary>
    [Fact]
    public void AnyPartsGiveTheirNumber()
    {
        var random = new Random(1);
        var code = new StringBuilder();
        var parts = new List<(int Bits, (int Offset, int Shift)[] Loads, (int Offset, int Shift)[] Stores)>();
        for (int n = 0; n < 200; n++)
        {
            int bits = random.Next(2) == 0 ? 32 : 64, count = random.Next(2, 9), start = random.Next(8), shift = random.Next(3) == 0 ? random.Next(8) : 0;
            bool isBig = random.Next(2) == 0;
            (int Offset, int Shift)[] Parts() =>
            [
                .. Enumerable.Range(0, count).Where(_ => random.Next(8) != 0).Select(i =>
                    (start + i, Math.Min(bits - 8, shift + (8 * (random.Next(12) == 0 ? random.Next(count) : isBig ? count - 1 - i : i))))).OrderBy(_ => random.Next()).DefaultIfEmpty((0, 0)),
            ];
            var (loads, stores) = (Parts(), Parts());
            parts.Add((bits, loads, stores));
            code.AppendLine($"define i{bits} @load{n}(ptr %p) {{").Append(Assemble(bits, loads)).AppendLine("}")
                .AppendLine($"define void @store{n}(ptr %p, i{bits} %x) {{");
            for (int i = 0; i < stores.Length; i++)
            {
                code.AppendLine($"%p{i} = getelementptr i8, ptr %p, i64 {stores[i].Offset}\n%s{i} = lshr i{bits} %x, {stores[i].Shift}\n%t{i} = trunc i{bits} %s{i} to i8\nstore i8 %t{i}, ptr %p{i}, align 1");
            }

            code.AppendLine("ret void\n}");
        }

        using var program = Build(code.ToString());
        byte[] found = new byte[16];
        fixed (byte* p = s_bytes, q = found)
        {
            for (int n = 0; n < parts.Count; n++)
            {
                var (bits, loads, stores) = parts[n];
                ulong expected = loads.Aggregate(0UL, static (sum, each) => sum | ((ulong)s_bytes[each.Offset] << each.Shift));
                Assert.Equal(bits == 32 ? (uint)expected : expected, Bits(program.Call($"load{n}", (nint)p)!));

                ulong number = (ulong)random.NextInt64();
                number = bits == 32 ? (uint)number : number;
                byte[] written = new byte[16];
                foreach (var (offset, shift) in stores)
                {
                    written[offset] = (byte)(number >> shift);
                }

                Array.Clear(found);
                program.Call($"store{n}", (nint)q, Argument(bits, number));
                Assert.Equal(written, found);
            }
        }
    }
}
