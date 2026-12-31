using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A program whose pointers are addresses of the host (<see cref="AddressModel.Host"/>): what it is given is used where
/// it is, and its own data is somewhere that is known only when it is initialized. (That it computes what it does with
/// a memory of its own is checked by the conformance programs, <c>relocations.c</c> above all.)
/// </summary>
public unsafe class HostAddressTests
{
    private static CompiledProgram.Options OptionsOf(string triple = Clang.Triple, StateMode mode = StateMode.Static, Action<CompilerOptions>? compile = null) => new()
    {
        ClangOptions = ["-O1"],
        Triple = triple,
        Link = static options => options.AddressModel = AddressModel.Host,
        Compile = options =>
        {
            options.StateMode = mode;
            compile?.Invoke(options);
        },
    };

    private static CompiledProgram Build(string source, string triple = Clang.Triple, StateMode mode = StateMode.Static) =>
        CompiledProgram.Build(source, OptionsOf(triple, mode));

    private static CompiledProgram BuildIr(string ir) =>
        CompiledProgram.Build([ModuleLoader.Load(Encoding.UTF8.GetBytes(ir), "input.ll")], OptionsOf());

    private static MethodInfo Export(CompiledProgram program, string name) => program.Type("Exports").GetMethod(name)!;

    private delegate long Sum(void* values, long count);
    private delegate void* Find(void* text, int character);
    private delegate void Reverse(void* text, long length);
    private delegate int First(void* flags);

    [Theory]
    [InlineData(Clang.Triple)]
    [InlineData(Clang.TripleAArch64)]
    public void AnExportTakesAndGivesThePointersOfItsCaller(string triple)
    {
        using var program = Build(
            """
            long long sum(const int *values, long long count) { long long s = 0; for (long long i = 0; i < count; i++) s += values[i]; return s; }
            const char *find(const char *text, int c) { for (; *text; text++) if (*text == c) return text; return 0; }
            void reverse(char *text, long long length) { for (long long i = 0, j = length - 1; i < j; i++, j--) { char c = text[i]; text[i] = text[j]; text[j] = c; } }
            """,
            triple);

        // An array of the caller, where it is: nothing is copied
        var sum = Export(program, "sum").CreateDelegate<Sum>();
        int[] values = [3, 5, -7, 1000];
        fixed (int* p = values)
        {
            Assert.Equal(1001, sum(p, values.Length));
            Assert.Equal(-7, sum(p + 2, 1));
        }

        byte[] text = "a text\0"u8.ToArray();
        fixed (byte* p = text)
        {
            var find = Export(program, "find").CreateDelegate<Find>();
            Assert.True(p + 2 == (byte*)find(p, 't'));
            Assert.True(null == find(p, 'z'));
            Export(program, "reverse").CreateDelegate<Reverse>()(p, 6);
        }

        Assert.Equal("txet a\0"u8.ToArray(), text);
    }

    /// <summary>
    /// The compiler for C gives a truth value as <c>i1</c>, of which one bit has a value: of <c>b</c> here it is the lowest of the
    /// byte, whose others are those of the next fields.
    /// </summary>
    [Theory]
    [InlineData(Clang.Triple)]
    [InlineData(Clang.TripleAArch64)]
    public void AnExportGivesATruthValueAsZeroOrOne(string triple)
    {
        using var program = Build(
            """
            struct flags { _Bool b : 1, c : 1; };
            _Bool first(const struct flags *flags) { return flags->b; }
            """,
            triple);
        var first = Export(program, "first").CreateDelegate<First>();
        Assert.Equal([0, 1, 0, 1], Enumerable.Range(0, 4).Select(value => { byte flags = (byte)value; return first(&flags); }));
    }

    [Fact]
    public void OnlyThePointersOfAnExportArePointers()
    {
        const string Source =
            """
            struct slice { const char *start; long long length; };
            struct slice cut(struct slice slice, long long at) { slice.start += at; slice.length -= at; return slice; }
            int count(const char *format, ...) { return format[0]; }
            void *add(void *p, unsigned long long number, double real) { return (char *)p + number + (int)real; }
            """;

        // clang passes the structure to an AArch64 function as two numbers, whatever its members are, and one that is
        // returned is stored where a first argument says
        static Type[] TypesOf(MethodInfo method) => [.. method.GetParameters().Select(static p => p.ParameterType), method.ReturnType];
        using var program = Build(Source, Clang.TripleAArch64);
        Assert.Equal([typeof(void*), typeof(long), typeof(long), typeof(long), typeof(void)], TypesOf(Export(program, "cut")));
        Assert.Equal([typeof(void*), typeof(void*), typeof(int)], TypesOf(Export(program, "count")));
        Assert.Equal([typeof(void*), typeof(long), typeof(double), typeof(void*)], TypesOf(Export(program, "add")));

        // The program's own methods have numbers, and so has an export of a program with a memory of its own
        Assert.Equal([typeof(long), typeof(long), typeof(double), typeof(long)], TypesOf(program.Type("F0").GetMethod("add")!));
        using var isolated = CompiledProgram.Build(Source, new CompiledProgram.Options { ClangOptions = ["-O1"], Triple = Clang.TripleAArch64 });
        Assert.Equal([typeof(long), typeof(long), typeof(double), typeof(long)], TypesOf(Export(isolated, "add")));
    }

    [Fact]
    public void AnAccessIsOfThePointerAsItIs()
    {
        using var program = Build(
            """
            struct triple { long first; long second; long third; };
            long second(struct triple *p) { return p->second; }
            long before(struct triple *p) { return p[-1].third; }
            long element(struct triple *p, long i) { return p[i - 1].second; }
            """);

        // The pointer and the constant, one instruction's address: no mask, and nothing of the program's state
        Assert.Equal(
            [OpCodes.Ldarg_0, OpCodes.Conv_U, OpCodes.Ldc_I4_8, OpCodes.Add, OpCodes.Ldind_I8, OpCodes.Ret],
            MethodCode.Of(program, "second"));
        Assert.Equal(
            [OpCodes.Ldarg_0, OpCodes.Conv_U, OpCodes.Ldc_I4_S, OpCodes.Add, OpCodes.Ldind_I8, OpCodes.Ret],
            MethodCode.Of(program, "before"));
        Assert.DoesNotContain(OpCodes.Ldsfld, MethodCode.Of(program, "element"));

        long[] values = [1, 2, 3, 4, 5, 6];
        fixed (long* p = values)
        {
            Assert.Equal(5L, program.Call<long>("second", (nint)(p + 3)));
            Assert.Equal(3L, program.Call<long>("before", (nint)(p + 3)));
            Assert.Equal(2L, program.Call<long>("element", (nint)p, 1L));
        }
    }

