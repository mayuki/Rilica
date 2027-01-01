using System.Runtime.InteropServices;
using System.Text;
using Rilica.Compiler;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;
using BindingFlags = System.Reflection.BindingFlags;

namespace Rilica.AArch64.Tests;

/// <summary>Assembly in the C of a program: between its statements, as whole functions and between these.</summary>
public sealed class InlineAssemblyTests
{
    private const string Head =
        """
        typedef unsigned long long u64;
        typedef unsigned int u32;
        #define CHECK(x) do { if (!(x)) return __LINE__; } while (0)
        #line 1

        """;

    public static TheoryData<AddressModel> Models() => [AddressModel.Isolated, AddressModel.Host];

    private static Module Read(byte[] file, string name, bool hasModuleLevel = true)
    {
        var module = ModuleLoader.Load(file, name, new AssemblyOptions(Compiler.Compiler.IsCompiled, hasModuleLevel));
        MachineCodeObject.ReadAssembly(module);
        return module;
    }

    private static Module ReadC(string source, string name = "test.c", string optimization = "-O2") =>
        Read(Clang.CompileToBitcode(Head + source, Clang.TripleAArch64, [optimization]), name);

    private static CompiledProgram Build(IEnumerable<Module> modules, AddressModel model = AddressModel.Isolated, Action<CompilerOptions>? compile = null) =>
        CompiledProgram.Build(modules, new CompiledProgram.Options
        {
            Compile = compile,
            Link = options =>
            {
                options.AddressModel = model;
                options.MachineCode = new MachineCodeBinder();
            },
        });

    private static void Check(string source, AddressModel model = AddressModel.Isolated)
    {
        foreach (string optimization in (string[])["-O2", "-O0"])
        {
            using var program = Build([ReadC(source, optimization: optimization)], model);
            Assert.Equal(0, program.Call<int>("check"));
        }
    }

    // ---- In the place of the call ----

    private const string Product =
        """
        // d += s * b: a piece for each word, which hands the carry and the pointers on
        __attribute__((noinline)) u64 multiply(u64 *d, const u64 *s, int n, u64 b) {
            u64 c = 0;
            while (n-- > 0)
                __asm__("ldr x4, [%1], #8\n\tldr x5, [%2]\n\tmul x6, x4, %3\n\tumulh x7, x4, %3\n\tadds x5, x5, x6\n\tadc x7, x7, xzr\n\t"
                        "adds x5, x5, %0\n\tadc %0, x7, xzr\n\tstr x5, [%2], #8"
                        : "+r"(c), "+r"(s), "+r"(d) : "r"(b) : "x4", "x5", "x6", "x7", "cc", "memory");
            return c;
        }

        int check(void) {
            u64 d[5] = { ~0ull, 5, ~0ull, 0, 7 }, s[5] = { ~0ull, ~0ull, 0, 0x123456789abcdefull, ~0ull }, c[5];
            for (int n = 0; n <= 5; n++)
                for (u64 b = 0; b < 3; b++) {
                    unsigned __int128 t = 0;
                    u64 e[5];
                    for (int i = 0; i < 5; i++) c[i] = d[i];
                    for (int i = 0; i < n; i++) { t += (unsigned __int128)s[i] * (b - 1) + d[i]; e[i] = (u64)t; t >>= 64; }
                    CHECK(multiply(c, s, n, b - 1) == (u64)t);
                    for (int i = 0; i < 5; i++) CHECK(c[i] == (i < n ? e[i] : d[i]));
                }
            return 0;
        }
        """;

