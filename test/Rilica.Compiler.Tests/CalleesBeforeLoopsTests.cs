using System.Reflection.Emit;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.Runtime;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// A function that a loop calls through a pointer that stays the same is looked up once, before the loop
/// (<c>CalleesBeforeLoops</c>), and a pointer that is of no such function is told by the call and not by the lookup.
/// </summary>
public unsafe class CalleesBeforeLoopsTests
{
    private const string Header = """
        target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
        target triple = "aarch64-unknown-linux-musl"

        """;

    /// <summary>Functions of two types, and what gives a pointer to each.</summary>
    private const string Functions = """
        define i32 @twice(i32 %x) noinline {
          %r = shl i32 %x, 1
          ret i32 %r
        }
        define i32 @next(i32 %x) noinline {
          %r = add i32 %x, 1
          ret i32 %r
        }
        define i64 @wide(i64 %x) noinline {
          %r = add i64 %x, 100
          ret i64 %r
        }
        @functions = internal constant [3 x ptr] [ptr @twice, ptr @next, ptr @wide], align 8
        define ptr @pointer(i64 %i) {
          %at = getelementptr inbounds ptr, ptr @functions, i64 %i
          %p = load ptr, ptr %at, align 8
          ret ptr %p
        }

        """;

    /// <summary><c>for (i = 0; i &lt; count; i++) { *turns = i + 1; if (i >= from) x = f(x); }</c></summary>
    private const string Loop = """
        define i32 @run(ptr %f, i32 %start, i32 %count, i32 %from, ptr %turns) {
          %any = icmp sgt i32 %count, 0
          br i1 %any, label %loop, label %end
        loop:
          %i = phi i32 [ 0, %0 ], [ %i1, %last ]
          %x = phi i32 [ %start, %0 ], [ %x1, %last ]
          %i1 = add i32 %i, 1
          store i32 %i1, ptr %turns, align 4
          %calls = icmp sge i32 %i, %from
          br i1 %calls, label %call, label %last
        call:
          %y = call i32 %f(i32 %x)
          br label %last
        last:
          %x1 = phi i32 [ %x, %loop ], [ %y, %call ]
          %more = icmp slt i32 %i1, %count
          br i1 %more, label %loop, label %end
        end:
          %r = phi i32 [ %start, %0 ], [ %x1, %last ]
          ret i32 %r
        }
        """;

