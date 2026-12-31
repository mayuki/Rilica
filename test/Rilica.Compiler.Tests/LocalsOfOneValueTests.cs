using System.Reflection;
using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// With addresses of the host each value that is held in a local has one of its own, which the JIT stores to the stack once if
/// it has no register for it. Values share locals where that many keep the JIT from inlining: a method with more than it takes
/// into account, and a function that it would inline if it had few. A program with a memory of its own is compiled as before.
/// </summary>
public class LocalsOfOneValueTests
{
    /// <summary>A function that computes a value from the last one, so many times: each is needed twice, and by the next one alone.</summary>
    private static string Chain(string name, int length, string attributes = "")
    {
        var text = new StringBuilder($"define i64 @{name}(i64 %v0, i64 %b) {attributes} {{\n");
        for (int i = 1; i <= length; i++)
        {
            // (both halves of the rotation read the value)
            text.Append($"  %h{i} = shl i64 %v{i - 1}, 7\n  %l{i} = lshr i64 %v{i - 1}, 57\n  %r{i} = or i64 %h{i}, %l{i}\n  %v{i} = add i64 %r{i}, %b\n");
        }

        return text.Append($"  %end = mul i64 %v{length}, %v{length}\n  ret i64 %end\n}}\n").ToString();
    }

    private static long ChainOf(int length, long a, long b)
    {
        for (int i = 0; i < length; i++)
        {
            a = unchecked((long)ulong.RotateLeft((ulong)a, 7) + b);
        }

        return unchecked(a * a);
    }