    /// <summary>The names of the methods that a program's functions are.</summary>
    private static string[] Functions(CompiledProgram program) =>
        [.. program.Assembly.GetTypes().SelectMany(static type => type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)).Select(static method => method.Name)];

    [Theory]
    [MemberData(nameof(Models))]
    public void AShortPieceIsAPartOfTheFunctionThatItIsIn(AddressModel model)
    {
        Check(Product, model);
        using var program = Build([ReadC(Product)], model);
        Assert.Contains("multiply", Functions(program));
        Assert.DoesNotContain(Functions(program), static name => name.Contains(".asm", StringComparison.Ordinal));

        // Its results are in no memory of the function's
        Assert.DoesNotContain(
            program.Assembly.GetTypes().SelectMany(static type => type.GetMethods()).Where(static method => method.Name == "multiply").SelectMany(static method => method.GetMethodBody()!.LocalVariables),
            static local => local.LocalType.IsValueType && !local.LocalType.IsPrimitive);
    }

    /// <summary>A function would return these two in registers as one number, which nothing has to put together and take apart here.</summary>
    [Theory]
    [MemberData(nameof(Models))]
    public void SoIsAPieceThatGivesTwoNumbers(AddressModel model)
    {
        const string Source =
            """
            __attribute__((noinline)) static u64 folded(u64 a, u64 b, u64 n) {
                for (u64 i = 0; i < n; i++) {
                    u64 low, high;
                    __asm__("mul %0, %2, %3\n\tumulh %1, %2, %3" : "=&r"(low), "=&r"(high) : "r"(a), "r"(b));
                    a = low ^ high;
                }
                return a;
            }
            static u64 expected(u64 a, u64 b, u64 n) {
                for (u64 i = 0; i < n; i++) { unsigned __int128 p = (unsigned __int128)a * b; a = (u64)p ^ (u64)(p >> 64); }
                return a;
            }
            int check(void) {
                for (u64 n = 0; n < 70; n++)
                    CHECK(folded(0x123456789abcdef1, 0xfedcba9876543217, n) == expected(0x123456789abcdef1, 0xfedcba9876543217, n));
                return 0;
            }
            """;
        Check(Source, model);
        using var program = Build([ReadC(Source)], model);
        Assert.DoesNotContain(Functions(program), static name => name.Contains(".asm", StringComparison.Ordinal));
        Assert.DoesNotContain(
            program.Assembly.GetTypes().SelectMany(static type => type.GetMethods()).Where(static method => method.Name == "folded").SelectMany(static method => method.GetMethodBody()!.LocalVariables),
            static local => local.LocalType.IsValueType && !local.LocalType.IsPrimitive);
    }

    [Theory]
    [MemberData(nameof(Models))]
    public void SoIsAPieceThatGivesVectors(AddressModel model)
    {
        const string Source =
            """
            typedef u64 v2 __attribute__((vector_size(16)));
            __attribute__((noinline)) static u64 mixed(v2 a, v2 b, u64 n) {
                u64 rounds = 0;
                for (u64 i = 0; i < n; i++)
                    __asm__("add v5.2d, %0.2d, %1.2d\n\teor %1.16b, %0.16b, v5.16b\n\tmov %0.16b, v5.16b\n\tadd %2, %2, #1" : "+w"(a), "+w"(b), "+r"(rounds) : : "v5");
                return a[0] ^ b[1] ^ rounds;
            }
            static u64 expected(u64 a0, u64 a1, u64 b0, u64 b1, u64 n) {
                for (u64 i = 0; i < n; i++) { u64 s0 = a0 + b0, s1 = a1 + b1; b0 = a0 ^ s0; b1 = a1 ^ s1; a0 = s0; a1 = s1; }
                return a0 ^ b1 ^ n;
            }
            int check(void) {
                for (u64 n = 0; n < 70; n++) {
                    v2 a = {3, 5}, b = {0x8000000000000001, 11};
                    CHECK(mixed(a, b, n) == expected(3, 5, 0x8000000000000001, 11, n));
                }
                return 0;
            }
            """;
        Check(Source, model);
        using var program = Build([ReadC(Source)], model);
        Assert.DoesNotContain(Functions(program), static name => name.Contains(".asm", StringComparison.Ordinal));
    }

    private const string Bits =
        """
        typedef struct { u32 low, range; const unsigned char *at; } Reader;

        // A bit of a reader, as a decoder of arithmetic codes has it: the piece jumps over what one case needs, changes a state in
        // memory, and gives five values
        #define BIT(low, range, at, state) ({ u32 bit_, state_; \
            __asm__("ldrb %w4, [%5]\n\tcmp %w0, %w1\n\tb.lo 1f\n\tsub %w0, %w0, %w1\n\tadd %w4, %w4, #1\n\tmov %w3, #1\n\tb 2f\n" \
                    "1:\tmov %w3, #0\n\tsub %w4, %w4, #1\n" \
                    "2:\tstrb %w4, [%5]\n\ttbnz %w0, #0, 3f\n\tldrb %w4, [%2], #1\n\tadd %w0, %w4, %w0, lsl #1\n3:\tadd %w1, %w1, #3" \
                    : "+&r"(low), "+&r"(range), "+&r"(at), "=&r"(bit_), "=&r"(state_) : "r"(state) : "cc", "memory"); bit_; })

        static u32 bit(Reader *r, unsigned char *state) {
            u32 bit;
            if (r->low >= r->range) { r->low -= r->range; ++*state; bit = 1; } else { --*state; bit = 0; }
            if (!(r->low & 1)) r->low = *r->at++ + (r->low << 1);
            r->range += 3;
            return bit;
        }

        // The reader is in registers over the turns of a loop; the second piece of a turn is behind a jump of C
        __attribute__((noinline)) u64 bits(Reader *r, unsigned char *states, int n) {
            u32 low = r->low, range = r->range;
            const unsigned char *at = r->at;
            u64 all = 0;
            for (int i = 0; i < n; i++) {
                u32 first = BIT(low, range, at, states + (i & 3));
                all = all * 3 + first;
                if (first) all += 2 * BIT(low, range, at, states + 4);
            }
            r->low = low; r->range = range; r->at = at;
            return all;
        }

        // Two pieces in one block: the second takes what the first gave
        __attribute__((noinline)) u32 two(Reader *r, unsigned char *states) {
            u32 low = r->low, range = r->range;
            const unsigned char *at = r->at;
            u32 a = BIT(low, range, at, states), b = BIT(low, range, at, states + 1);
            r->low = low; r->range = range; r->at = at;
            return a * 2 + b;
        }

        int check(void) {
            unsigned char bytes[64];
            for (int i = 0; i < 64; i++) bytes[i] = (unsigned char)(i * 37 + 11);
            for (u32 seed = 0; seed < 40; seed++) {
                unsigned char states[5] = { 9, 200, 31, 77, 128 }, expected[5] = { 9, 200, 31, 77, 128 };
                Reader r = { seed * 2654435761u >> 20, 100 + seed * 7, bytes }, e = r;
                u64 all = 0;
                for (int i = 0; i < 30; i++) {
                    u32 first = bit(&e, expected + (i & 3));
                    all = all * 3 + first;
                    if (first) all += 2 * bit(&e, expected + 4);
                }
                CHECK(bits(&r, states, 30) == all);
                u32 a = bit(&e, expected), b = bit(&e, expected + 1);
                CHECK(two(&r, states) == a * 2 + b);
                CHECK(r.low == e.low && r.range == e.range && r.at == e.at);
                for (int i = 0; i < 5; i++) CHECK(states[i] == expected[i]);
            }
            return 0;
        }
        """;

    /// <summary>Its blocks are blocks of the function then, and the rest of the call's block is one behind them.</summary>
    [Theory]
    [MemberData(nameof(Models))]
    public void SoIsAPieceThatJumpsForwards(AddressModel model)
    {
        Check(Bits, model);
        using var program = Build([ReadC(Bits)], model);
        Assert.Contains("bits", Functions(program));
        Assert.DoesNotContain(Functions(program), static name => name.Contains(".asm", StringComparison.Ordinal));
        Assert.DoesNotContain(
            program.Assembly.GetTypes().SelectMany(static type => type.GetMethods()).Where(static method => method.Name is "bits" or "two").SelectMany(static method => method.GetMethodBody()!.LocalVariables),
            static local => local.LocalType.IsValueType && !local.LocalType.IsPrimitive);
    }

    [Fact]
    public void APieceThatFollowsManyPointersIsAFunctionSinceALoopMayWaitByIt()
    {
        const string Source =
            """
            static u64 followed(u64 p) { __asm__ volatile("ldr %0, [%0]\n\tldr %0, [%0]\n\tldr %0, [%0]\n\tldr %0, [%0]\n\tldr %0, [%0]" : "+r"(p) : : "memory"); return p; }
            static u64 followed_if(u64 p) { __asm__ volatile("cbz %0, 1f\n\tldr %0, [%0]\n\tldr %0, [%0]\n\tldr %0, [%0]\n\tldr %0, [%0]\n\tldr %0, [%0]\n1:" : "+r"(p) : : "memory"); return p; }
            static u64 flag(u64* p) { u64 v; __asm__ volatile("ldr %0, [%1]" : "=r"(v) : "r"(p) : "memory"); return v; }
            int check(void) {
                u64 last = 42, d = (u64)&last, c = (u64)&d, b = (u64)&c, a = (u64)&b;
                CHECK(followed((u64)&a) == 42);
                CHECK(followed_if((u64)&a) == 42);
                CHECK(followed_if(0) == 0);
                CHECK(flag(&last) == 42);
                return 0;
            }
            """;
        Check(Source);
        using var program = Build([ReadC(Source)]);
        Assert.Equal(2, Functions(program).Count(static name => name.Contains(".asm", StringComparison.Ordinal)));
    }

    [Fact]
    public void ALongPieceAndOneWithLoopsAreFunctions()
    {
        string source = $$"""
            u64 turns(u64 n) { u64 r = 0; __asm__("1: add %0, %0, %1\n\tsubs %1, %1, #1\n\tb.ne 1b" : "+r"(r), "+r"(n) : : "cc"); return r; }
            u64 many(u64 v) { __asm__("{{string.Concat(Enumerable.Repeat("add %0, %0, %0, lsl #1\\n\\t", 201))}}" : "+r"(v)); return v; }
            u64 many_if(u64 v) { __asm__("tbz %0, #0, 1f\n\t{{string.Concat(Enumerable.Repeat("add %0, %0, %0, lsl #1\\n\\t", 201))}}\n1:" : "+r"(v)); return v; }
            void stay(void) { __asm__("1: b 1b"); }
            int check(void) {
                CHECK(turns(5) == 15);
                u64 e = 7;
                for (int i = 0; i < 201; i++) e *= 3;
                CHECK(many(7) == e);
                CHECK(many_if(7) == e);
                CHECK(many_if(8) == 8);
                return 0;
            }
            """;
        Check(source);
        using var program = Build([ReadC(source)]);
        Assert.Equal(4, Functions(program).Count(static name => name.Contains(".asm", StringComparison.Ordinal)));
    }

    [Fact]
    public void AFunctionDoesNotGrowWithoutEndByPieces()
    {
        // Three hundred calls of a piece with twenty instructions: some of them stay calls
        string source = $$"""
            #define MIX(v) __asm__("{{string.Concat(Enumerable.Repeat("eor %0, %0, %0, lsr #7\\n\\tadd %0, %0, #3\\n\\t", 10))}}" : "+r"(v))
            u64 many(u64 v) { {{string.Concat(Enumerable.Repeat("MIX(v); ", 300))}} return v; }
            int check(void) {
                u64 e = 9;
                for (int i = 0; i < 3000; i++) { e ^= e >> 7; e += 3; }
                CHECK(many(9) == e);
                return 0;
            }
            """;
        Check(source);
        using var program = Build([ReadC(source)]);
        Assert.Single(Functions(program), static name => name.Contains(".asm", StringComparison.Ordinal));
    }

    [Fact]
    public void NorByPiecesThatJump()
    {
        // Three hundred calls of a piece with twenty instructions and a jump: the first are in place, the others calls between their blocks
        string source = $$"""
            #define MIX(v) __asm__("tbz %0, #1, 1f\n\t{{string.Concat(Enumerable.Repeat("eor %0, %0, %0, lsr #7\\n\\tadd %0, %0, #3\\n\\t", 10))}}\n1:\tadd %0, %0, #1" : "+r"(v))
            u64 many(u64 v) { {{string.Concat(Enumerable.Repeat("MIX(v); ", 300))}} return v; }
            int check(void) {
                for (u64 from = 9; from < 13; from++) {
                    u64 e = from;
                    for (int i = 0; i < 300; i++) {
                        if (e & 2) for (int j = 0; j < 10; j++) { e ^= e >> 7; e += 3; }
                        e++;
                    }
                    CHECK(many(from) == e);
                }
                return 0;
            }
            """;
        Check(source);
        using var program = Build([ReadC(source)]);
        Assert.Single(Functions(program), static name => name.Contains(".asm", StringComparison.Ordinal));
    }

    // ---- Operands ----

    [Theory]
    [MemberData(nameof(Models))]
    public void OperandsAreInTheRegistersThatTheConstraintsSay(AddressModel model) => Check(
        """
        static u64 high(u64 a, u64 b) { u64 r; __asm__("umulh %0, %1, %2" : "=r"(r) : "r"(a), "r"(b)); return r; }
        static u32 reversed(u32 v) { __asm__("rbit %w0, %w0" : "+r"(v)); return v; }

        // Several results, with one that is written before all is read
        static u64 sum(u64 a, u64 b, u64 *carry) {
            u64 r, c;
            __asm__("adds %0, %2, %3\n\tadc %1, xzr, xzr" : "=&r"(r), "=r"(c) : "r"(a), "r"(b) : "cc");
            *carry = c;
            return r;
        }

        // Memory, as an address that is an operand and one that the compiler chooses
        static void add_to(u32 *p, u32 v) { u32 t; __asm__("ldr %w0, %1\n\tadd %w0, %w0, %w2\n\tstr %w0, %1" : "=&r"(t), "+Q"(*p) : "r"(v)); }
        static u64 load(const u64 *p) { u64 r; __asm__("ldr %0, [%1, #8]" : "=r"(r) : "r"(p) : "memory"); return r; }

        // Registers by their names, and others that it destroys
        static u64 named(u64 a, u64 b) {
            register u64 x0 __asm__("x0") = a;
            register u64 x7 __asm__("x7") = b;
            __asm__("sub x9, x0, x7\n\tlsl x0, x9, #1" : "+r"(x0) : "r"(x7) : "x9");
            return x0;
        }

        static int is_less(int a, int b) { int less; __asm__("cmp %w1, %w2" : "=@cclt"(less) : "r"(a), "r"(b)); return less; }

        int check(void) {
            CHECK(high(~0ull, 16) == 15);
            CHECK(reversed(1) == 0x80000000);
            u64 carry;
            CHECK(sum(~0ull, 2, &carry) == 1 && carry == 1);
            CHECK(sum(3, 2, &carry) == 5 && carry == 0);
            u32 word = 40;
            add_to(&word, 2);
            CHECK(word == 42);
            u64 numbers[] = { 5, 6 };
            CHECK(load(numbers) == 6);
            CHECK(named(10, 3) == 14);
            CHECK(is_less(-1, 1) && !is_less(1, -1));
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models))]
    public void OperandsOfFloatingPointAreInTheRegistersForVectors(AddressModel model) => Check(
        """
        typedef float f32x4 __attribute__((vector_size(16)));

        static double root(double v) { double r; __asm__("fsqrt %d0, %d1" : "=w"(r) : "w"(v)); return r; }
        static float sum(float a, float b, float c) { float r; __asm__("fmadd %s0, %s1, %s2, %s3" : "=w"(r) : "w"(a), "w"(b), "w"(c)); return r; }
        static long nearest(double v) { long r; __asm__("fcvtns %0, %d1" : "=r"(r) : "w"(v)); return r; }
        static double of(int v) { double r; __asm__("scvtf %d0, %w1" : "=w"(r) : "r"(v)); return r; }
        static float half(float v) { float r; __asm__("fcvt %h0, %s1\n\tfcvt %s0, %h0" : "=w"(r) : "w"(v)); return r; }

        // Vectors, of which one element is a factor for all, and a register that is destroyed
        static f32x4 scaled(f32x4 a, f32x4 b, f32x4 by) {
            __asm__("mov v16.16b, %1.16b\n\tfmla %0.4s, v16.4s, %2.s[1]" : "+w"(a) : "w"(b), "w"(by) : "v16");
            return a;
        }

        static int is_less(double a, double b) { int less; __asm__("fcmp %d1, %d2" : "=@ccmi"(less) : "w"(a), "w"(b)); return less; }
        static double greatest(const double *p, long n) {
            double r;
            __asm__("ldr %d0, [%1], #8\n1:\tsubs %2, %2, #1\n\tb.eq 2f\n\tldr d5, [%1], #8\n\tfcmp d5, %d0\n\tfcsel %d0, d5, %d0, gt\n\tb 1b\n2:"
                : "=&w"(r), "+r"(p), "+r"(n) : : "d5", "cc", "memory");
            return r;
        }

        // More results than there are registers for them, and others in between
        static u64 many(const unsigned char *p, double *more) {
            u64 a, b, c, d, e, f, g, h;
            u32 i;
            double x, y;
            __asm__("ldrb %w0, [%8], #1\n\tldrb %w1, [%8], #1\n\tldrb %w2, [%8], #1\n\tldrb %w3, [%8], #1\n\tldrb %w4, [%8], #1\n\t"
                    "ldrb %w5, [%8], #1\n\tldrb %w6, [%8], #1\n\tldrb %w7, [%8], #1\n\tldrb %w9, [%8], #1\n\tfmov %d10, #0.5\n\tscvtf %d11, %w9"
                : "=&r"(a), "=&r"(b), "=&r"(c), "=&r"(d), "=&r"(e), "=&r"(f), "=&r"(g), "=&r"(h), "+&r"(p), "=&r"(i), "=&w"(x), "=w"(y) : : "x8", "memory");
            *more = x + y;
            return a + 2 * b + 3 * c + 4 * d + 5 * e + 6 * f + 7 * g + 8 * h + 9 * i + 100000 * *p;
        }

        static double many_of_floating_point(double v, long *whole) {
            double a, b, c, d, e, f, g, h, i, j;
            float k;
            __asm__("fmov %d0, #1.0\n\tfadd %d1, %d0, %d12\n\tfadd %d2, %d1, %d12\n\tfadd %d3, %d2, %d12\n\tfadd %d4, %d3, %d12\n\tfadd %d5, %d4, %d12\n\t"
                    "fadd %d6, %d5, %d12\n\tfadd %d7, %d6, %d12\n\tfadd %d8, %d7, %d12\n\tfadd %d9, %d8, %d12\n\tfcvt %s10, %d9\n\tfcvtzs %11, %d9"
                : "=&w"(a), "=&w"(b), "=&w"(c), "=&w"(d), "=&w"(e), "=&w"(f), "=&w"(g), "=&w"(h), "=&w"(i), "=&w"(j), "=&w"(k), "=r"(*whole) : "w"(v));
            return a + 2 * b + 3 * c + 4 * d + 5 * e + 6 * f + 7 * g + 8 * h + 9 * i + 10 * j + 1000 * k;
        }

        int check(void)
        {
            long whole;
            CHECK(many_of_floating_point(0.5, &whole) == 5720 && whole == 5);
            double more;
            CHECK(many((const unsigned char[]){ 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }, &more) == 1000285 && more == 9.5);
            CHECK(root(2.25) == 1.5);
            CHECK(sum(3, 4, 0.5f) == 12.5f);
            CHECK(nearest(2.5) == 2 && nearest(-3.5) == -4 && nearest(1e300) == 0x7fffffffffffffff);
            CHECK(of(-7) == -7.0);
            CHECK(half(1.0f / 3) == 0.333251953125f);
            f32x4 r = scaled((f32x4){ 1, 2, 3, 4 }, (f32x4){ 1, 10, 100, 1000 }, (f32x4){ 9, 2, 9, 9 });
            CHECK(r[0] == 3 && r[1] == 22 && r[2] == 203 && r[3] == 2004);
            CHECK(is_less(-1, 1) && !is_less(1, 1) && !is_less(__builtin_nan(""), 1));
            double numbers[] = { -5, 3.5, 9.25, -100 };
            CHECK(greatest(numbers, 4) == 9.25 && greatest(numbers, 1) == -5);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models))]
    public void AssemblyMaySaveRegistersAndCall(AddressModel model) => Check(
        """
        // (what it destroys and C keeps is saved around it)
        static u64 saved(u64 v) { u64 r; __asm__("mov x19, %1\n\tmov x20, #7\n\tmadd %0, x19, x20, x19" : "=r"(r) : "r"(v) : "x19", "x20"); return r; }
        static u64 on_stack(u64 a, u64 b) { __asm__("stp %0, %1, [sp, #-16]!\n\tldp %1, %0, [sp], #16" : "+r"(a), "+r"(b)); return a * 1000 + b; }

        #define DESTROYED "x1", "x2", "x3", "x4", "x5", "x6", "x7", "x8", "x9", "x10", "x11", "x12", "x13", "x14", "x15", "x16", "x17", "x30", "cc", "memory"
        long doubled(long x) { return x * 2; }
        static long by_name(long x) { register long r __asm__("x0") = x; __asm__ volatile("bl doubled" : "+r"(r) : : DESTROYED); return r; }
        static long plus_one(long x) { return x + 1; }
        static long by_address(long (*f)(long), long x) {
            register long r __asm__("x0") = x;
            register long (*to)(long) __asm__("x9") = f;
            __asm__ volatile("blr %1" : "+r"(r), "+r"(to) : : "x1", "x2", "x3", "x4", "x5", "x6", "x7", "x8", "x10", "x11", "x12", "x13", "x14", "x15", "x16", "x17", "x30", "cc", "memory");
            return r;
        }

        int check(void)
        {
            CHECK(saved(5) == 40);
            CHECK(on_stack(1, 2) == 2001);
            CHECK(by_name(21) == 42);
            CHECK(by_address(doubled, 4) == 8 && by_address(plus_one, 4) == 5);
            return 0;
        }
        """,
        model);

    [Theory]
    [MemberData(nameof(Models))]
    public void AnOperandThatHasToBeKnownStaysInTheAssembly(AddressModel model) => Check(
        """
        // The constant comes first: what follows it is the first argument of what is called
        #define ADD(value, x) ({ u64 r; __asm__("add %0, %2, %1" : "=r"(r) : "n"(value), "r"(x)); r; })
        #define NEXT(x) ({ u64 r; __asm__("add %0, %1, %2" : "=r"(r) : "r"(x), "I"(4095)); r; })
        #define ADDRESS(place) ({ u64 r; __asm__("adrp %0, %1\n\tadd %0, %0, :lo12:%1" : "=r"(r) : "S"(place)); r; })
        #define EITHER(value) ({ u64 r; __asm__("mov %0, %1" : "=r"(r) : "rI"((u64)(value))); r; })

        static u64 table[] = { 11, 12, 13 };
        extern u64 shared[];
        u64 shared[] = { 21, 22 };
        extern u64 absent[] __attribute__((weak));
        #define AT(place) ({ u64 r; __asm__("adrp %0, %1\n\tldr %0, [%0, :lo12:%1]" : "=r"(r) : "S"(place) : "memory"); r; })

        u64 variable = 9;
        int check(void) {
            u64 x = variable;
            CHECK(ADD(7, x) == 16);
            CHECK(ADD(42, x) == 51);
            CHECK(ADD(7, 100ull) == 107);
            CHECK(NEXT(x) == 9 + 4095);
            CHECK(EITHER(5) == 5);
            CHECK(EITHER(x) == 9);
            CHECK(AT(&table[0]) == 11 && AT(&table[2]) == 13);
            CHECK(AT(&shared[1]) == 22);
            table[2] = 30;
            CHECK(AT(&table[2]) == 30);
            CHECK(ADDRESS(table) == (u64)table);
            CHECK(ADDRESS(absent) == 0);
            return 0;
        }
        """,
        model);

    [Fact]
    public void NamesOfAFileAreItsOwnInItsAssemblyToo()
    {
        // Two files of one text, but for what their variables have
        static Module File(int n) => ReadC(
            $$"""
            static u32 counter[] = { {{n}}, {{n}} + 1 };
            u32 *volatile kept_{{n}} = counter;
            __attribute__((noinline)) static u32 next(void) {
                u32 r;
                __asm__("adrp %0, %1\n\tadd %0, %0, :lo12:%1\n\tldr %w0, [%0, #4]" : "=r"(r) : "S"(counter));
                return r;
            }
            __attribute__((naked, noinline)) static u32 own(void) { __asm__("mov w0, %0\n\tret" : : "i"({{n}} * 100)); }
            u32 read_{{n}}(void) { return own() + next(); }
            """,
            $"file{n}.c");

        using var program = Build([File(1), File(5)]);
        Assert.Equal(102u, (uint)program.Call<int>("read_1"));
        Assert.Equal(506u, (uint)program.Call<int>("read_5"));
    }

    [Fact]
    public void WhatTheCompilerKnowsStaysInTheIR()
    {
        var module = ReadC(
            """
            u64 hidden(u64 v) { __asm__("" : "+r"(v)); __asm__ volatile("yield"); __asm__ volatile("dmb ish" : : : "memory"); return v; }
            """);
        Assert.Null(module.AssemblyPart);
    }

    /// <summary>The functions that assembly in C became. (All machine code also has the name that tells of a fault.)</summary>
    private static IEnumerable<Function> PiecesOf(Module module) => module.AssemblyPart!.Functions.Where(static function => !function.IsDeclaration);

    [Fact]
    public void PiecesThatAreTheSameAreOneFunction()
    {
        var module = ReadC(
            """
            #define HIGH(a, b) ({ u64 r; __asm__("umulh %0, %1, %2" : "=r"(r) : "r"(a), "r"(b)); r; })
            u64 one(u64 a, u64 b) { return HIGH(a, b); }
            u64 other(u64 a, u64 b) { return HIGH(b, a) + HIGH(a, 3ull); }
            """);
        var function = Assert.Single(PiecesOf(module));
        Assert.StartsWith("one.asm0.", function.Name);
        Assert.Equal(3, module.Functions.SelectMany(static f => f.Blocks).SelectMany(static b => b.Instructions).Count(i => i is CallInst { Callee: Function callee } && callee.Name == function.Name));
    }

    [Theory]
    [InlineData("", ".pushsection .data.sites, \\\"aw\\\"", ".popsection")]
    [InlineData("", ".data", ".text")]
    [InlineData("__asm__(\".macro in_data\\n .data\\n .endm\");", "in_data", ".previous")]
    public void AVariableInAPieceIsOneForEachPlace(string head, string before, string after)
    {
        using var program = Build([ReadC(
            $$"""
            {{head}}
            #define SITE ({ int *p; __asm__ volatile("{{before}}\n .p2align 2\n1: .word 0\n {{after}}\n adrp %0, 1b\n add %0, %0, :lo12:1b" : "=r"(p)); ++*p; })
            __attribute__((noinline)) int one(void) { return SITE; }
            __attribute__((noinline)) int other(void) { return SITE; }
            int check(void) {
                CHECK(one() == 1 && one() == 2 && other() == 1 && one() == 3 && other() == 2);
                return 0;
            }
            """)]);
        Assert.Equal(0, program.Call<int>("check"));
    }

    [Fact]
    public void PiecesOfOneTextAreOthersForOtherTypesInMemory()
    {
        // (the result goes to memory from its register, as wide as the type is)
        const string ir =
            """
            target triple = "aarch64-unknown-linux-musl"
            define i64 @check() {
              %a = alloca i64
              %b = alloca i64
              store i64 0, ptr %a
              store i64 0, ptr %b
              call void asm "mov ${0:x}, #-1", "=*r"(ptr elementtype(i32) %a)
              call void asm "mov ${0:x}, #-1", "=*r"(ptr elementtype(i64) %b)
              %narrow = load i64, ptr %a
              %wide = load i64, ptr %b
              %result = sub i64 %wide, %narrow
              ret i64 %result
            }
            """;
        using var program = Build([Read(Encoding.UTF8.GetBytes(ir), "test.ll")]);
        Assert.Equal(-1L - uint.MaxValue, program.Call<long>("check"));
    }

    [Fact]
    public void AProgramThatMakesAllKnownKeepsItsAssemblyForItself()
    {
        using var program = Build([ReadC("u64 high(u64 a, u64 b) { u64 r; __asm__(\"umulh %0, %1, %2\" : \"=r\"(r) : \"r\"(a), \"r\"(b)); return r; }")]);
        Assert.Equal(["high"], program.Type("Exports").GetMethods().Where(static m => m.IsStatic).Select(static m => m.Name));
    }

    // ---- Jumps ----

    private const string Labels =
        """
        static int sign(long v) {
            __asm__ goto("cbz %0, %l1\n\ttbnz %0, #63, %l2" : : "r"(v) : : zero, minus);
            return 1;
        zero:
            return 0;
        minus:
            return -1;
        }

        // Results, which are there wherever it goes on, and a value that depends on the way
        static u64 decrement(u64 v, u64 *left) {
            u64 r;
            int borrowed = 0;
            __asm__ goto("subs %0, %1, #1\n\tb.lo %l2" : "=&r"(r) : "r"(v) : "cc" : below);
            goto done;
        below:
            borrowed = 5;
        done:
            *left = r;
            return borrowed;
        }

        int check(void) {
            CHECK(sign(5) == 1);
            CHECK(sign(0) == 0);
            CHECK(sign(-5) == -1);
            u64 left;
            CHECK(decrement(3, &left) == 0 && left == 2);
            CHECK(decrement(0, &left) == 5 && left == ~0ull);
            return 0;
        }
        """;

    [Theory]
    [MemberData(nameof(Models))]
    public void AssemblyCanGoOnAtALabel(AddressModel model) => Check(Labels, model);

    /// <summary>It has an end for each label, and is not put in the place of its call as a piece that jumps to its one end is.</summary>
    [Fact]
    public void AssemblyThatGoesOnAtALabelIsAFunction()
    {
        using var program = Build([ReadC(Labels)]);
        Assert.Equal(2, Functions(program).Count(static name => name.Contains(".asm", StringComparison.Ordinal)));
    }

    // ---- Memory that others change ----

    /// <summary>Loops that wait for another thread, which only the word "memory" tells the compiler: the load is no volatile one.</summary>
    [Theory]
    [InlineData("""__asm__ volatile("nop" : : : "memory");""")]
    [InlineData("""__asm__ volatile("add %w0, %w0, #1" : "+r"(rounds) : : "cc", "memory");""")]
    [InlineData("""__asm__ volatile("prfm pldl1keep, [%0]" : : "r"(flag) : "memory");""")]
    [InlineData("""u32 low, high; __asm__ volatile("add %w0, %w2, #1\n\tlsr %w1, %w2, #1" : "=&r"(low), "=r"(high) : "r"(rounds) : "memory"); rounds = low + high;""")]
    [InlineData("""__asm__ goto("cbz %w0, %l1" : : "r"(rounds) : "memory" : next); rounds = 0; next:;""")]
    public void ALoopThatWaitsSeesWhatAnotherThreadWrites(string wait)
    {
        foreach (string optimization in (string[])["-O2", "-O0"])
        {
            using var program = Build([ReadC($"int wait(int *flag) {{ u32 rounds = 0; while (!*flag) {{ {wait} }} return *flag; }}", optimization: optimization)], AddressModel.Host);
            Assert.Contains("ReadBarrier", MethodCode.CallsOf(program, "wait"));
            var call = program.Type("Exports").GetMethod("wait")!;
            nint flag = Marshal.AllocHGlobal(4);
            Marshal.WriteInt32(flag, 0);
            int result = 0;
            unsafe
            {
                var thread = new Thread(() => result = (int)call.Invoke(null, [System.Reflection.Pointer.Box((void*)flag, call.GetParameters()[0].ParameterType)])!) { IsBackground = true };
                thread.Start();
                Thread.Sleep(200);
                Marshal.WriteInt32(flag, 5);
                Assert.True(thread.Join(TimeSpan.FromSeconds(20)), $"{wait} with {optimization} does not end");
            }

            Assert.Equal(5, result);
            Marshal.FreeHGlobal(flag);
        }
    }

    [Theory]
    [InlineData("""__asm__ volatile("add %w0, %w0, #1" : "+r"(v) : : "cc");""", AddressModel.Host)]
    [InlineData("""__asm__ volatile("add %w0, %w0, #1" : "+r"(v) : : "cc", "memory");""", AddressModel.Isolated)]
    public void AssemblyThatSaysNothingOfMemoryOrThatOneThreadRunsIsNoBarrier(string assembly, AddressModel model)
    {
        using var program = Build([ReadC($"int more(int v) {{ {assembly} return v; }}")], model);
        Assert.DoesNotContain("ReadBarrier", MethodCode.CallsOf(program, "more"));
        Assert.Equal(6, program.Call<int>("more", 5));
    }

    // ---- Functions ----

    [Theory]
    [MemberData(nameof(Models))]
    public void AFunctionCanBeAssemblyFromItsStartToItsReturn(AddressModel model) => Check(
        """
        __attribute__((naked)) u64 twice(u64 v) { __asm__("add x0, x0, x0\n\tret"); }
        __attribute__((naked, noinline)) static u64 own(u64 v) { __asm__("add x0, x0, %0" : : "i"(8)); __asm__("ret"); }
        u64 (*volatile pointer)(u64) = own;

        // Assembly may name one that comes later, or came before
        u64 later(u64);
        static void *of_later(void) { void *at; __asm__("adrp %0, %1\n\tadd %0, %0, :lo12:%1" : "=r"(at) : "S"(later)); return at; }
        __attribute__((naked)) u64 later(u64 v) { __asm__("add x0, x0, #3\n\tret"); }
        static void *of_twice(void) { void *at; __asm__("adrp %0, %1\n\tadd %0, %0, :lo12:%1" : "=r"(at) : "S"(twice)); return at; }

        int check(void) {
            CHECK(twice(21) == 42);
            CHECK(own(1) == 9);
            CHECK(pointer(2) == 10);
            CHECK(of_later() == (void *)later && later(4) == 7);
            CHECK(of_twice() == (void *)twice);
            return 0;
        }
        """,
        model);

    // ---- Assembly between functions ----

    [Theory]
    [MemberData(nameof(Models))]
    public void AssemblyBetweenFunctionsDefinesWhatTheFileAndOthersUse(AddressModel model)
    {
        const string source =
            """
            __asm__(
                ".text\n"
                ".globl everybodys\n"
                ".type everybodys, %function\n"
                "everybodys:\n\tadrp x1, own_data\n\tldr w1, [x1, :lo12:own_data]\n\tadd w0, w0, w1\n\tret\n"
                "own_function:\n\tldr x1, =0x123456789a\n\teor x0, x0, x1\n\tret\n"
                ".ltorg\n"
                ".data\n.balign 8\n"
                "own_data:\n\t.word 100\n"
                "to_c:\n\t.quad of_c\n"
                ".previous\n");
            int everybodys(int);
            u64 own_function(u64);
            extern int own_data;
            extern int *to_c;
            __attribute__((used)) static int of_c = 77;
            int check(void) {
                CHECK(everybodys(1) == 101);
                own_data = 50;
                CHECK(everybodys(1) == 51);
                CHECK(own_function(0x1000000000) == 0x023456789aull);
                CHECK(to_c == &of_c && *to_c == 77);
                return 0;
            }
            """;
        Check(source, model);

        using var program = Build([ReadC(source), ReadC("int everybodys(int); int own_data = 3; int other(void) { return everybodys(own_data); }", "other.c")], model);
        Assert.Equal(103, program.Call<int>("other"));
        Assert.Equal(0, program.Call<int>("check"));
    }

    [Theory]
    [InlineData("int which(void) { return 2; }")]
    [InlineData("""__asm__(".globl which\nwhich: mov w0, #2\nret"); int unused;""")]
    public void AMemberOfAnArchiveIsTakenForItsAssemblyAsForItsC(string strong)
    {
        // As lld does it: the first that is taken with a definition has the name, and a weak one is one
        const string program = "int which(void), other(void); int check(void) { return which() * 10 + other(); }";
        const string weak = "__attribute__((weak)) int which(void) { return 1; } int other(void) { return 4; }";
        const string weakAssembly = """__asm__(".weak which\nwhich: mov w0, #1\nret"); int other(void) { return 4; }""";
        foreach (string first in (string[])[weak, weakAssembly])
        {
            Assert.Equal(14, Run(AddressModel.Host, program, [first, strong]));
            Assert.Equal(24, Run(AddressModel.Host, program, [strong, first]));
            Assert.Equal(14, Run(AddressModel.Host, program + weak, [strong]));

            // But one that is for the program's address model goes before what a member for any defines weakly
            const string Mark = """__asm__(".ident \"rilica.address-model=host\"");""";
            const string later = "int other(void), last(void); int check(void) { return other() + last() * 10; }";
            const string asks = "int which(void); int last(void) { return which(); }";
            Assert.Equal(24, Run(AddressModel.Host, later, [first, asks, Mark + strong]));
            Assert.Equal(14, Run(AddressModel.Isolated, later, [first, asks, Mark + strong]));
        }

        static int Run(AddressModel model, string program, string[] members)
        {
            using var built = CompiledProgram.Build([ReadC(program)], new CompiledProgram.Options
            {
                Archives = { members.Select(static (member, i) => ReadC(member, $"{i}.c")).ToArray() },
                Link = options =>
                {
                    options.AddressModel = model;
                    options.MachineCode = new MachineCodeBinder();
                },
            });
            return built.Call<int>("check");
        }
    }

    [Fact]
    public void WhatTheLinkerReadsOfItStaysForTheLinker()
    {
        // (of_c is in no object of the assembler's, which could give it no other name)
        const string source =
            """
            int of_c(void) { return 5; }
            __asm__(".weak also\n.set also, of_c\n.ident \"a note\"");
            int also(void);
            int check(void) { CHECK(also() == 5); return 0; }
            """;
        Assert.Null(ReadC(source).AssemblyPart);
        Check(source);
        Check(source + "\n__asm__(\".globl code\\ncode: mov w0, #6\\n ret\"); int code(void); int both(void) { return code() * 10 + also(); }");
    }

    [Fact]
    public void WithoutItsPermissionAssemblyBetweenFunctionsIsPassedOver()
    {
        byte[] file = Clang.CompileToBitcode("__asm__(\".globl code\\ncode: ret\"); int f(void) { return 1; }", Clang.TripleAArch64, []);
        Assert.Null(Read(file, "test.c", hasModuleLevel: false).AssemblyPart);
        Assert.NotNull(Read(file, "test.c").AssemblyPart);
    }

    // ---- What is not compiled ----

    [Fact]
    public void WhatTheAssemblerRefusesIsToldWithItsWords()
    {
        // (clang would refuse it as well: it is IR that nobody assembled)
        const string ir =
            """
            target triple = "aarch64-unknown-linux-musl"
            define i64 @wrong(i64 %x) {
              %r = call i64 asm "frobnicate $0, $1", "=r,r"(i64 %x)
              ret i64 %r
            }
            define i64 @right(i64 %x) {
              %r = call i64 asm "neg $0, $1", "=r,r"(i64 %x)
              ret i64 %r
            }
            """;
        var module = Read(Encoding.UTF8.GetBytes(ir), "test.ll");
        Assert.Single(PiecesOf(module));

        var error = Assert.Throws<CompileException>(() => Build([module]));
        var problem = Assert.Single(error.Problems);
        Assert.Equal("wrong", problem.Function);
        Assert.StartsWith("inline assembly that is not supported: \"frobnicate $0, $1\" (constraints: =r,r): ", problem.Message);
        Assert.Contains("unrecognized instruction mnemonic", problem.Message);
    }

    [Fact]
    public void TheAssemblerKnowsTheInstructionsThatTheFunctionHasAFeatureFor()
    {
        const string ir =
            """
            target triple = "aarch64-unknown-linux-musl"
            define <16 x i8> @without(<16 x i8> %x) {
              %r = call <16 x i8> asm "aesmc $0.16b, $1.16b", "=w,w"(<16 x i8> %x)
              ret <16 x i8> %r
            }
            define <16 x i8> @with(<16 x i8> %x) "target-features"="+aes" {
              %r = call <16 x i8> asm "aesmc $0.16b, $1.16b", "=w,w"(<16 x i8> %x)
              ret <16 x i8> %r
            }
            """;
        var module = Read(Encoding.UTF8.GetBytes(ir), "test.ll");
        Assert.StartsWith("with.asm1.", Assert.Single(PiecesOf(module)).Name);

        var error = Assert.Throws<CompileException>(() => Build([module]));
        Assert.Contains("instruction requires: aes", Assert.Single(error.Problems, static p => p.Function == "without").Message);
    }

    [Fact]
    public void AssemblyBetweenFunctionsThatTheAssemblerRefusesIsAnErrorOfTheProgram()
    {
        const string ir =
            """
            target triple = "aarch64-unknown-linux-musl"
            module asm "frobnicate x0"
            define i64 @right(i64 %x) {
              %r = call i64 asm "neg $0, $1", "=r,r"(i64 %x)
              ret i64 %r
            }
            """;
        var error = Assert.Throws<LinkException>(() => Build([Read(Encoding.UTF8.GetBytes(ir), "test.ll")]));
        Assert.Contains("test.ll", error.Message);
        Assert.Contains("the assembly between the functions: ", error.Message);
        Assert.Contains("unrecognized instruction mnemonic", error.Message);
    }

    [Fact]
    public void WhatIsNotTranslatedIsToldWithTheFunctionThatHasIt()
    {
        var error = Assert.Throws<CompileException>(() => Build([ReadC(
            """
            u64 taken(u64 *p) { u64 v; __asm__("ldxp %0, xzr, [%1]" : "=r"(v) : "r"(p)); return v; }
            u64 switched(u64 v) { __asm__("mov x9, sp\n\tmov sp, %0\n\tmov sp, x9" : "+r"(v) : : "x9"); return v; }
            u64 which(void) { u64 v; __asm__ volatile("isb\n\tmrs %0, currentel" : "=r"(v)); return v; }
            """)]));
        Assert.Contains(error.Problems, static p => p.Function.StartsWith("taken.asm0.") && p.Message.Contains("16 bytes") && p.Note == "ldxp");
        Assert.Contains(error.Problems, static p => p.Function.StartsWith("switched.asm1.") && p.Message == "a switch of machine code to another stack");
        Assert.Contains(
            "machine code that is not translated yet: mrs of the register S3_0_C4_C2_2\n      in which.asm2.", error.Message);
        Assert.Contains("(test.c, the assembly \"isb mrs $0, currentel\")", error.Message);
    }

    [Fact]
    public void ALineOfTheSourceIsKeptAtTheCall()
    {
        var module = Read(
            Clang.CompileToBitcode("unsigned long f(unsigned long v) {\n  __asm__(\"neg %0, %0\" : \"+r\"(v));\n  return v;\n}", Clang.TripleAArch64, ["-g", "-O1"]), "test.c");
        var call = module.Functions.SelectMany(static f => f.Blocks).SelectMany(static b => b.Instructions).OfType<CallInst>().Single(static c => c.Callee is Function { IsIntrinsic: false });
        Assert.Equal(2, call.Line);
    }
}