    [Fact]
    public void TheProgramsDataIsAtItsBase()
    {
        using var program = CompiledProgram.Build(
            """
            int table[3] = { 5, 6, 7 };
            int *second = &table[1];
            int *where(void) { return table; }
            int read(void) { return *second; }
            """,
            new CompiledProgram.Options
            {
                Link = static options =>
                {
                    options.AddressModel = AddressModel.Host;
                    options.Exports.AddRange(["table", "second"]);
                },
            });

        // What an address of the layout is in the host is known when the program runs: an exported one is asked for
        nint table = program.Base + (nint)program.AddressOf("table");
        Assert.NotEqual(0, program.Base);
        Assert.Equal(table, program.Call<nint>("where"));
        Assert.Equal(table, program.Call<nint>("table"));
        Assert.Equal(table + 4, *(nint*)program.Call<nint>("second"));

        var module = program.Type("Module");
        Assert.True((void*)program.Base == Pointer.Unbox(module.GetProperty("Base")!.GetValue(null)!));
        Assert.Equal(program.Linked.MemoryEnd, (long)module.GetField("ImageSize")!.GetRawConstantValue()!);
        Assert.Null(module.GetField("MemoryMinimum"));

        ((int*)table)[1] = 60;
        Assert.Equal(60, program.Call<int>("read"));
    }

    [Theory]
    [InlineData("-O0")]
    [InlineData("-O2")]
    public void AVariableAtTheStartOfTheDataIsNotNull(string level)
    {
        using var program = CompiledProgram.Build(
            """
            extern int first __attribute__((visibility("default")));
            int *volatile pointers[3] = { &first, 0, &first };
            int first = 7;
            int *where(void) { return &first; }
            int same(int *p) { return p == &first; }
            int read(long i) { return pointers[i] ? *pointers[i] : -1; }
            void set(void) { pointers[0] = 0; pointers[1] = &first; pointers[2] = &first; }
            double bits(void) { union { int *p; double d; } u = { &first }; return u.d; }
            int often(int n) { for (int i = 0; i < n; i++) { for (int j = 0; j < i; j++) { first ^= i * first + j; } } return first; }
            """,
            new CompiledProgram.Options { ClangOptions = [level], Link = static options => options.AddressModel = AddressModel.Host });

        // The variable that is used most has the number 0 in the layout, as null has everywhere
        Assert.Equal(0, program.AddressOf("first"));
        Assert.Equal(program.Base, program.Call<nint>("where"));
        Assert.Equal(1, program.Call<int>("same", program.Base));
        Assert.Equal(0, program.Call<int>("same", (nint)0));
        Assert.Equal(program.Base, (nint)BitConverter.DoubleToInt64Bits(program.Call<double>("bits")));
        Assert.Equal([7, -1, 7], Enumerable.Range(0, 3).Select(i => program.Call<int>("read", (long)i)));
        program.Call("set");
        Assert.Equal([-1, 7, 7], Enumerable.Range(0, 3).Select(i => program.Call<int>("read", (long)i)));
    }

    private const string Counter = "int count = 5; int *at = &count; int next(void) { return ++*at; }";

    [Fact]
    public void AnInstanceHasDataOfItsOwnAndSharesItWithWhatIsAttached()
    {
        using var program = Build(Counter, mode: StateMode.Instance);
        object first = program.State!, second = program.Type("Module").GetMethod("Initialize")!.Invoke(null, [])!;
        object attached = program.Type("Module").GetMethod("Attach")!.Invoke(null, [first])!;
        Assert.Equal(6, program.CallOn<int>(first, "next"));
        Assert.Equal(7, program.CallOn<int>(attached, "next"));
        Assert.Equal(6, program.CallOn<int>(second, "next"));

        nint Of(object state, string field) => program.Type("State").GetField(field)!.GetValue(state) is nint address ? address
            : (nint)(long)program.Type("State").GetField(field)!.GetValue(state)!;
        Assert.Equal(Of(first, "Memory"), Of(attached, "Memory"));
        Assert.NotEqual(Of(first, "Memory"), Of(second, "Memory"));

    }

    [Fact]
    public void InitializingAgainChangesNothing()
    {
        using var program = Build(Counter);
        nint @base = program.Base;
        Assert.Equal(6, program.Call<int>("next"));
        program.Type("Module").GetMethod("Initialize")!.Invoke(null, []);
        Assert.Equal(@base, program.Base);
        Assert.Equal(7, program.Call<int>("next"));
    }

    [Fact]
    public void IsInitializedByOneOfTheThreadsThatAskForIt()
    {
        // Every thread that comes back from Initialize finds the program there, whoever made it. (Often enough, with
        // an assembly that is loaded anew each time, for two threads to meet in it)
        byte[] image;
        using (var program = Build(Counter + " int peek(void) { return *at; }"))
        {
            image = program.Image;
        }

        for (int round = 0; round < 20; round++)
        {
            var context = new AssemblyLoadContext("rilica-threads", isCollectible: true);
            var assembly = context.LoadFromStream(new MemoryStream(image));
            var initialize = assembly.GetType("Rilica.Test.Program.Module")!.GetMethod("Initialize")!.CreateDelegate<Action>();
            var peek = assembly.GetType("Rilica.Test.Program.Exports")!.GetMethod("peek")!.CreateDelegate<Func<int>>();
            var memory = assembly.GetType("Rilica.Test.Program.State")!.GetField("Memory")!;
            const int Threads = 4;
            var seen = new (nint Base, int Value)[Threads];
            using var start = new Barrier(Threads);
            var threads = Enumerable.Range(0, Threads).Select(i => new Thread(() =>
            {
                start.SignalAndWait();
                initialize();
                seen[i] = ((nint)memory.GetValue(null)!, peek());
            })).ToArray();
            Array.ForEach(threads, static thread => thread.Start());
            Array.ForEach(threads, static thread => thread.Join());

            Assert.NotEqual(0, seen[0].Base);
            Assert.All(seen, one => Assert.Equal((seen[0].Base, 5), one));
            context.Unload();
        }
    }

