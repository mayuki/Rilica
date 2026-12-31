using System.Reflection;
using System.Text;
using Rilica.IR;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Exceptions of a program's language: C++ with a little runtime (<see cref="ExceptionRuntime"/>), so that what is tested is what
/// Rilica makes of <c>invoke</c>, landing pads and the unwinder's functions, and no library's.
/// </summary>
public sealed class UnwindingTests
{
    /// <summary>What the programs have in common: functions that throw, and one that notes in which order things happen.</summary>
    private const string Declarations =
        """
        #define NOINLINE __attribute__((noinline))
        struct Error { int code; };
        struct Other { long code; };

        static int notes[64], count;
        static NOINLINE void note(int what) { notes[count++ & 63] = what; }
        extern "C" int noted(int i) { return i < count ? notes[i] : -1; }
        extern "C" int exceptions_alive(void);

        struct Cleaned { int what; Cleaned(int what) : what(what) {} NOINLINE ~Cleaned() { note(what); } };

        /* 0 throws nothing, 1 an int, 2 an Error, 3 an Other, 4 a double */
        static NOINLINE int thrower(int kind, int value) {
          switch (kind) {
            case 1: throw value;
            case 2: throw Error{value};
            case 3: throw Other{value};
            case 4: throw (double)value;
          }
          return value * 2;
        }

        """;

    private static CompiledProgram Build(string source, AddressModel model, string optimization = "-O1", Action<CompilerOptions>? compile = null) =>
        CompiledProgram.Build(ExceptionRuntime.Modules(Declarations + source, optimization), new CompiledProgram.Options
        {
            Link = options => options.AddressModel = model,
            Compile = compile,
        });

    public static TheoryData<AddressModel, string> Targets() => new(
        from model in (AddressModel[])[AddressModel.Isolated, AddressModel.Host]
        from optimization in (string[])["-O0", "-O2"]
        select (model, optimization));

    /// <summary>A null pointer, as an export takes it.</summary>
    private static object NullOf(AddressModel model) => model == AddressModel.Host ? (object)(nint)0 : 0L;

    private static int[] Notes(CompiledProgram program) =>
        [.. Enumerable.Range(0, 64).Select(i => program.Call<int>("noted", i)).TakeWhile(static what => what >= 0)];

