using System.Text;
using Rilica.Linker;
using Rilica.Llvm;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>
/// Functions that give two integers or pointers and return them in registers (<c>ResultsInRegisters</c>): that they do, that those that others may
/// call do not, and that callers have what the functions gave.
/// </summary>
public class ResultsInRegistersTests
{
    private static CompiledProgram Build(string functions, AddressModel model = AddressModel.Host) => CompiledProgram.Build(
        [ModuleLoader.Load(Encoding.UTF8.GetBytes("""
            target datalayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128"
            target triple = "aarch64-unknown-linux-musl"

            """ + functions), "results.ll")],
        new CompiledProgram.Options { Link = options => Link(options, model, "run") });

    private static void Link(LinkOptions options, AddressModel model, params ReadOnlySpan<string> exports)
    {
        (options.AddressModel, options.ExportAllFunctions) = (model, false);
        foreach (string export in exports)
        {
            options.Exports.Add(export);
        }
    }

    private static Type ReturnTypeOf(CompiledProgram program, string function) => program.Type("F0").GetMethod(function)!.ReturnType;

    /// <summary>Two values of each kind, of which narrow ones have bits above them that say nothing.</summary>
    [Theory]
    [InlineData("[2 x i64]", "i64", "i64")]
    [InlineData("{ i64, i64 }", "i64", "i64")]
    [InlineData("{ ptr, i64 }", "ptr", "i64")]
    [InlineData("{ i32, ptr }", "i32", "ptr")]
    [InlineData("{ i64, i1 }", "i64", "i1")]
    [InlineData("{ i8, i16 }", "i8", "i16")]
    public void TwoValuesAreReturnedAsOne(string type, string first, string second)
    {
        static string From(string type, string value, string to) => type switch { "i64" => $"%{to} = add i64 {value}, 0", "ptr" => $"%{to} = inttoptr i64 {value} to ptr", _ => $"%{to} = trunc i64 {value} to {type}" };
        static string Back(string type, string value, string to) => type switch { "i64" => $"%{to} = add i64 {value}, 0", "ptr" => $"%{to} = ptrtoint ptr {value} to i64", _ => $"%{to} = zext {type} {value} to i64" };
        static ulong Of(string type, long value) => type is "i64" or "ptr" ? (ulong)value : (ulong)value & ((1UL << int.Parse(type[1..])) - 1);
        using var program = Build($$"""
            define internal {{type}} @both(i64 %a, i64 %b) noinline {
              %s = sub i64 %a, %b
              {{From(first, "%s", "x")}}
              {{From(second, "%b", "y")}}
              %c = icmp slt i64 %a, 0
              br i1 %c, label %less, label %not
            less:
              ret {{type}} zeroinitializer
            not:
              %r = insertvalue {{type}} poison, {{first}} %x, 0
              %q = insertvalue {{type}} %r, {{second}} %y, 1
              ret {{type}} %q
            }
            define internal {{type}} @again(i64 %a, i64 %b) noinline {
              %r = call {{type}} @both(i64 %b, i64 %a)
              ret {{type}} %r
            }
            define i64 @run(i64 %a, i64 %b, i64 %factor) {
              %r = call {{type}} @both(i64 %a, i64 %b)
              %q = call {{type}} @again(i64 %a, i64 %b)
              %x = extractvalue {{type}} %r, 0
              %y = extractvalue {{type}} %r, 1
              %z = extractvalue {{type}} %q, 1
              {{Back(first, "%x", "xx")}}
              {{Back(second, "%y", "yy")}}
              {{Back(second, "%z", "zz")}}
              %m = mul i64 %xx, %factor
              %n = add i64 %m, %yy
              %o = mul i64 %n, %factor
              %p = add i64 %o, %zz
              ret i64 %p
            }
            """);
        Assert.Equal([typeof(UInt128), typeof(UInt128)], [ReturnTypeOf(program, "both"), ReturnTypeOf(program, "again")]);
        Assert.Equal(2, program.Type("F0").GetMethod("both")!.GetParameters().Count(static parameter => parameter.ParameterType == typeof(long)));
        foreach (var (a, b) in (ReadOnlySpan<(long, long)>)[(7, 3), (0x1234_5678_9ABC_DEF0, 0x0FED_CBA9_8765_4321), (5, -1), (-4, 9), (long.MaxValue, long.MinValue)])
        {
            ulong x = a < 0 ? 0 : Of(first, a - b), y = a < 0 ? 0 : Of(second, b), z = b < 0 ? 0 : Of(second, a);
            Assert.Equal((((x * 31) + y) * 31) + z, (ulong)program.Call<long>("run", a, b, 31L));
        }
    }