    private static CompiledProgram Build(string functions, AddressModel model = AddressModel.Host, Action<CompilerOptions>? compile = null, params string[] exports) =>
        CompiledProgram.Build(
            [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
                target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
                target triple = "aarch64-unknown-linux-musl"

                """ + functions), "locals.ll")],
            new CompiledProgram.Options
            {
                Link = options =>
                {
                    options.AddressModel = model;
                    options.ExportAllFunctions = exports.Length == 0;
                    options.Exports.AddRange(exports);
                },
                Compile = compile,
            });

    private static MethodInfo Method(CompiledProgram program, string function) => program.Type("F0").GetMethod(function)!;

    private static int Locals(CompiledProgram program, string function) => Method(program, function).GetMethodBody()!.LocalVariables.Count;

    private static bool IsInlined(CompiledProgram program, string function) =>
        Method(program, function).MethodImplementationFlags.HasFlag(MethodImplAttributes.AggressiveInlining);

    [Theory]
    [InlineData(AddressModel.Host, 50)]
    [InlineData(AddressModel.Isolated, 1)]
    public void AValueHasItsOwnLocalWithAddressesOfTheHost(AddressModel model, int locals)
    {
        using var program = Build(Chain("chain", 50), model);
        Assert.InRange(Locals(program, "chain"), locals, locals + 2);
        Assert.Equal(ChainOf(50, 12345, 678), program.Call<long>("chain", 12345L, 678L));
    }

    [Fact]
    public void AVariableStaysOneLocal()
    {
        // The phi and the value that it takes are the variable of the source: one local as before, whatever else has its own
        using var program = Build("""
            define i64 @loop(i64 %n) {
            entry:
              br label %loop
            loop:
              %i = phi i64 [ 0, %entry ], [ %next, %loop ]
              %sum = phi i64 [ 0, %entry ], [ %more, %loop ]
              %more = add i64 %sum, %i
              %next = add i64 %i, 1
              %again = icmp ult i64 %next, %n
              br i1 %again, label %loop, label %done
            done:
              ret i64 %more
            }
            """);
        Assert.Equal(2, Locals(program, "loop"));
        Assert.Equal(4950, program.Call<long>("loop", 100L));
    }

    [Fact]
    public void MoreValuesThanTheJitTakesIntoAccountShareLocals()
    {
        using var program = Build(Chain("few", 780) + Chain("many", 810));
        Assert.InRange(Locals(program, "few"), 780, 782);
        Assert.InRange(Locals(program, "many"), 1, 3);
        Assert.Equal(ChainOf(780, 3, 5), program.Call<long>("few", 3L, 5L));
        Assert.Equal(ChainOf(810, 3, 5), program.Call<long>("many", 3L, 5L));
    }

    private const string Callers = """
        define i64 @first(i64 %a) {
          %x = call i64 @once(i64 %a, i64 1)
          %y = call i64 @twice(i64 %x, i64 2)
          %z = call i64 @twice(i64 %y, i64 3)
          %u = call i64 @never(i64 %z, i64 4)
          %v = call i64 @pointed(i64 %u, i64 5)
          %w = call i64 @other(i64 %v, i64 6)
          ret i64 %w
        }
        @pointer = global ptr @pointed
        @other = internal alias i64 (i64, i64), ptr @named
        define ptr @what() {
          %p = load volatile ptr, ptr @pointer
          ret ptr %p
        }

        """;

    [Fact]
    public void AFunctionThatIsInlinedForItsFewLocalsKeepsThemFew()
    {
        // The JIT inlines no method of more than 32 locals. What it would not inline for another reason has each value's own
        string functions = Callers + Chain("once", 40) + Chain("twice", 40) + Chain("never", 40, "noinline") + Chain("pointed", 40) + Chain("named", 40);
        long expected = 77;
        for (int b = 1; b <= 6; b++)
        {
            expected = ChainOf(40, expected, b);
        }

        using var program = Build(functions, exports: ["first", "what"]);
        Assert.InRange(Locals(program, "once"), 1, 3);
        Assert.True(IsInlined(program, "once"));
        Assert.InRange(Locals(program, "named"), 1, 3);
        Assert.True(IsInlined(program, "named"));
        foreach (string function in (string[])["twice", "never", "pointed"])
        {
            Assert.InRange(Locals(program, function), 40, 42);
            Assert.False(IsInlined(program, function));
        }

        Assert.Equal(expected, program.Call<long>("first", 77L));

        // Nothing is inlined by the plan: nothing to keep few locals for
        using var plain = Build(functions, compile: static options => options.Inlining.Enabled = false, exports: ["first", "what"]);
        Assert.InRange(Locals(plain, "once"), 40, 42);
        Assert.Equal(expected, plain.Call<long>("first", 77L));
    }

    /// <summary>A function that squares a value so many times: four bytes of CIL for each if they share a local, and seven if they do not.</summary>
    private static string Squares(string name, int length)
    {
        var text = new StringBuilder($"define i64 @{name}(i64 %v0) {{\n");
        for (int i = 1; i <= length; i++)
        {
            text.Append($"  %v{i} = mul i64 %v{i - 1}, %v{i - 1}\n");
        }

        return text.Append($"  ret i64 %v{length}\n}}\n").ToString();
    }

    [Theory]
    [InlineData(180, true)]
    [InlineData(260, false)]
    public void AFunctionThatIsInlinedOnlyWithTheShorterCodeOfFewLocalsHasFew(int length, bool isInlined)
    {
        // It is more than the 1,000 bytes that are inlined where the one call is, and with locals that are shared it may be less
        using var program = Build(Squares("squares", length) + """
            define i64 @caller(i64 %a) {
              %x = call i64 @squares(i64 %a)
              %y = add i64 %x, 1
              ret i64 %y
            }
            """, exports: ["caller"]);
        Assert.Equal(isInlined, IsInlined(program, "squares"));
        Assert.InRange(Locals(program, "squares"), isInlined ? 1 : length - 1, isInlined ? 2 : length);
        long expected = 3;
        for (int i = 0; i < length; i++)
        {
            expected = unchecked(expected * expected);
        }

        Assert.Equal(unchecked(expected + 1), program.Call<long>("caller", 3L));
    }

    [Fact]
    public void AFunctionThatATailCallCallsHasThemWhereverItIs()
    {
        // The JIT does not inline it there, so few locals gain nothing, whether it is compiled before its caller or after it
        const string Caller = """
            define i64 @caller(i64 %a, i64 %b) {
              %x = musttail call i64 @callee(i64 %a, i64 %b)
              ret i64 %x
            }

            """;
        foreach (string functions in (string[])[Caller + Chain("callee", 40), Chain("callee", 40) + Caller])
        {
            using var program = Build(functions, exports: ["caller"]);
            Assert.InRange(Locals(program, "callee"), 40, 42);
            Assert.Equal(ChainOf(40, 3, 5), program.Call<long>("caller", 3L, 5L));
        }
    }

    [Fact]
    public void AFunctionThatCallsItselfKeepsItsFrameSmall()
    {
        // Before the JIT optimizes a method each local is a place on the stack, and this one is there as often as it is entered
        string chain = Chain("again", 40).Replace("""
              ret i64 %end
            """, """
              %left = sub i64 %b, 1
              %is = icmp eq i64 %left, 0
              br i1 %is, label %last, label %more
            more:
              %deeper = call i64 @again(i64 %end, i64 %left)
              br label %last
            last:
              %all = phi i64 [ %end, %0 ], [ %deeper, %more ]
              ret i64 %all
            """, StringComparison.Ordinal);
        using var program = Build(chain);
        Assert.InRange(Locals(program, "again"), 1, 4);
        long expected = 7;
        for (int b = 3; b >= 1; b--)
        {
            expected = ChainOf(40, expected, b);
        }

        Assert.Equal(expected, program.Call<long>("again", 7L, 3L));
    }

    [Fact]
    public void AFunctionAsSeveralMethodsHasThemToo()
    {
        // Two ways of so many values each, of which one is a method of its own
        var text = new StringBuilder("define i64 @ways(i64 %v0, i64 %b) {\n  %is = icmp slt i64 %v0, %b\n  br i1 %is, label %left, label %right\n");
        foreach (string way in (string[])["left", "right"])
        {
            text.Append($"{way}:\n  %{way}0 = xor i64 %v0, {way.Length}\n");
            for (int i = 1; i <= 60; i++)
            {
                text.Append($"  %h{way}{i} = shl i64 %{way}{i - 1}, 7\n  %l{way}{i} = lshr i64 %{way}{i - 1}, 57\n  %r{way}{i} = or i64 %h{way}{i}, %l{way}{i}\n  %{way}{i} = add i64 %r{way}{i}, %b\n");
            }

            text.Append("  br label %end\n");
        }

        text.Append("end:\n  %r = phi i64 [ %left60, %left ], [ %right60, %right ]\n  %all = mul i64 %r, %r\n  ret i64 %all\n}\n");
        using var program = Build(text.ToString(), compile: static options =>
        {
            options.MethodLimits.Instructions = 1300;
            options.MethodLimits.SmallestPart = 12;
        });
        Assert.Contains(program.Assembly.GetTypes().SelectMany(static type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)),
            static method => method.Name.Contains("ways$", StringComparison.Ordinal));
        Assert.InRange(Locals(program, "ways"), 120, 126);
        Assert.Equal(ChainOf(60, 3 ^ 4, 5), program.Call<long>("ways", 3L, 5L));
        Assert.Equal(ChainOf(60, 9 ^ 5, 5), program.Call<long>("ways", 9L, 5L));
    }
}