    [Fact]
    public void TheDataIsAlignedAsItAsksToBe()
    {
        using var program = Build(
            """
            _Alignas(1 << 18) char large[3] = "ab";
            const void *where(void) { return large; }
            """);
        nint large = program.Call<nint>("where");
        Assert.Equal(0, large % (1 << 18));
        Assert.Equal((byte)'b', ((byte*)large)[1]);
    }

    [Fact]
    public void AVectorOfAddressesIsMadeWithTheBase()
    {
        // All addresses; an address among numbers, null and a function; and as integers
        using var program = BuildIr(
            """
            @a = global [4 x i32] [i32 1, i32 2, i32 3, i32 4]
            @b = global i32 9
            define i32 @f() {
              ret i32 77
            }
            define void @both(ptr %to) {
              store <2 x ptr> <ptr getelementptr (i8, ptr @a, i64 8), ptr @b>, ptr %to
              ret void
            }
            define void @mixed(ptr %to) {
              store <4 x ptr> <ptr null, ptr @b, ptr @f, ptr inttoptr (i64 -4096 to ptr)>, ptr %to
              ret void
            }
            define void @numbers(ptr %to) {
              store <2 x i64> <i64 5, i64 ptrtoint (ptr @a to i64)>, ptr %to
              ret void
            }
            """);
        nint a = program.Base + (nint)program.AddressOf("a"), b = program.Base + (nint)program.AddressOf("b");
        nint* to = stackalloc nint[4];
        program.Call("both", (nint)to);
        Assert.Equal([a + 8, b], new ReadOnlySpan<nint>(to, 2).ToArray());
        program.Call("mixed", (nint)to);
        nint f = program.Base + (nint)program.Linked.PointerToEntry(program.Linked.Table.Single(static f => f?.Name == "f")!.TableIndex);
        Assert.Equal([0, b, f, -4096], new ReadOnlySpan<nint>(to, 4).ToArray());
        program.Call("numbers", (nint)to);
        Assert.Equal([5, a], new ReadOnlySpan<nint>(to, 2).ToArray());
    }

    [Fact]
    public void ADistanceBetweenAddressesIsANumber()
    {
        using var program = BuildIr(
            """
            @a = global [4 x i32] zeroinitializer
            @b = global i32 9
            define i64 @distance() {
              ret i64 sub (i64 ptrtoint (ptr @b to i64), i64 ptrtoint (ptr @a to i64))
            }
            define i32 @narrow() {
              ret i32 sub (i32 trunc (i64 ptrtoint (ptr @a to i64) to i32), i32 trunc (i64 ptrtoint (ptr @b to i64) to i32))
            }
            define i64 @above() {
              ret i64 add (i64 sub (i64 24, i64 ptrtoint (ptr @a to i64)), i64 ptrtoint (ptr @a to i64))
            }
            """);
        long distance = program.AddressOf("b") - program.AddressOf("a");
        Assert.Equal(distance, program.Call<long>("distance"));
        Assert.Equal((int)-distance, program.Call<int>("narrow"));
        Assert.Equal(24L, program.Call<long>("above"));
    }

    [Fact]
    public void AnAddressCutTo32BitsIsAValueOfCode()
    {
        // (clang computes a distance in 32 bits so, of which only one of the two is a constant)
        using var program = BuildIr(
            """
            @a = global [4 x i32] zeroinitializer
            define i32 @cut() {
              ret i32 ptrtoint (ptr getelementptr (i8, ptr @a, i64 8) to i32)
            }
            define i32 @distance(ptr %p) {
              %n = ptrtoint ptr %p to i32
              %d = sub i32 %n, ptrtoint (ptr @a to i32)
              ret i32 %d
            }
            define i64 @widened() {
              %w = zext i32 ptrtoint (ptr @a to i32) to i64
              ret i64 %w
            }
            define ptr @place() {
              ret ptr @a
            }
            """);
        long a = program.Call<nint>("place");
        Assert.Equal((int)(a + 8), program.Call<int>("cut"));
        Assert.Equal(12, program.Call<int>("distance", (nint)(a + 12)));
        Assert.Equal((uint)a, program.Call<long>("widened"));
    }