    /// <summary>A function that only returns a constant, one that hands on what it is given, and calls that take nothing of a result or the whole of it.</summary>
    [Fact]
    public void ResultsAreReturnedWithoutBeingTakenApart()
    {
        using var program = Build("""
            @kept = internal global { i64, i32 } zeroinitializer
            define internal { i64, i32 } @constant() noinline {
              ret { i64, i32 } { i64 8589934592, i32 -2 }
            }
            define internal { i64, i32 } @given({ i64, i32 } %v) noinline {
              ret { i64, i32 } %v
            }
            define internal { i64, i32 } @one_of(i1 %c) noinline {
              %a = call { i64, i32 } @constant()
              %v = select i1 %c, { i64, i32 } %a, { i64, i32 } { i64 3, i32 undef }
              %f = freeze { i64, i32 } %v
              ret { i64, i32 } %f
            }
            define i64 @run(i64 %x) {
              call { i64, i32 } @constant()
              call void @constant()
              %a = call { i64, i32 } @constant()
              %b = call { i64, i32 } @given({ i64, i32 } %a)
              store { i64, i32 } %b, ptr @kept
              %c = icmp sgt i64 %x, 0
              %d = call { i64, i32 } @one_of(i1 %c)
              %e = extractvalue { i64, i32 } %d, 0
              %first = load i64, ptr @kept
              %at = getelementptr i8, ptr @kept, i64 8
              %second = load i32, ptr %at
              %wide = sext i32 %second to i64
              %f = add i64 %first, %wide
              %g = add i64 %f, %e
              ret i64 %g
            }
            """);
        Assert.All(["constant", "given", "one_of"], name => Assert.Equal(typeof(UInt128), ReturnTypeOf(program, name)));
        Assert.Equal((17179869182, 8589934593), (program.Call<long>("run", 1L), program.Call<long>("run", 0L)));
    }

    /// <summary>
    /// A function that a pointer may be to, one that is exported, one whose call is a tail call, one that is called as another type, and those that give
    /// something else return their result as they did.
    /// </summary>
    [Theory]
    [InlineData("%r = call [2 x i64] %pointer(i64 %a)", "[2 x i64]", "")]
    [InlineData("%r = call [2 x i64] @passes(i64 %a)", "[2 x i64]", "define internal [2 x i64] @passes(i64 %a) noinline {\n%r = musttail call [2 x i64] @pair(i64 %a)\nret [2 x i64] %r\n}")]
    [InlineData("%n = call i64 @pair(i64 %a)\n%r = call [2 x i64] @pair(i64 %a)", "[2 x i64]", "")]
    [InlineData("%r = call [2 x double] @pair(i64 %a)", "[2 x double]", "")]
    [InlineData("%r = call [3 x i64] @pair(i64 %a)", "[3 x i64]", "")]
    public void OthersReturnInMemory(string call, string type, string more)
    {
        string element = type[5..^1];
        using var program = Build($$"""
            @table = global [2 x ptr] [ptr {{(call.Contains("%pointer", StringComparison.Ordinal) ? "@pair" : "null")}}, ptr null]
            define internal {{type}} @pair(i64 %a) noinline {
              %b = add i64 %a, 1
              {{(element == "double" ? "%x = sitofp i64 %a to double\n%y = sitofp i64 %b to double" : "%x = add i64 %a, 0\n%y = add i64 %b, 0")}}
              %r = insertvalue {{type}} zeroinitializer, {{element}} %x, 0
              %q = insertvalue {{type}} %r, {{element}} %y, 1
              ret {{type}} %q
            }
            {{more}}
            define i64 @run(i64 %a) {
              %pointer = load volatile ptr, ptr @table
              {{call}}
              %x = extractvalue {{type}} %r, 0
              %y = extractvalue {{type}} %r, 1
              {{(element == "double" ? "%m = fptosi double %x to i64\n%n2 = fptosi double %y to i64" : "%m = add i64 %x, 0\n%n2 = add i64 %y, 0")}}
              %o = mul i64 %m, 100
              %p = add i64 %o, %n2
              ret i64 %p
            }
            """);
        Assert.Equal(typeof(void), ReturnTypeOf(program, "pair"));
        Assert.Equal(708, program.Call<long>("run", 7L));
    }