    [Theory]
    [MemberData(nameof(Targets))]
    public void AnExceptionIsCaughtByItsType(AddressModel model, string optimization)
    {
        using var program = Build(
            """
            extern "C" int caught(int kind, int value) {
              try {
                return thrower(kind, value);
              } catch (int e) {
                return 1000 + e;
              } catch (const Error &e) {
                return 2000 + e.code;
              } catch (Other e) {
                return 3000 + (int)e.code;
              } catch (...) {
                return 4000;
              }
            }
            """,
            model, optimization);

        Assert.Equal([14, 1007, 2007, 3007, 4000], Enumerable.Range(0, 5).Select(kind => program.Call<int>("caught", kind, 7)));
        Assert.Equal(0, program.Call<int>("exceptions_alive"));
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void WhatAnExceptionPassesIsCleanedUpFromTheInside(AddressModel model, string optimization)
    {
        using var program = Build(
            """
            static NOINLINE int inner(int kind) { Cleaned a(1); Cleaned b(2); int r = thrower(kind, 5); note(3); return r; }
            static NOINLINE int only_errors(int kind) { Cleaned c(4); try { return inner(kind); } catch (Error &e) { note(5); return e.code; } }
            extern "C" int outer(int kind) { Cleaned d(6); try { return only_errors(kind); } catch (int e) { note(7); return -e; } }
            """,
            model, optimization);

        Assert.Equal(-5, program.Call<int>("outer", 1));
        Assert.Equal([2, 1, 4, 7, 6], Notes(program));
        Assert.Equal(5, program.Call<int>("outer", 2));
        Assert.Equal([2, 1, 4, 7, 6, 2, 1, 5, 4, 6], Notes(program));
        Assert.Equal(10, program.Call<int>("outer", 0));
        Assert.Equal([3, 2, 1, 4, 6], Notes(program)[10..]);
        Assert.Equal(0, program.Call<int>("exceptions_alive"));
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void AnExceptionIsThrownAgainAndOutOfAHandler(AddressModel model, string optimization)
    {
        using var program = Build(
            """
            static NOINLINE void again(int value) {
              try { thrower(2, value); } catch (Error &e) { note(1); e.code++; if (value > 10) throw; throw (int)e.code * 100; }
            }
            extern "C" int nested(int value) {
              try {
                try { again(value); } catch (int e) { note(2); try { thrower(3, e); } catch (Other &o) { note(3); return (int)o.code + e; } }
              } catch (Error &e) {
                note(4);
                return e.code;
              }
              return -1;
            }
            """,
            model, optimization);

        Assert.Equal(1200, program.Call<int>("nested", 5));
        Assert.Equal(21, program.Call<int>("nested", 20));
        Assert.Equal([1, 2, 3, 1, 4], Notes(program));
        Assert.Equal(0, program.Call<int>("exceptions_alive"));
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void ASpecificationLetsItsTypesPassAndNoOthers(AddressModel model, string optimization)
    {
        using var program = Build(
            """
            static NOINLINE int listed(int kind) throw(int, Error) { return thrower(kind, 3); }
            extern "C" int passes(int kind) { try { return listed(kind); } catch (int e) { return e + 10; } catch (Error &e) { return e.code + 20; } catch (...) { return -1; } }
            """,
            model, optimization);

        Assert.Equal([6, 13, 23], Enumerable.Range(0, 3).Select(kind => program.Call<int>("passes", kind)));
        Assert.Throws<TrapException>(() => program.Call("passes", 3));
    }

    /// <summary>What a function returns in two registers (<c>ResultsInRegisters</c>) is there on the way on, and what was there before on the way to the pad.</summary>
    [Theory]
    [MemberData(nameof(Targets))]
    public void AFunctionThatThrowsReturnsTwoValues(AddressModel model, string optimization)
    {
        using var program = Build(
            """
            struct Both { const int *at; long value; };
            static const int all[] = {0, 1, 0, 2, 0, 0x100, 0};
            static NOINLINE Both next(Both from) { from.value += thrower(*from.at, 3); from.at++; return from; }
            static NOINLINE Both outer(Both from) { Cleaned c(9); return next(from); }
            extern "C" long both(int n) {
              Both now{all, 100};
              for (int i = 0; i < n; i++) {
                try { now = i & 1 ? outer(now) : next(now); }
                catch (int e) { now.at++; now.value += e * 1000; }
                catch (Error &e) { now = {now.at + 1, now.value * 2}; }
              }
              return now.value * 10 + (now.at - all);
            }
            """,
            model, optimization);

        Assert.Equal([1000, 1061, 31062, 31123, 62244, 62305, 62366, 62427], Enumerable.Range(0, 8).Select(n => program.Call<long>("both", n)));
        Assert.Equal(model == AddressModel.Host ? typeof(UInt128) : typeof(void), program.Type("F0").GetMethods().Single(static method => method.Name.Contains("next")).ReturnType);
        Assert.Equal(0, program.Call<int>("exceptions_alive"));
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void APadHasTheValuesThatWereThereWhenItsCallThrew(AddressModel model, string optimization)
    {
        // The pads of several calls are one, and each has other values for it. What is computed for the way to the pad is computed before
        // the call, wherever the compiler puts what it computes anew
        using var program = Build(
            """
            extern "C" int which(int x, int y) {
              bool a = x < y;
              int step = x * 3;
              try { thrower(x, 0); a = y > 100; step += y; thrower(y % 100, 0); step = 7; } catch (...) { return (a ? 1000 : 0) + step; }
              return step;
            }
            extern "C" long places(long at, long n, int kind) {
              char *p = (char *)at, *q = p + 8;
              long low = (int)n;
              try { thrower(kind, 1); q += 16; low = n >> 32; thrower(kind - 1, 2); q = p; } catch (...) { return (q - p) + low * 100; }
              return q - p;
            }
            static NOINLINE int loop(const int *kinds, int n) {
              int caught = 0, sum = 0;
              for (int i = 0; i < n; i++) {
                int before = sum;
                try { sum += thrower(kinds[i], i); sum += thrower(kinds[i] >> 4, i + 1); } catch (int e) { caught += e + sum - before; } catch (Error &) { sum -= 1; }
              }
              return caught * 1000 + sum;
            }
            static const int all[] = {0, 1, 0x10, 2, 0x20, 0x11, 0};
            extern "C" int looped() { return loop(all, 7); }
            extern "C" int followed(int kind, int n) {
              int sum = 0;
              try { thrower(kind, 1); } catch (...) { sum = 5; }
              for (int i = 0; i < n; i++) sum = sum * 3 + all[(sum + i) & 3];
              return sum;
            }
            """,
            model, optimization);

        Assert.Equal(1003, program.Call<int>("which", 1, 5));
        Assert.Equal(3, program.Call<int>("which", 1, 0));
        Assert.Equal(1, program.Call<int>("which", 0, 1));
        Assert.Equal(1102, program.Call<int>("which", 0, 102));
        Assert.Equal(7, program.Call<int>("which", 0, 0));

        const long Number = 0x00000003_00000005;
        Assert.Equal(508, program.Call<long>("places", 0x1000L, Number, 1));
        Assert.Equal(324, program.Call<long>("places", 0x1000L, Number, 5));
        Assert.Equal(0, program.Call<long>("places", 0x1000L, Number, 0));
        Assert.Equal(24048, program.Call<int>("looped"));
        Assert.Equal([15, 447], new[] { 0, 1 }.Select(kind => program.Call<int>("followed", kind, 4)));
        Assert.Equal(0, program.Call<int>("exceptions_alive"));
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void TheStackIsAsItWasAfterEachCatch(AddressModel model, string optimization)
    {
        // Each round leaves a function that has taken a page. Of a stack that is not given back 64 MB would be gone, and what comes
        // first in the memory with it
        using var program = Build(
            """
            static char *lowest;
            static NOINLINE void use(char *p, int kind) { if (!lowest || p < lowest) lowest = p; p[0] = 1; thrower(kind, 1); }
            static NOINLINE void deep(int kind) { char page[4096]; use(page, kind); }
            extern "C" long rounds(int n) {
              char *first = nullptr;
              for (int i = 0; i < n; i++) {
                try { deep(1 + (i & 1)); } catch (int) {} catch (Error &) {}
                if (i == 0) first = lowest;
              }
              return first - lowest;
            }
            extern "C" long dynamic(int n) {
              char *first = nullptr;
              long sum = 0;
              for (int i = 0; i < n; i++) {
                char bytes[(i & 7) * 16 + 16];
                bytes[i & 15] = (char)i;
                try { deep(1); } catch (int) { sum += bytes[i & 15]; }
                if (i == 7) first = lowest;
              }
              return (first - lowest) * 100000 + sum;
            }
            """,
            model, optimization, options => options.Atomics = false);

        Assert.Equal(0, program.Call<long>("rounds", 2000));
        Assert.Equal(Enumerable.Range(0, 100).Sum(), program.Call<long>("dynamic", 100));
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void WhatACallTakesAndGivesIsNothingToATry(AddressModel model, string optimization)
    {
        using var program = Build(
            """
            struct Large { long words[5]; }; struct Pair { double x, y; };
            static NOINLINE Large large(int kind, Large l, ...) { thrower(kind, 1); l.words[4] += l.words[0]; return l; }
            static NOINLINE Pair pair(int kind, Pair p) { thrower(kind, 2); return Pair{p.y, p.x}; }
            static NOINLINE __int128 wide(int kind, __int128 w) { thrower(kind, 3); return w * 3; }
            typedef int (*function)(int, int);
            static function volatile pointer = thrower;
            extern "C" long shapes(int kind) {
              Large l = {{1, 2, 3, 4, 5}}; Pair p = {1.5, 2.5}; __int128 w = (__int128)5 << 64;
              long result = 0;
              try { l = large(kind, l, 4, 5.0, l); result += l.words[4]; } catch (...) { result += 1000 + l.words[4]; }
              try { p = pair(kind, p); result += (long)(p.x * 10); } catch (...) { result += 2000 + (long)(p.x * 10); }
              try { w = wide(kind, w); result += (long)(w >> 64); } catch (...) { result += 4000 + (long)(w >> 64); }
              try { result += pointer(kind, 50); } catch (Error &e) { result += 8000 + e.code; }
              return result;
            }
            """,
            model, optimization);

        Assert.Equal(6 + 25 + 15 + 100, program.Call<long>("shapes", 0));
        Assert.Equal(1005 + 2015 + 4005 + 8050, program.Call<long>("shapes", 2));
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void AFunctionOfSeveralMethodsCatches(AddressModel model, string optimization)
    {
        var source = new StringBuilder("extern \"C\" long much(int kind) {\n  long sum = kind, last = 0;\n");
        for (int i = 0; i < 40; i++)
        {
            source.AppendLine($"  if (sum % {i + 3} != {i}) {{ Cleaned c({i}); try {{ sum += thrower((kind >> {i % 8 * 2}) & 3, {i}) + last; }} catch (int e) {{ last = sum; sum += e * 3; }} catch (Error &e) {{ sum -= e.code; last++; }} }}");
        }

        source.AppendLine("  return sum * 1000 + last;\n}");
        using CompiledProgram whole = Build(source.ToString(), model, optimization), divided = Build(source.ToString(), model, optimization, static options =>
        {
            options.MethodLimits.Instructions = 1500;
            options.MethodLimits.LocalReferences = 750;
            options.MethodLimits.Blocks = 300;
            options.MethodLimits.CodeSize = 6000;
            options.MethodLimits.SmallestPart = 12;
        });

        Assert.Contains(
            divided.Assembly.GetTypes().SelectMany(static type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)),
            static method => method.Name.StartsWith("much$", StringComparison.Ordinal) && method.GetMethodBody()!.ExceptionHandlingClauses.Count > 0);
        foreach (int kind in (int[])[0, 0x1B1B, 0x2222, 0x1111, 0x0300, 0x6001])
        {
            object? Of(CompiledProgram program) => Record.Exception(() => program.Call("much", kind)) is UnwindException ? "thrown" : program.Call("much", kind);
            Assert.Equal(Of(whole), Of(divided));
            Assert.Equal(Notes(whole), Notes(divided));
        }
    }

    // ---- What passes ----

    [Theory]
    [MemberData(nameof(Targets))]
    public void AnExceptionEndsWhereItLeavesTheProgram(AddressModel model, string optimization)
    {
        using var program = Build(
            """
            struct Counted { ~Counted() { note(8); } };
            extern "C" int out(int kind) { Cleaned c(1); int r = thrower(kind, 6); note(2); return r; }
            extern "C" int counted() { throw Counted(); }
            extern "C" int around(int kind) { try { return out(kind); } catch (Error &e) { return e.code; } }
            struct Large { long numbers[6]; };
            extern "C" Large large(int kind, Large l, double d) { l.numbers[5] += thrower(kind, 6) + (long)d; return l; }
            extern "C" long largest(int kind) { Large l = { { 1, 2, 3, 4, 5, 6 } }; return large(kind, l, 7.5).numbers[5]; }
            """,
            model, optimization);

        // C# has an exception that says what it was, and nothing is left of it: what was thrown is destroyed
        Assert.Contains("'5Error'", Assert.Throws<UnwindException>(() => program.Call("out", 2)).Message, StringComparison.Ordinal);
        Assert.Contains("'i'", Assert.Throws<UnwindException>(() => program.Call("out", 1)).Message, StringComparison.Ordinal);
        Assert.Equal([1, 1], Notes(program));
        var exception = Assert.Throws<UnwindException>(() => program.Call("counted"));
        Assert.Equal((0L, 0), (exception.Object, program.Call<int>("exceptions_alive")));
        Assert.Equal([1, 1, 8], Notes(program));

        // The program's own calls of the same function are not the host's, and what it takes and gives is as it was
        Assert.Equal((12, 6), (program.Call<int>("around", 0), program.Call<int>("around", 2)));
        Assert.Equal(25L, program.Call<long>("largest", 0));
        Assert.Throws<UnwindException>(() => program.Call("largest", 1));

        // (more often than the runtime has room for exceptions, and with a memory of its own the program for frames)
        for (int i = 0; i < 300; i++)
        {
            Assert.Throws<UnwindException>(() => program.Call("largest", 3));
        }

        Assert.Equal(0, program.Call<int>("exceptions_alive"));
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void WhatTheHostThrowsPassesAndNothingIsCleanedUp(AddressModel model, string optimization)
    {
        using var program = Build(
            """
            extern "C" void ask(int);
            extern "C" int asks(int what) { Cleaned c(1); try { ask(what); note(2); } catch (...) { note(3); } return what; }
            """,
            model, optimization);
        program.BindImport("env", "ask", typeof(UnwindingTests).GetMethod(nameof(Refuse), BindingFlags.NonPublic | BindingFlags.Static)!);

        Assert.Equal(0, program.Call<int>("asks", 0));
        Assert.Equal([2, 1], Notes(program));
        Assert.Equal("no", Assert.Throws<InvalidOperationException>(() => program.Call("asks", 1)).Message);
        Assert.Equal([2, 1], Notes(program));
    }

    private static void Refuse(int what)
    {
        if (what != 0)
        {
            throw new InvalidOperationException("no");
        }
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void TheExceptionOfAnotherProgramPasses(AddressModel model, string optimization)
    {
        // The same code twice in the process. The first calls the second, whose exception comes back through it: the pointer in it
        // means nothing to the first
        const string Source =
            """
            extern "C" void other(int);
            extern "C" int asks(int kind) { Cleaned c(1); try { other(kind); } catch (Error &e) { return e.code; } catch (...) { return -1; } return 0; }
            extern "C" void throws(int kind) { thrower(kind, 8); }
            """;
        using CompiledProgram first = Build(Source, model, optimization), second = Build(Source, model, optimization);
        first.BindImport("env", "other", typeof(UnwindingTests).GetMethod(nameof(CallOther), BindingFlags.NonPublic | BindingFlags.Static)!);
        try
        {
            s_called.Value = first;
            Assert.Equal(8, first.Call<int>("asks", 2));
            Assert.Equal([1], Notes(first));

            s_called.Value = second;
            Assert.Equal(0, first.Call<int>("asks", 0));
            Assert.NotEqual(0, Assert.Throws<UnwindException>(() => first.Call("asks", 2)).Object);
            Assert.Equal([1, 1], Notes(first));
            Assert.Equal((0, 1), (first.Call<int>("exceptions_alive"), second.Call<int>("exceptions_alive")));

            // So does one that has left the first by an export on its way to C#: it has ended there
            s_called.Value = first;
            s_callsExport.Value = true;
            Assert.Equal(0, Assert.Throws<UnwindException>(() => first.Call("asks", 2)).Object);
            Assert.Equal([1, 1], Notes(first));
        }
        finally
        {
            (s_called.Value, s_callsExport.Value) = (null, false);
        }
    }

    private static readonly ThreadLocal<CompiledProgram?> s_called = new();
    private static readonly ThreadLocal<bool> s_callsExport = new();

    /// <summary>
    /// Calls <c>throws</c> of a program, the function itself unless its export is asked for: a host has that where a program gives it
    /// a pointer to the function.
    /// </summary>
    private static void CallOther(int kind)
    {
        var program = s_called.Value!;
        if (s_callsExport.Value)
        {
            program.Call("throws", kind);
            return;
        }

        var method = program.Assembly.GetTypes().Where(static type => type.Name != "Exports")
            .Select(static type => type.GetMethod("throws", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)).Single(static method => method is not null)!;
        method.Invoke(null, BindingFlags.DoNotWrapExceptions, null, program.State is { } state ? [kind, state] : [kind], null);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void AnExceptionPassesFunctionsOfCAndThoseWithACleanupOfTheirOwn(AddressModel model, string optimization)
    {
        const string C =
            """
            extern void note_of_c(int);
            static void done(int *what) { note_of_c(*what); }
            __attribute__((noinline)) int each(int (*f)(int), int n) { __attribute__((cleanup(done))) int mine = 40 + n; return f(n) + mine; }
            """;
        using var program = CompiledProgram.Build(
            [
                .. ExceptionRuntime.Modules(
                    Declarations +
                    """
                    extern "C" int each(int (*)(int), int);
                    extern "C" void note_of_c(int what) { note(what); }
                    static int calls(int n) { return n == 3 ? thrower(1, 9) : n; }
                    extern "C" int through(int n) { try { return each(calls, n); } catch (int e) { return -e; } }
                    """,
                    optimization),
                Clang.CompileToModule(C, Clang.TripleAArch64, [optimization, "-fexceptions"]),
            ],
            new CompiledProgram.Options { Link = options => options.AddressModel = model });

        // (a pad that only cleans up asks no personality: C's own, __gcc_personality_v0, is defined nowhere)
        Assert.Equal(46, program.Call<int>("through", 2) + 2);
        Assert.Equal(-9, program.Call<int>("through", 3));
        Assert.Equal([42, 43], Notes(program));
    }

    // ---- Together with setjmp ----

    [Theory]
    [MemberData(nameof(Targets))]
    public void AFunctionThatIsGoneBackToCatchesToo(AddressModel model, string optimization)
    {
        using var program = Build(
            """
            struct jump_buffer { long long words[8]; };
            extern "C" __attribute__((returns_twice)) int setjmp(jump_buffer *);
            extern "C" __attribute__((noreturn)) void longjmp(jump_buffer *, int);
            static jump_buffer buffer;
            static NOINLINE void jump(int value) { Cleaned passed(1); longjmp(&buffer, value); }
            static NOINLINE void between(int value) { Cleaned passed(2); try { jump(value); } catch (...) { note(3); } }
            extern "C" int both(int kind) {
              Cleaned own(4);
              volatile int rounds = 0;
              try {
                int came = setjmp(&buffer);
                rounds = rounds + 1;
                if (came < 3) between(came + 1);
                thrower(kind, came);
              } catch (int e) {
                return e * 100 + rounds;
              }
              return rounds;
            }
            """,
            model, optimization);

        // A jump calls no destructor on its way, as it does nowhere
        Assert.Equal(4, program.Call<int>("both", 0));
        Assert.Equal([4], Notes(program));
        Assert.Equal(304, program.Call<int>("both", 1));
        Assert.Equal([4, 4], Notes(program));
        Assert.Throws<UnwindException>(() => program.Call("both", 2));
        Assert.Equal([4, 4, 4], Notes(program));
    }

    [Fact]
    public void ASetjmpThatIsFoundBehindAPointerNeedsNoTry()
    {
        // (what the variable holds, and that it is no other function, is known when the program is linked)
        using var program = CompiledProgram.Build(
            [
                ModuleLoader.Load(Encoding.UTF8.GetBytes(
                    """
                    target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                    target triple = "aarch64-unknown-linux-musl"
                    @set = internal global ptr @setjmp
                    @buffer = internal global [32 x i64] zeroinitializer
                    declare i32 @setjmp(ptr) returns_twice
                    declare void @longjmp(ptr, i32) noreturn
                    declare void @seen(i32)
                    declare i32 @personality(...)
                    define i32 @both(i32 %a) personality ptr @personality {
                      %f = load ptr, ptr @set
                      %r = invoke i32 %f(ptr @buffer) returns_twice to label %normal unwind label %pad
                    normal:
                      %is.first = icmp eq i32 %r, 0
                      br i1 %is.first, label %first, label %second
                    first:
                      invoke void @longjmp(ptr @buffer, i32 %a) to label %second unwind label %pad
                    second:
                      ret i32 %r
                    pad:
                      %p = phi i32 [ 1, %0 ], [ 2, %first ]
                      %l = landingpad { ptr, i32 } cleanup
                      resume { ptr, i32 } %l
                    }
                    """), "pointer.ll"),
            ],
            new CompiledProgram.Options());
        Assert.Equal(7, program.Call<int>("both", 7));
    }

    // ---- What gets out of the program ----

    /// <summary>What a program of the tests ends by, which says what was thrown.</summary>
    private const string Terminate =
        """
        namespace std { [[noreturn]] void terminate() noexcept { note(90); try { throw; } catch (int e) { note(e); } catch (...) { note(91); } __builtin_trap(); } }

        """;

    [Theory]
    [MemberData(nameof(Targets))]
    public void WhatNothingCatchesEndsTheProgramWhereItBegan(AddressModel model, string optimization)
    {
        // (the frames that an exception has passed are cleaned up by then, which natively they are not: C++ leaves it open)
        string source = Terminate +
            """
            static int kind;
            extern "C" void choose(int k) { kind = k; }
            extern "C" NOINLINE void START(void *) { Cleaned c(1); note(thrower(kind, 7)); }
            extern "C" int around(int k) { kind = k; try { START(0); } catch (int e) { return e; } return 5; }
            """;
        foreach (string start in (string[])["_start_c", "_initialize"])
        {
            using var program = Build(source.Replace("START", start), model, optimization);
            program.Call(start, NullOf(model));
            Assert.Equal([14, 1], Notes(program));
            program.Call("choose", 1);
            Assert.Throws<TrapException>(() => program.Call(start, NullOf(model)));
            Assert.Equal([14, 1, 1, 90, 7], Notes(program));

            // The program's own calls of it are calls as any
            Assert.Equal((5, 7), (program.Call<int>("around", 0), program.Call<int>("around", 1)));
        }
    }

    [Theory]
    [InlineData("-O0")]
    [InlineData("-O2")]
    public unsafe void AFunctionThatTheHostIsGivenEndsTheProgramWhereTheHostCallsIt(string optimization)
    {
        using var program = Build(
            Terminate +
            """
            long method_of(void (*function)(void *)) __asm__("rilica.method.address");
            static NOINLINE void body(void *kind) { Cleaned c(1); note(thrower(*(int *)kind, 7)); }
            extern "C" long method() { return method_of(body); }
            extern "C" int around(int kind) { try { body(&kind); } catch (int e) { return e; } return 5; }
            """,
            AddressModel.Host, optimization);
        var method = (delegate*<long, void>)program.Call<long>("method");
        int* kinds = stackalloc int[] { 0, 1 };
        long nothing = (long)&kinds[0], number = (long)&kinds[1];
        method(nothing);
        Assert.Equal([14, 1], Notes(program));
        Assert.Equal((5, 7), (program.Call<int>("around", 0), program.Call<int>("around", 1)));
        Assert.Equal([14, 1, 14, 1, 1], Notes(program));
        Assert.Throws<TrapException>(() => method(number));
        Assert.Equal([14, 1, 14, 1, 1, 1, 90, 7], Notes(program));
    }

    [Theory]
    [InlineData("-O0")]
    [InlineData("-O2")]
    public void ThePointerToAnExportIsTheOneThatTheProgramHas(string optimization)
    {
        using var program = Build(
            """
            typedef int function(int);
            extern "C" int fail(int value) { Cleaned c(1); return thrower(value > 9, value); }
            extern "C" int fail_too(int value) { Cleaned c(2); return thrower(value > 9 ? 2 : 0, value); }
            extern "C" function *address() { return fail; }
            extern "C" int apply(function *f, int value) { try { return f(value); } catch (int e) { return 1000 + e; } catch (const Error &e) { return 2000 + e.code; } }
            """,
            AddressModel.Host, optimization);
        var user = program.LoadUser(
            """
            using Rilica.Test.Program;
            public static unsafe class User
            {
                public static string Everything()
                {
                    void* fail = FunctionPointers.fail(), other = FunctionPointers.fail_too();
                    return $"{fail == Exports.address()} {Exports.apply(fail, 4)} {Exports.apply(fail, 40)} {Exports.apply(other, 5)} {Exports.apply(other, 50)}";
                }

                public static int Export() => Exports.fail(11);
            }
            """);
        Assert.Equal("True 8 1040 10 2050", user.GetType("User")!.GetMethod("Everything")!.Invoke(null, null));
        Assert.Equal([1, 1, 2, 2], Notes(program));

        // What the export itself lets out is as before one of .NET's, with nothing left of the program's
        var thrown = Assert.Throws<TargetInvocationException>(() => user.GetType("User")!.GetMethod("Export")!.Invoke(null, null));
        Assert.Equal(0L, Assert.IsType<UnwindException>(thrown.InnerException).Object);
        Assert.Equal(0, program.Call<int>("exceptions_alive"));
    }

    [Theory]
    [InlineData("void _ZSt9terminatev(void) { note(1); }", 0)]
    [InlineData("void *__cxa_begin_catch(void *e) { note(2); return e; }", 0)]
    [InlineData("void *__cxa_begin_catch(void *e) { note(3); return e; } void _ZSt9terminatev(void) { note(4); }", 34)]
    [InlineData("void abort(void) { note(5); }", 5)]
    [InlineData("void *__cxa_begin_catch(void *e) { note(6); return e; } void _ZSt9terminatev(void) { note(7); } void abort(void) { note(8); }", 678)]
    [InlineData("", 0)]
    public void AProgramThatNothingOfItsOwnEndsTraps(string ends, int noted)
    {
        // Without C++'s runtime it is what C ends by, and nothing that returns has it go on
        using var program = CompiledProgram.Build(
            """
            struct unwind { unsigned long class, words[3]; };
            extern int _Unwind_RaiseException(struct unwind *);
            static int notes;
            static void note(int what) { notes = notes * 10 + what; }
            int noted(void) { return notes; }
            void _start_c(void *unused) { static struct unwind exception; _Unwind_RaiseException(&exception); note(9); }

            """ + ends,
            new CompiledProgram.Options { Triple = Clang.TripleAArch64 });

        Assert.Throws<TrapException>(() => program.Call("_start_c", 0L));
        Assert.Equal(noted, program.Call<int>("noted"));
    }

    [Theory]
    [InlineData(AddressModel.Isolated)]
    [InlineData(AddressModel.Host)]
    public void WhatIsNotOfTheProgramGoesOnToTheHost(AddressModel model)
    {
        // (a host ends a program by an exception of its own, which is to get there)
        using var program = Build(
            Terminate +
            """
            extern "C" void other(int);
            extern "C" void ask(int);
            static int what;
            extern "C" void choose(int w) { what = w; }
            extern "C" NOINLINE void _start_c(void *) { Cleaned c(1); ask(what & 1); other(what); }
            extern "C" void throws(int kind) { thrower(kind >> 1, 8); }
            """,
            model);
        using var second = Build("""extern "C" void throws(int kind) { thrower(kind >> 1, 8); }""", model);
        program.BindImport("env", "ask", typeof(UnwindingTests).GetMethod(nameof(Refuse), BindingFlags.NonPublic | BindingFlags.Static)!);
        program.BindImport("env", "other", typeof(UnwindingTests).GetMethod(nameof(CallOther), BindingFlags.NonPublic | BindingFlags.Static)!);
        try
        {
            void Start(int what)
            {
                program.Call("choose", what);
                program.Call("_start_c", NullOf(model));
            }

            s_called.Value = second;
            Assert.Throws<InvalidOperationException>(() => Start(1));
            Assert.Throws<UnwindException>(() => Start(2));
            Assert.Empty(Notes(program));

            s_called.Value = program;
            Assert.Throws<TrapException>(() => Start(2));
            Assert.Equal([1, 90, 8], Notes(program));
        }
        finally
        {
            (s_called.Value, s_callsExport.Value) = (null, false);
        }
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("void *__cxa_begin_catch(void *e) { note(2); return e; }", 1)]
    [InlineData("void *__cxa_begin_catch(void *e) { note(3); return e; } void __cxa_end_catch(void) { note(4); }", 34)]
    public void AnExceptionOfAnotherLanguageIsDeletedByItsOwnRuntime(string others, int noted)
    {
        using var program = CompiledProgram.Build(
            """
            struct unwind { unsigned long class; void (*cleanup)(int, struct unwind *); unsigned long words[2]; };
            extern int _Unwind_RaiseException(struct unwind *);
            static int notes;
            static void note(int what) { notes = notes * 10 + what; }
            static void delete(int reason, struct unwind *exception) { note(reason); }
            int noted(void) { return notes; }
            void raise(int has_cleanup) { static struct unwind exception; exception.cleanup = has_cleanup ? delete : 0; _Unwind_RaiseException(&exception); note(9); }

            """ + others,
            new CompiledProgram.Options { Triple = Clang.TripleAArch64 });

        var exception = Assert.Throws<UnwindException>(() => program.Call("raise", 1));
        Assert.Equal((0L, noted), (exception.Object, program.Call<int>("noted")));
        Assert.DoesNotContain("type", exception.Message, StringComparison.Ordinal);
        Assert.Throws<UnwindException>(() => program.Call("raise", 0));
    }

    // ---- Assemblies ----

    [Fact]
    public void AProgramWithItsRuntimeInItselfCatches()
    {
        // (the type that is caught is named in a table beside the code, which is another in the one assembly)
        using var program = Build(
            """
            extern "C" int caught(int kind) { Cleaned c(1); try { return thrower(kind, 7); } catch (int e) { return 100 + e; } catch (Error &e) { return 200 + e.code; } }
            """,
            AddressModel.Host, "-O1", static options =>
            {
                options.StaticLink = true;
                options.References.Add(ReferenceAssembly.Read(File.ReadAllBytes(typeof(LinearMemory).Assembly.Location), "Rilica.Runtime.dll"));
            });

        Assert.DoesNotContain(program.Assembly.GetReferencedAssemblies(), static reference => reference.Name == "Rilica.Runtime");
        Assert.Equal([14, 107, 207], Enumerable.Range(0, 3).Select(kind => program.Call<int>("caught", kind)));
        Assert.Equal("Rilica.Runtime.UnwindException", Assert.ThrowsAny<Exception>(() => program.Call("caught", 3)).GetType().FullName);
    }
}