    [Fact]
    public void AnAddressIsTakenFromANumberInCode()
    {
        // (all bits of a number turned are the number taken from -1: clang counts the turns of a loop between two symbols so)
        using var program = BuildIr(
            """
            @a = global [4 x i32] zeroinitializer
            define i64 @negated() {
              ret i64 sub (i64 0, i64 ptrtoint (ptr getelementptr (i8, ptr @a, i64 4) to i64))
            }
            define i64 @distance(ptr %p) {
              %n = ptrtoint ptr %p to i64
              %d = add i64 %n, sub (i64 -4, i64 ptrtoint (ptr @a to i64))
              ret i64 %d
            }
            define i64 @turned() {
              ret i64 xor (i64 ptrtoint (ptr @a to i64), i64 -1)
            }
            define i64 @turned_twice() {
              ret i64 xor (i64 -1, i64 xor (i64 ptrtoint (ptr @a to i64), i64 -1))
            }
            define i32 @narrow() {
              ret i32 trunc (i64 xor (i64 ptrtoint (ptr @a to i64), i64 -1) to i32)
            }
            define i32 @turned_narrow() {
              ret i32 xor (i32 ptrtoint (ptr @a to i32), i32 -1)
            }
            define i32 @byte() {
              %v = zext i8 trunc (i64 sub (i64 3, i64 ptrtoint (ptr @a to i64)) to i8) to i32
              ret i32 %v
            }
            define i32 @signed_byte() {
              %v = sext i8 trunc (i64 sub (i64 3, i64 ptrtoint (ptr @a to i64)) to i8) to i32
              ret i32 %v
            }
            define i32 @index(ptr %p) {
              %n = ptrtoint ptr %p to i8
              %d = add i8 %n, trunc (i64 sub (i64 1, i64 ptrtoint (ptr @a to i64)) to i8)
              %v = zext i8 %d to i32
              ret i32 %v
            }
            define i32 @lowest() {
              %v = zext i16 trunc (i64 ptrtoint (ptr getelementptr (i8, ptr @a, i64 5) to i64) to i16) to i32
              ret i32 %v
            }
            define i32 @signed_lowest() {
              %v = sext i16 trunc (i64 ptrtoint (ptr getelementptr (i8, ptr @a, i64 5) to i64) to i16) to i32
              ret i32 %v
            }
            define i64 @most() {
              %v = sext i40 trunc (i64 sub (i64 3, i64 ptrtoint (ptr @a to i64)) to i40) to i64
              ret i64 %v
            }
            define i1 @is_odd() {
              ret i1 trunc (i64 ptrtoint (ptr getelementptr (i8, ptr @a, i64 5) to i64) to i1)
            }
            define i64 @between() {
              ret i64 add (i64 xor (i64 ptrtoint (ptr @a to i64), i64 -1), i64 ptrtoint (ptr getelementptr (i8, ptr @a, i64 16) to i64))
            }
            define i32 @read(i64 %n) {
              %p = getelementptr i8, ptr inttoptr (i64 sub (i64 8, i64 ptrtoint (ptr @a to i64)) to ptr), i64 %n
              %v = load i32, ptr %p
              ret i32 %v
            }
            define void @write(i32 %v) {
              store i32 %v, ptr getelementptr (i8, ptr @a, i64 8)
              ret void
            }
            define ptr @place() {
              ret ptr @a
            }
            @first = thread_local global i64 1
            @own = thread_local global i64 2
            define i64 @less_own() {
              ret i64 sub (i64 3, i64 ptrtoint (ptr @own to i64))
            }
            define i32 @byte_less_own() {
              %v = zext i8 trunc (i64 sub (i64 3, i64 ptrtoint (ptr @own to i64)) to i8) to i32
              ret i32 %v
            }
            define ptr @own_place() {
              ret ptr @own
            }
            """);
        long a = program.Call<nint>("place");
        Assert.Equal(-(a + 4), program.Call<long>("negated"));
        Assert.Equal(20L, program.Call<long>("distance", (nint)(a + 24)));
        Assert.Equal(~a, program.Call<long>("turned"));
        Assert.Equal(a, program.Call<long>("turned_twice"));
        Assert.Equal((int)~a, program.Call<int>("narrow"));
        Assert.Equal((int)~a, program.Call<int>("turned_narrow"));
        Assert.Equal((byte)(3 - a), program.Call<int>("byte"));
        Assert.Equal((sbyte)(3 - a), program.Call<int>("signed_byte"));
        Assert.Equal(12, program.Call<int>("index", (nint)(a + 11)));
        Assert.Equal((ushort)(a + 5), program.Call<int>("lowest"));
        Assert.Equal((short)(a + 5), program.Call<int>("signed_lowest"));
        Assert.Equal((3 - a) << 24 >> 24, program.Call<long>("most"));
        Assert.Equal(1, program.Call<int>("is_odd"));
        Assert.Equal(15L, program.Call<long>("between"));
        program.Call("write", 77);
        Assert.Equal(77, program.Call<int>("read", 2 * a));
        Assert.Equal(3 - program.Call<nint>("own_place"), program.Call<long>("less_own"));
        Assert.Equal((byte)(3 - program.Call<nint>("own_place")), program.Call<int>("byte_less_own"));
    }

    [Theory]
    [InlineData("-O1")]
    [InlineData("-O2")]
    [InlineData("-O3")]
    public void ALoopFromOneSymbolToAnotherIsCompiled(string level)
    {
        using var program = CompiledProgram.Build(
            """
            typedef struct { long value, other; } entry;
            #define ENTRY(name, value) __attribute__((section("table"), used)) static entry name = { value, 0 }
            ENTRY(one, 1); ENTRY(two, 20); ENTRY(three, 300);
            extern entry __start_table[], __stop_table[];
            long sum(void) { long sum = 0; for (entry *p = __start_table; p < __stop_table; p++) sum += p->value; return sum; }
            long longer(void) { long sum = 0; for (entry *p = __start_table; p < __stop_table; p++) sum += p->value * (p - __start_table + 1); return sum; }
            long backwards(void) { long sum = 0; for (entry *p = __stop_table; p > __start_table; ) sum = sum * 2 + (--p)->value; return sum; }
            void fill(long v) { for (entry *p = __start_table; p < __stop_table; p++) p->other = v; }
            long others(void) { long sum = 0; for (entry *p = __start_table; p < __stop_table; p++) sum += p->other; return sum; }
            """,
            new CompiledProgram.Options
            {
                Triple = Clang.TripleAArch64,
                ClangOptions = [level],
                Link = static options => options.AddressModel = AddressModel.Host,
            });
        Assert.Equal(321L, program.Call<long>("sum"));
        Assert.Equal(941L, program.Call<long>("longer"));
        Assert.Equal(1241L, program.Call<long>("backwards"));
        program.Call("fill", 7L);
        Assert.Equal(21L, program.Call<long>("others"));
    }

    [Theory]
    [InlineData("-O1")]
    [InlineData("-O2")]
    public void AnIndexThatIsCutToAByteIsCompiled(string level)
    {
        // (clang cuts the address of the table, and not the distance to it)
        using var program = CompiledProgram.Build(
            """
            static const char kinds[] = "}-+?=";
            static const char *find(const char *p, int c) { for (; *p; p++) if (*p == c) return p; return 0; }
            __attribute__((noinline)) unsigned char kind(int c) { const char *p = find(kinds, c); return p ? p - kinds + 1 : 0; }
            int all(void) { return kind('}') * 100 + kind('=') * 10 + kind('x'); }
            __attribute__((noinline)) signed char before(const char *p) { return kinds - p; }
            int less(void) { return before(kinds + 3); }
            """,
            new CompiledProgram.Options
            {
                Triple = Clang.TripleAArch64,
                ClangOptions = [level],
                Link = static options => options.AddressModel = AddressModel.Host,
            });
        Assert.Equal(150, program.Call<int>("all"));
        Assert.Equal(-3, program.Call<int>("less"));
    }