    private static CompiledProgram Build(string source, AddressModel model = AddressModel.Host) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes(Header + Functions + source), "test.ll")],
        new CompiledProgram.Options { Link = options => options.AddressModel = model });

    private static nint Pointer(CompiledProgram program, int function) => program.Call<nint>("pointer", (long)function);

    /// <summary>How many lookups <c>run</c> has, and how many calls through a pointer that look up for themselves (they compare a type).</summary>
    private static (int Lookups, int Calls, int OfTheirOwn) CodeOf(CompiledProgram program)
    {
        var code = MethodCode.Of(program, "run");
        return (MethodCode.CallsOf(program, "run").Count(static name => name == nameof(Ops.CalleeOf)), code.CountOf(OpCodes.Calli), code.CountOf(OpCodes.Ldind_I4));
    }

    [Fact]
    public void ALoopCallsWhatWasLookedUpBeforeIt()
    {
        using var program = Build(Loop);
        Assert.Equal((1, 1, 0), CodeOf(program));
        int turns = 0;
        Assert.Equal(3 << 10, program.Call<int>("run", Pointer(program, 0), 3, 10, 0, (nint)(&turns)));
        Assert.Equal(13, program.Call<int>("run", Pointer(program, 1), 3, 10, 0, (nint)(&turns)));
        Assert.Equal(8, program.Call<int>("run", Pointer(program, 1), 3, 10, 5, (nint)(&turns)));
        Assert.Equal(10, turns);
    }

    /// <summary>With the words of a call that looks up for itself, and after all that comes before the call.</summary>
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(-4096L)]
    [InlineData(long.MinValue >> 1)]
    [InlineData(1L << 20)]
    [InlineData(0x7FFF_1234_5678L)]
    [InlineData(null)]
    public void APointerThatIsOfNoSuchFunctionIsToldByTheCall(long? number)
    {
        using var program = Build(Loop + """

            define i32 @once(ptr %f, i32 %x) {
              %r = call i32 %f(i32 %x)
              ret i32 %r
            }
            """);
        Assert.Equal(1, MethodCode.Of(program, "once").CountOf(OpCodes.Ldind_I4));

        // (null: a function of another type)
        nint pointer = number is { } n ? (nint)n : Pointer(program, 2);
        string expected = Assert.Throws<TrapException>(() => program.Call<int>("once", pointer, 1)).Message;
        int turns = 0;
        nint at = (nint)(&turns);
        Assert.Equal(expected, Assert.Throws<TrapException>(() => program.Call<int>("run", pointer, 1, 10, 4, at)).Message);
        Assert.Equal(5, turns);

        // A loop without a turn, and one that does not come to the call
        turns = 0;
        Assert.Equal(1, program.Call<int>("run", pointer, 1, 0, 0, at));
        Assert.Equal(0, turns);
        Assert.Equal(1, program.Call<int>("run", pointer, 1, 10, 10, at));
        Assert.Equal(10, turns);
    }

    /// <summary>A pointer from outside of both loops is looked up before the outer one, one that the outer loop loads in that.</summary>
    [Theory]
    [InlineData("%f")]
    [InlineData("%g")]
    public void TheOutermostLoopThatThePointerComesFromOutsideOf(string callee)
    {
        using var program = Build($$"""
            define i32 @run(ptr %f, ptr %others, i32 %start) {
              br label %outer
            outer:
              %j = phi i64 [ 0, %0 ], [ %j1, %rest ]
              %x = phi i32 [ %start, %0 ], [ %y, %rest ]
              %at = getelementptr inbounds ptr, ptr %others, i64 %j
              %g = load ptr, ptr %at, align 8
              br label %inner
            inner:
              %i = phi i32 [ 0, %outer ], [ %i1, %inner ]
              %z = phi i32 [ %x, %outer ], [ %y, %inner ]
              %y = call i32 {{callee}}(i32 %z)
              %i1 = add i32 %i, 1
              %more = icmp slt i32 %i1, 3
              br i1 %more, label %inner, label %rest
            rest:
              %j1 = add i64 %j, 1
              %again = icmp slt i64 %j1, 2
              br i1 %again, label %outer, label %end
            end:
              ret i32 %y
            }
            """);
        Assert.Equal((1, 1, 0), CodeOf(program));
        var code = MethodCode.Of(program, "run");
        int load = Array.IndexOf(code, OpCodes.Ldind_I8), lookup = Array.IndexOf(code, OpCodes.Call);
        Assert.Equal(callee == "%g", load >= 0 && load < lookup);
        nint* others = stackalloc nint[] { Pointer(program, 0), Pointer(program, 1) };
        Assert.Equal(callee == "%f" ? 11 : 43, program.Call<int>("run", Pointer(program, 1), (nint)others, 5));
    }

    [Fact]
    public void APointerIsLookedUpOnceForEachTypeThatItIsCalledWith()
    {
        using var program = Build("""
            define i64 @run(ptr %f, i1 %isWide, i32 %count) {
              br label %loop
            loop:
              %i = phi i32 [ 0, %0 ], [ %i1, %last ]
              %sum = phi i64 [ 0, %0 ], [ %sum1, %last ]
              br i1 %isWide, label %wide, label %narrow
            wide:
              %a = call i64 %f(i64 %sum)
              br label %last
            narrow:
              %n = trunc i64 %sum to i32
              %b = call i32 %f(i32 %n)
              %c = call i32 %f(i32 %b)
              %d = zext i32 %c to i64
              br label %last
            last:
              %sum1 = phi i64 [ %a, %wide ], [ %d, %narrow ]
              %i1 = add i32 %i, 1
              %more = icmp slt i32 %i1, %count
              br i1 %more, label %loop, label %end
            end:
              ret i64 %sum1
            }
            """);
        Assert.Equal((2, 3, 0), CodeOf(program));
        Assert.Equal(300, program.Call<long>("run", Pointer(program, 2), 1, 3));
        Assert.Equal(6, program.Call<long>("run", Pointer(program, 1), 0, 3));
    }

    /// <summary>A pointer that is another at each turn, and a call that is in no loop.</summary>
    [Theory]
    [InlineData("""
        define i32 @run(ptr %pointers, i32 %x) {
          br label %loop
        loop:
          %i = phi i64 [ 0, %0 ], [ %i1, %loop ]
          %y = phi i32 [ %x, %0 ], [ %z, %loop ]
          %at = getelementptr inbounds ptr, ptr %pointers, i64 %i
          %f = load ptr, ptr %at, align 8
          %z = call i32 %f(i32 %y)
          %i1 = add i64 %i, 1
          %more = icmp slt i64 %i1, 2
          br i1 %more, label %loop, label %end
        end:
          ret i32 %z
        }
        """)]
    [InlineData("""
        define i32 @run(ptr %pointers, i32 %x) {
          %first = load ptr, ptr %pointers, align 8
          %at = getelementptr inbounds ptr, ptr %pointers, i64 1
          %second = load ptr, ptr %at, align 8
          br label %loop
        loop:
          %f = phi ptr [ %first, %0 ], [ %second, %loop ]
          %y = phi i32 [ %x, %0 ], [ %z, %loop ]
          %z = call i32 %f(i32 %y)
          %more = icmp eq ptr %f, %first
          br i1 %more, label %loop, label %end
        end:
          ret i32 %z
        }
        """)]
    [InlineData("""
        define i32 @run(ptr %pointers, i32 %x) {
          %first = load ptr, ptr %pointers, align 8
          %y = call i32 %first(i32 %x)
          br label %loop
        loop:
          %i = phi i64 [ 0, %0 ], [ %i1, %loop ]
          %i1 = add i64 %i, 1
          %more = icmp slt i64 %i1, 1
          br i1 %more, label %loop, label %end
        end:
          %at = getelementptr inbounds ptr, ptr %pointers, i64 %i1
          %second = load ptr, ptr %at, align 8
          %z = call i32 %second(i32 %y)
          ret i32 %z
        }
        """)]
    public void OtherCallsLookUpForThemselves(string source)
    {
        using var program = Build(source);
        var (lookups, calls, own) = CodeOf(program);
        Assert.Equal((0, calls), (lookups, own));
        nint* pointers = stackalloc nint[] { Pointer(program, 0), Pointer(program, 1) };
        Assert.Equal(43, program.Call<int>("run", (nint)pointers, 21));
    }

    /// <summary>A variable that holds one of two functions (<c>KnownPointers</c>): the call compares, and nothing is looked up.</summary>
    [Fact]
    public void APointerThatIsOneOfTwoFunctionsIsNotLookedUp()
    {
        using var program = Build("""
            @chosen = internal global ptr @twice, align 8
            define void @choose() {
              store ptr @next, ptr @chosen, align 8
              ret void
            }
            define i32 @run(i32 %x) {
              %f = load ptr, ptr @chosen, align 8
              br label %loop
            loop:
              %i = phi i32 [ 0, %0 ], [ %i1, %loop ]
              %y = phi i32 [ %x, %0 ], [ %z, %loop ]
              %z = call i32 %f(i32 %y)
              %i1 = add i32 %i, 1
              %more = icmp slt i32 %i1, 3
              br i1 %more, label %loop, label %end
            end:
              ret i32 %z
            }
            """);
        Assert.Equal((0, 0, 0), CodeOf(program));
        Assert.Equal(40, program.Call<int>("run", 5));
        program.Call("choose");
        Assert.Equal(8, program.Call<int>("run", 5));
    }

    [Fact]
    public void WithAMemoryOfItsOwnTheCallLooksUp()
    {
        using var program = Build(Loop, AddressModel.Isolated);
        var (lookups, calls, own) = CodeOf(program);
        Assert.Equal((0, 1, 1), (lookups, calls, own));
    }

    /// <summary>A structure as argument and result, arguments that are not fixed, a loop around <c>setjmp</c>, and functions of C#.</summary>
    [Theory]
    [InlineData("-O1")]
    [InlineData("-O2")]
    public void OfC(string level)
    {
        using var program = CompiledProgram.Build(
            """
            struct large { long a[5]; };
            typedef struct large (*step)(struct large, int);
            static struct large rotate(struct large x, int by) { struct large r; for (int i = 0; i < 5; i++) r.a[(i + by) % 5] = x.a[i] + i; return r; }
            step rotation(void) { return rotate; }
            long turned(step f, int count) { struct large x = {{ 1, 2, 3, 4, 5 }}; for (int i = 0; i < count; i++) x = f(x, i); return x.a[0] * 10000 + x.a[1] * 1000 + x.a[2] * 100 + x.a[3] * 10 + x.a[4]; }

            static int sum(int count, ...) { __builtin_va_list l; __builtin_va_start(l, count); int r = 0; while (count--) r += __builtin_va_arg(l, int); __builtin_va_end(l); return r; }
            void *summing(void) { return sum; }
            int summed(int (*f)(int, ...), int count) { int r = 0; for (int i = 0; i < count; i++) r += f(3, i, r, 1); return r; }

            // (as qsort, but by insertion)
            void sort(int *values, long count, int (*compare)(const void *, const void *))
            {
                for (long i = 1; i < count; i++)
                    for (long j = i; j > 0 && compare(values + j - 1, values + j) > 0; j--) { int t = values[j]; values[j] = values[j - 1]; values[j - 1] = t; }
            }
            """,
            new CompiledProgram.Options { ClangOptions = [level], Triple = Clang.TripleAArch64, Link = static options => options.AddressModel = AddressModel.Host });
        foreach (string function in (string[])["turned", "summed", "sort"])
        {
            Assert.Contains(nameof(Ops.CalleeOf), MethodCode.CallsOf(program, function));
        }

        var user = program.LoadUser(
            """
            using Rilica.Test.Program;
            public static unsafe class User
            {
                static int Down(void* a, void* b) => *(int*)b - *(int*)a;
                public static string Everything()
                {
                    int* values = stackalloc int[] { 3, 1, 4, 1, 5, 9, 2, 6 };
                    Exports.sort(values, 8, Callbacks.Create(&Down));
                    return $"{string.Join("", new System.ReadOnlySpan<int>(values, 8).ToArray())} {Exports.turned(Exports.rotation(), 3)} {Exports.summed((void*)Exports.summing(), 4)}";
                }
            }
            """);
        Assert.Equal("96543211 115326 26", (string)user.GetType("User", throwOnError: true)!.GetMethod("Everything")!.Invoke(null, null)!);
    }
}