    [Theory]
    [InlineData(AddressModel.Host, true)]
    [InlineData(AddressModel.Host, false)]
    [InlineData(AddressModel.Isolated, false)]
    public void AnExportedFunctionReturnsInMemory(AddressModel model, bool isExported)
    {
        using var program = CompiledProgram.Build(
            """
            typedef struct { long first, second; } both;
            __attribute__((noinline)) both divide(long a, long b) { return (both){ a / b, a % b }; }
            long run(long a, long b) { both r = divide(a, b); return r.first * 1000 + r.second; }
            """,
            new CompiledProgram.Options
            {
                ClangOptions = ["-O2"],
                Triple = Clang.TripleAArch64,
                Link = options => Link(options, model, isExported ? ["run", "divide"] : ["run"]),
            });
        Assert.Equal(model == AddressModel.Host && !isExported ? typeof(UInt128) : typeof(void), ReturnTypeOf(program, "divide"));
        Assert.Equal(14002, program.Call<long>("run", 100L, 7L));
    }

    /// <summary>What C has of such structures: with parts of other sizes, by a pointer to one of two functions, of variable arguments, by a function that calls itself.</summary>
    [Theory]
    [InlineData("-O0")]
    [InlineData("-O2")]
    public void StructuresOfCAreReturned(string optimization)
    {
        using var program = CompiledProgram.Build(
            """
            #include <stdarg.h>
            #define NOINLINE __attribute__((noinline)) static
            typedef struct { long first, second; } both;
            typedef struct { const char *text; int length; short kind; } slice;
            NOINLINE both sums(int n, ...)
            {
                both r = { 0, 1 };
                va_list list;
                va_start(list, n);
                for (int i = 0; i < n; i++) { long value = va_arg(list, long); r.first += value; r.second *= value; }
                va_end(list);
                return r;
            }
            NOINLINE both fibonacci(int n)
            {
                if (n == 0) return (both){ 0, 1 };
                both r = fibonacci(n - 1);
                return (both){ r.second, r.first + r.second };
            }
            NOINLINE slice rest(slice of, int by) { return (slice){ of.text + by, of.length - by, (short)(of.kind + 1) }; }
            NOINLINE both more(long a) { return (both){ a, a + 1 }; }
            NOINLINE both less(long a) { return (both){ a, a - 1 }; }
            both (*volatile chosen)(long) = more;
            long run(int n)
            {
                both s = sums(3, (long)n, 5L, -2L), f = fibonacci(n), c = chosen(f.first), d = more(f.second);
                chosen = less;
                both e = chosen(0);
                slice t = { "0123456789abcdef", 16, -3 };
                while (t.length > n) t = rest(t, 3);
                return s.first + s.second * 100 + f.first * 10000 + c.second + d.second + e.second + t.text[0] * 1000000L + t.length * 1000000000L + t.kind * 100000000000L;
            }
            """,
            new CompiledProgram.Options { ClangOptions = [optimization], Triple = Clang.TripleAArch64, Link = static options => Link(options, AddressModel.Host, "run") });
        Assert.Equal(
            [typeof(UInt128), typeof(UInt128), typeof(UInt128), typeof(void), typeof(void)],
            [.. ((string[])["sums", "fibonacci", "rest", "more", "less"]).Select(name => ReturnTypeOf(program, name))]);
        const int n = 7;
        long expected = (n + 3) + (n * -1000L) + (13 * 10000L) + 14 + 22 - 1 + ('9' * 1000000L) + (7 * 1000000000L) + (0 * 100000000000L);
        Assert.Equal(expected, program.Call<long>("run", n));
    }
}