    [Theory]
    [InlineData("-O0", AddressModel.Host)]
    [InlineData("-O2", AddressModel.Host)]
    [InlineData("-O2", AddressModel.Isolated)]
    public void AnAddressIsKeptInAFloatingPointNumber(string level, AddressModel model)
    {
        // (as the values of script languages are: a number, or a pointer in the bits of one)
        using var program = CompiledProgram.Build(
            """
            typedef union { void *pointer; double number; unsigned word; float half; } value;
            static int things[4];
            double boxed(void) { value v; v.pointer = &things[1]; return v.number; }
            float cut(void) { value v; v.word = (unsigned)(unsigned long)&things[2]; return v.half; }
            long place(void) { return (long)things; }
            """,
            new CompiledProgram.Options { Triple = Clang.TripleAArch64, ClangOptions = [level], Link = options => options.AddressModel = model });
        long place = program.Call<long>("place");
        Assert.NotEqual(0, place);
        Assert.Equal(place + 4, BitConverter.DoubleToInt64Bits(program.Call<double>("boxed")));
        Assert.Equal((int)(place + 8), BitConverter.SingleToInt32Bits(program.Call<float>("cut")));
    }

    [Theory]
    [InlineData(AddressModel.Host)]
    [InlineData(AddressModel.Isolated)]
    public void AnAddressInAVectorOfNumbersLeavesTheOthersAsTheyAre(AddressModel model)
    {
        const string Source =
            """
            @target = global [4 x i32] zeroinitializer
            define void @fill(ptr %to) {
              store <2 x double> <double -0.0, double bitcast (i64 ptrtoint (ptr @target to i64) to double)>, ptr %to
              ret void
            }
            define i64 @word(i64 %index) {
              %to = alloca <2 x double>
              call void @fill(ptr %to)
              %at = getelementptr i64, ptr %to, i64 %index
              %word = load i64, ptr %at
              ret i64 %word
            }
            define i64 @place() {
              ret i64 ptrtoint (ptr @target to i64)
            }
            """;
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes(Source), "input.ll")],
            new CompiledProgram.Options { Link = options => options.AddressModel = model });
        Assert.Equal(long.MinValue, program.Call<long>("word", 0L));
        Assert.Equal(program.Call<long>("place"), program.Call<long>("word", 1L));
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void ATruthValueOfAMaskMayBeComputedFromAnAddress(AddressModel model)
    {
        const string Source =
            """
            @bytes = global [4 x i8] zeroinitializer, align 4
            define <4 x i32> @chosen(<4 x i32> %a, <4 x i32> %b) {
              %c = select <4 x i1> <i1 trunc (i64 ptrtoint (ptr getelementptr (i8, ptr @bytes, i64 1) to i64) to i1), i1 trunc (i64 ptrtoint (ptr @bytes to i64) to i1), i1 true, i1 false>, <4 x i32> %a, <4 x i32> %b
              ret <4 x i32> %c
            }
            define i32 @sum() {
              %c = call <4 x i32> @chosen(<4 x i32> <i32 1, i32 2, i32 4, i32 8>, <4 x i32> <i32 16, i32 32, i32 64, i32 128>)
              %s = call i32 @llvm.vector.reduce.add.v4i32(<4 x i32> %c)
              ret i32 %s
            }
            declare i32 @llvm.vector.reduce.add.v4i32(<4 x i32>)
            """;
        using var program = CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes(Source), "input.ll")],
            new CompiledProgram.Options { Link = options => options.AddressModel = model });
        Assert.Equal(1 + 32 + 4 + 128, program.Call<int>("sum"));
    }

    [Fact]
    public void CodeComputesWhatIsMadeOfAnAddressOtherThanByAdding()
    {
        // Each is a number that only the place of the program's data says, and that no sum with it gives
        using var program = BuildIr(
            """
            @a = global i32 1
            @b = global i32 2
            define i64 @place(i32 %of) {
              %is = icmp eq i32 %of, 0
              %at = select i1 %is, ptr @a, ptr @b
              %place = ptrtoint ptr %at to i64
              ret i64 %place
            }
            define i64 @place_of_place() {
              ret i64 ptrtoint (ptr @place to i64)
            }
            define i64 @flipped() {
              ret i64 xor (i64 ptrtoint (ptr @a to i64), i64 -1234567890123)
            }
            define i64 @function_flipped() {
              ret i64 add (i64 xor (i64 ptrtoint (ptr @place to i64), i64 -1234567890123), i64 3)
            }
            define ptr @flipped_as_pointer() {
              ret ptr inttoptr (i64 xor (i64 -1234567890123, i64 ptrtoint (ptr @place to i64)) to ptr)
            }
            define i32 @half_flipped() {
              ret i32 xor (i32 trunc (i64 ptrtoint (ptr @a to i64) to i32), i32 77)
            }
            define i64 @summed() {
              ret i64 add (i64 ptrtoint (ptr @a to i64), i64 ptrtoint (ptr @b to i64))
            }
            define i64 @negated_twice() {
              ret i64 sub (i64 sub (i64 0, i64 ptrtoint (ptr @a to i64)), i64 ptrtoint (ptr @b to i64))
            }
            define i8 @lowest_byte_flipped() {
              ret i8 xor (i8 trunc (i64 ptrtoint (ptr @b to i64) to i8), i8 85)
            }
            define i8 @lowest_byte_of_flipped() {
              ret i8 trunc (i64 xor (i64 ptrtoint (ptr @b to i64), i64 85) to i8)
            }
            define i64 @on_some_ways(i32 %of) {
            entry:
              switch i32 %of, label %other [ i32 0, label %join
                                             i32 1, label %join
                                             i32 2, label %two ]
            two:
              br label %join
            other:
              br label %join
            join:
              %value = phi i64 [ xor (i64 ptrtoint (ptr @a to i64), i64 7), %entry ], [ xor (i64 ptrtoint (ptr @a to i64), i64 7), %entry ], [ 5, %two ], [ xor (i64 ptrtoint (ptr @b to i64), i64 9), %other ]
              ret i64 %value
            }
            define i64 @called(i64 %unflipped) {
              %is = icmp eq i64 %unflipped, 0
              br i1 %is, label %call, label %no
            call:
              %result = call i64 inttoptr (i64 xor (i64 ptrtoint (ptr @place to i64), i64 0) to ptr)(i32 1)
              ret i64 %result
            no:
              ret i64 0
            }
            """);
        const long Key = -1234567890123;
        long a = program.Call<long>("place", 0), b = program.Call<long>("place", 1), place = program.Call<long>("place_of_place");
        Assert.Equal(a ^ Key, program.Call<long>("flipped"));
        Assert.Equal((place ^ Key) + 3, program.Call<long>("function_flipped"));
        Assert.Equal((nint)(place ^ Key), program.Call<nint>("flipped_as_pointer"));
        Assert.Equal((int)a ^ 77, program.Call<int>("half_flipped"));
        Assert.Equal(a + b, program.Call<long>("summed"));
        Assert.Equal(-a - b, program.Call<long>("negated_twice"));
        Assert.Equal((byte)(b ^ 85), (byte)program.Call<int>("lowest_byte_flipped"));
        Assert.Equal((byte)(b ^ 85), (byte)program.Call<int>("lowest_byte_of_flipped"));
        Assert.Equal([a ^ 7, a ^ 7, 5, b ^ 9], Enumerable.Range(0, 4).Select(of => program.Call<long>("on_some_ways", of)));
        Assert.Equal(2, MethodCode.Of(program, "on_some_ways").CountOf(OpCodes.Xor));
        Assert.Equal(b, program.Call<long>("called", 0L));
    }

    /// <summary>Hashes and marks of the addresses of functions and variables, which clang makes constants of in many forms.</summary>
    [Theory]
    [InlineData("-O1")]
    [InlineData("-O2")]
    [InlineData("-O3")]
    public void AHashOfAddressesIsComputedAsFromVariables(string level)
    {
        const string Names = "A(f) A(g) A(&x) A(&y[3])";
        const string Forms = """
            F(0, (unsigned char)(p ^ 0x55)) F(1, (p ^ q) & 12) F(2, (unsigned short)(p ^ (p >> 7))) F(3, (int)(p * 31 ^ q)) F(4, (p ^ q) == 16)
            F(5, (short)~(p | q)) F(6, (p + q) >> 3) F(7, (unsigned)p % 97) F(8, (signed char)(p ^ q ^ 0x80)) F(9, ((p >> 4) ^ (q >> 9)) & 63)
            F(10, (p ^ 1) < (q ^ 1)) F(11, (long)(p << 33 ^ q) >> 40) F(12, p & 1 ? p : q ^ 3) F(13, (double)(unsigned char)(p ^ q)) F(14, -p ^ q)
            """;
        using var program = CompiledProgram.Build(
            $$"""
            typedef unsigned long u;
            long f(long a) { return a + 1; }
            long g(long a) { return a * 3; }
            long x, y[9];
            #define F(n, e) case n: return (u)(e);
            static inline __attribute__((always_inline)) u of(int form, u p, u q) { switch (form) { {{Forms}} } return 0; }
            void *volatile places[] = { f, g, &x, &y[3] };
            u by_variables(int form, int one, int other) { return of(form, (u)places[one], (u)places[other]); }
            u by_constants(int form, int one, int other)
            {
                switch (one * 4 + other)
                {
            #define A(n) (u)n
            {{string.Concat(from one in Enumerable.Range(0, 4) from other in Enumerable.Range(0, 4) select $"case {(one * 4) + other}: return of(form, {Names.Split(") ")[one].TrimEnd(')')}), {Names.Split(") ")[other].TrimEnd(')')}));\n")}}
                }
                return 0;
            }
            """,
            new CompiledProgram.Options { ClangOptions = [level], Triple = Clang.TripleAArch64, Link = static options => options.AddressModel = AddressModel.Host });
        for (int form = 0; form < 15; form++)
        {
            for (int pair = 0; pair < 16; pair++)
            {
                Assert.Equal((form, pair, program.Call<long>("by_variables", form, pair / 4, pair % 4)), (form, pair, program.Call<long>("by_constants", form, pair / 4, pair % 4)));
            }
        }
    }

    /// <summary>
    /// A pointer to data looks like one to a function where 8 bytes behind it there is the number of the type that is called: none that a
    /// program is likely to have there is one.
    /// </summary>
    [Fact]
    public void DataWithANumberInItIsNoFunction()
    {
        using var program = Build(
            """
            struct item { void *data; int count; };
            static int numbers[4];
            struct item item = { numbers, 0 };
            long twice(long x) { return 2 * x; }
            int thrice(int x) { return 3 * x; }
            void nothing(void) { }
            void *volatile any = twice;
            void *volatile others[] = { thrice, nothing };
            long call(void) { return ((long (*)(long))any)(21) + ((int (*)(int))others[0])(1); }
            long call_data(int number) {
              item.count = number;
              any = &item;
              return ((long (*)(long))any)(5);
            }
            """);
        Assert.Equal(45, program.Call<long>("call"));
        foreach (int number in Enumerable.Range(-1, 1500).Concat(Enumerable.Range(12, 19).Select(static bits => 1 << bits)).Concat(Enumerable.Range(1, 1000).Select(static pages => pages * 8192)))
        {
            Assert.Contains("is no function", Assert.Throws<TrapException>(() => program.Call<long>("call_data", number)).Message);
        }
    }

    [Fact]
    public void AFunctionIsBeforeTheDataAlsoInAConstant()
    {
        using var program = Build(
            """
            static int data[2];
            static long f(long x) { return x + 1; }
            void *volatile function = f, *volatile variable = data;
            int by_constants(void) {
              return ((unsigned long)f < (unsigned long)data) | ((unsigned long)f > (unsigned long)data) << 1 | ((long)f < (long)data) << 2 | ((unsigned long)&data[1] > (unsigned long)data) << 3;
            }
            int by_values(void) {
              void *f = function, *data = variable;
              return ((unsigned long)f < (unsigned long)data) | ((unsigned long)f > (unsigned long)data) << 1 | ((long)f < (long)data) << 2 | ((unsigned long)data + 4 > (unsigned long)data) << 3;
            }
            """,
            Clang.TripleAArch64);
        Assert.Equal(1 | 4 | 8, program.Call<int>("by_values"));
        Assert.Equal(1 | 4 | 8, program.Call<int>("by_constants"));
    }

    [Fact]
    public void CodeComputesTheElementsThatAreMadeOfAnAddress()
    {
        // (what the elements beside them are stays, and so do addresses and numbers in the same constant)
        using var program = BuildIr(
            """
            %pair = type { i64, i64 }
            %nested = type { i32, i32, %pair, [2 x i64], <2 x i64> }
            @a = global i32 1
            @b = global i32 2
            define i64 @place_of_a() {
              ret i64 ptrtoint (ptr @a to i64)
            }
            define i64 @place_of_b() {
              ret i64 ptrtoint (ptr @b to i64)
            }
            define internal %pair @some_pair() noinline {
              ret %pair { i64 xor (i64 ptrtoint (ptr @a to i64), i64 -1234567890123), i64 7 }
            }
            define void @pair(ptr %to) {
              %pair = call %pair @some_pair()
              %first = extractvalue %pair %pair, 0
              %second = extractvalue %pair %pair, 1
              store i64 %first, ptr %to
              %place = getelementptr i64, ptr %to, i64 1
              store i64 %second, ptr %place
              ret void
            }
            define internal i64 @sum_of([2 x i64] %pair) noinline {
              %first = extractvalue [2 x i64] %pair, 0
              %second = extractvalue [2 x i64] %pair, 1
              %sum = add i64 %first, %second
              ret i64 %sum
            }
            define i64 @passed() {
              %sum = call i64 @sum_of([2 x i64] [i64 5, i64 xor (i64 ptrtoint (ptr @b to i64), i64 99)])
              ret i64 %sum
            }
            define void @nested(ptr %to) {
              store %nested { i32 trunc (i64 xor (i64 ptrtoint (ptr @a to i64), i64 3) to i32), i32 11, %pair { i64 xor (i64 ptrtoint (ptr @b to i64), i64 5), i64 9 },
                [2 x i64] [i64 ptrtoint (ptr @a to i64), i64 xor (i64 ptrtoint (ptr @a to i64), i64 6)],
                <2 x i64> <i64 xor (i64 ptrtoint (ptr @b to i64), i64 7), i64 ptrtoint (ptr @b to i64)> }, ptr %to
              ret void
            }
            define void @flipped_in_a_vector(ptr %to) {
              store <2 x i64> <i64 12, i64 xor (i64 ptrtoint (ptr @a to i64), i64 1)>, ptr %to
              ret void
            }
            define void @negated_in_a_vector(ptr %to) {
              store <2 x i64> <i64 sub (i64 0, i64 ptrtoint (ptr @a to i64)), i64 ptrtoint (ptr @b to i64)>, ptr %to
              ret void
            }
            define void @cut_in_a_vector(ptr %to) {
              store <4 x i32> <i32 trunc (i64 ptrtoint (ptr @a to i64) to i32), i32 5, i32 trunc (i64 ptrtoint (ptr @b to i64) to i32), i32 6>, ptr %to
              ret void
            }
            define void @places_in_a_vector(ptr %to) {
              store <2 x ptr> getelementptr (i8, ptr @a, <2 x i64> <i64 1, i64 2>), ptr %to
              ret void
            }
            define void @chosen(ptr %to, i1 %first) {
            entry:
              br i1 %first, label %join, label %other
            other:
              br label %join
            join:
              %pair = phi [2 x i64] [ [i64 xor (i64 ptrtoint (ptr @a to i64), i64 1), i64 2], %entry ], [ [i64 3, i64 xor (i64 ptrtoint (ptr @b to i64), i64 4)], %other ]
              store [2 x i64] %pair, ptr %to
              ret void
            }
            """);
        long a = program.Call<long>("place_of_a"), b = program.Call<long>("place_of_b");
        Assert.Equal([a ^ -1234567890123, 7], Stored(2, "pair"));
        Assert.Equal(5 + (b ^ 99), program.Call<long>("passed"));
        long[] nested = Stored(10, "nested");
        Assert.Equal([(uint)(a ^ 3) | 11L << 32, b ^ 5, 9, a, a ^ 6], nested[..5]);
        Assert.Equal([b ^ 7, b], nested[6..8]);
        Assert.Equal([a + 1, a + 2], Stored(2, "places_in_a_vector"));
        Assert.Equal([12, a ^ 1], Stored(2, "flipped_in_a_vector"));
        Assert.Equal([-a, b], Stored(2, "negated_in_a_vector"));
        Assert.Equal([(uint)a | 5L << 32, (uint)b | 6L << 32], Stored(2, "cut_in_a_vector"));
        Assert.Equal([a ^ 1, 2], Stored(2, "chosen", 1));
        Assert.Equal([3, b ^ 4], Stored(2, "chosen", 0));

        unsafe long[] Stored(int count, string function, params object[] arguments)
        {
            long* to = stackalloc long[count + 2];
            to = (long*)(((nuint)to + 15) & ~(nuint)15);
            program.Call(function, [(nint)to, .. arguments]);
            return new Span<long>(to, count).ToArray();
        }
    }

    /// <summary>A structure of a hidden pointer and a number, returned and passed: clang makes one constant of it.</summary>
    [Theory]
    [InlineData("-O0")]
    [InlineData("-O1")]
    [InlineData("-O2")]
    [InlineData("-O2 -fPIC")]
    public void AStructureWithAHiddenPointerIsReturnedAndPassed(string level)
    {
        using var program = CompiledProgram.Build(
            """
            typedef unsigned long u;
            struct pair { u hidden; long number; };
            #define KEY 0x5a5a1234567855aaul
            static long add_one(long x) { return x + 1; }
            static int data[4];
            __attribute__((noinline)) struct pair of_function(void) { return (struct pair){ (u)add_one ^ KEY, 7 }; }
            __attribute__((noinline)) struct pair of_data(void) { return (struct pair){ (u)&data[1] ^ KEY, 8 }; }
            __attribute__((noinline)) long shown(struct pair p) { return ((long (*)(long))(p.hidden ^ KEY))(p.number); }
            long call(void) { struct pair p = of_function(); return ((long (*)(long))(p.hidden ^ KEY))(p.number); }
            long pass(void) { return shown((struct pair){ (u)add_one ^ KEY, 20 }); }
            __attribute__((noinline)) void fill(u *to) { to[0] = (u)add_one ^ KEY; to[1] = (u)&data[1] ^ KEY; to[2] = -(u)data; to[3] = (u)&data[3]; ((int *)to)[8] = (int)(u)data; ((int *)to)[9] = (int)(u)add_one; }
            long filled(void)
            {
              u places[5];
              void *volatile function = add_one, *volatile variable = data;
              fill(places);
              return (places[0] == ((u)function ^ KEY)) + 2 * (places[1] == ((u)variable + 4 ^ KEY)) + 4 * (places[2] == -(u)variable) + 8 * (places[3] == (u)variable + 12)
                + 16 * (((int *)places)[8] == (int)(u)variable) + 32 * (((int *)places)[9] == (int)(u)function);
            }
            long write(void) { struct pair p = of_data(); *(int *)(p.hidden ^ KEY) = p.number; return data[1]; }
            """,
            new CompiledProgram.Options { ClangOptions = level.Split(' '), Triple = Clang.TripleAArch64, Link = static options => options.AddressModel = AddressModel.Host });
        Assert.Equal(8, program.Call<long>("call"));
        Assert.Equal(21, program.Call<long>("pass"));
        Assert.Equal(63, program.Call<long>("filled"));
        Assert.Equal(8, program.Call<long>("write"));
    }

    [Fact]
    public void ReportsWhatAsksForAMemoryOfItsOwn()
    {
        var error = Assert.Throws<CompileException>(() => Build(
            """
            __SIZE_TYPE__ pages(void) { return __builtin_wasm_memory_size(0); }
            __SIZE_TYPE__ grow(__SIZE_TYPE__ delta) { return __builtin_wasm_memory_grow(0, delta); }
            """));
        Assert.Equal(["grow", "pages"], error.Problems.Select(static p => p.Function).Order());
        Assert.All(error.Problems, static problem => Assert.Contains("addresses of the host", problem.Message));
    }

    [Fact]
    public void RefusesWhatSaysSomethingOfAMemoryOfItsOwn()
    {
        var error = Assert.Throws<CompileException>(() =>
            CompiledProgram.Build("int f(void) { return 1; }", OptionsOf(compile: static options => options.UnusedLowMemory = 4096)));
        Assert.Contains("addresses of the host", error.Message);

        // Rulidot's host gives a program its memory
        error = Assert.Throws<CompileException>(() => RulidotProgram.Build(
            "int f(void) { return 1; }", new RulidotProgram.Options { Link = static options => options.AddressModel = AddressModel.Host }));
        Assert.Contains("addresses of the host", error.Message);
    }

    [Fact]
    public void ABlockIsCopiedAndFilledWhereItIs()
    {
        using var program = Build(
            """
            void copy(void *to, const void *from, long long n) { __builtin_memcpy(to, from, n); }
            void move(void *to, const void *from, long long n) { __builtin_memmove(to, from, n); }
            void fill(void *to, int value, long long n) { __builtin_memset(to, value, n); }
            """);
        byte[] from = [.. Enumerable.Range(0, 5000).Select(static i => (byte)(i * 7))], to = new byte[5000];
        fixed (byte* p = from, q = to)
        {
            program.Call("copy", (nint)q, (nint)p, 5000L);
            Assert.Equal(from, to);
            program.Call("move", (nint)(q + 100), (nint)q, 4900L);
            Assert.Equal(from[..4900], to[100..]);
            program.Call("fill", (nint)(q + 1), 0x5A, 4998L);
        }

        Assert.Equal((from[0], (byte)0x5A, (byte)0x5A, from[4899]), (to[0], to[1], to[4998], to[4999]));
    }

    /// <summary>What a C library asks for a function that its host is to run on a thread of its own.</summary>
    private const string FunctionForItsHost =
        """
        long address_of(void (*function)(void *)) __asm__("rilica.method.address");
        static long sum;
        static void add(void *number) { __atomic_fetch_add(&sum, *(long *)number, __ATOMIC_SEQ_CST); }
        long method(void) { return address_of(add); }
        long total(void) { return sum; }
        """;

    [Theory]
    [InlineData(Clang.Triple)]
    [InlineData(Clang.TripleAArch64)]
    public void GivesItsHostAFunctionToCallOnAnyThread(string triple)
    {
        using var program = Build(FunctionForItsHost.Replace("long", "long long"), triple);
        var function = (delegate*<long, void>)program.Call<long>("method");
        Assert.True(function is not null);

        var threads = Enumerable.Range(1, 8).Select(i => new Thread(() =>
        {
            long number = i;
            function((long)&number);
        })).ToArray();
        Array.ForEach(threads, static thread => thread.Start());
        Array.ForEach(threads, static thread => thread.Join());
        Assert.Equal(36, program.Call<long>("total"));
    }

    [Fact]
    public void GivesItsHostNoFunctionWhereOneThreadRunsTheProgram()
    {
        // A memory of its own, with the stack that one thread has in it, or a state for each instance
        using var isolated = CompiledProgram.Build(FunctionForItsHost, new CompiledProgram.Options { Triple = Clang.TripleAArch64 });
        Assert.Equal(0, isolated.Call<long>("method"));
        using var instance = Build(FunctionForItsHost, Clang.TripleAArch64, StateMode.Instance);
        Assert.Equal(0, instance.Call<long>("method"));

        // A register that is a variable of all threads
        using var register = Build(
            """
            long address_of(void (*function)(void *)) __asm__("rilica.method.address");
            long get(void) __asm__("rilica.global.get.mine");
            static void nothing(void *argument) { }
            long method(void) { return address_of(nothing) + get(); }
            """,
            Clang.TripleAArch64);
        Assert.Equal(0, register.Call<long>("method"));
    }
}
