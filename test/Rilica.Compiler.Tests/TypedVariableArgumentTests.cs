using Rilica.TestSupport;
using static Rilica.Compiler.Tests.TypedLibrary;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The variable arguments of an export that has the types of C: C# passes the values themselves, as C does, and what is no value of C
/// does not compile.
/// </summary>
public sealed class TypedVariableArgumentTests
{
    // Writes each argument as 8 bytes, as a function of C reads it: 'i' an int, 'l' a long, 'd' a double, 'q' an __int128
    private const string Source =
        """
        int collect(unsigned long *to, const char *kinds, ...)
        {
            __builtin_va_list list;
            __builtin_va_start(list, kinds);
            int n = 0;
            for (; *kinds; kinds++)
            {
                if (*kinds == 'i') to[n++] = (long)__builtin_va_arg(list, int);
                if (*kinds == 'l') to[n++] = __builtin_va_arg(list, long);
                if (*kinds == 'd') { union { double number; unsigned long bits; } u = { __builtin_va_arg(list, double) }; to[n++] = u.bits; }
                if (*kinds == 'q') { unsigned __int128 wide = __builtin_va_arg(list, unsigned __int128); to[n++] = wide; to[n++] = wide >> 64; }
            }
            __builtin_va_end(list);
            return n;
        }
        int other(int arguments, ...) { return arguments; }
        """;

    private const string Items =
        """
        "functions": {
          "collect": { "returns": "i32", "parameters": [{ "name": "to", "type": "u64*" }, { "name": "kinds", "type": "u8*" }], "variadic": true },
          "other": { "returns": "i32", "parameters": [{ "name": "arguments", "type": "i32" }], "variadic": true }
        },
        "types": {
          "color": { "kind": "enum", "type": "i32", "members": { "RED": 0, "NONE": -2 } },
          "option": { "kind": "enum", "type": "u32", "members": { "URL": 10002, "LAST": 4294967295 } },
          "tiny": { "kind": "enum", "type": "i8", "members": { "LOW": -3 } },
          "large": { "kind": "enum", "type": "u64", "members": { "TOP": 18446744073709551615 } },
          "stream": { "kind": "opaque" }
        }
        """;

    // Of(kinds) calls the function with what is written after it, and gives what it has read
    private const string Read =
        """
        static string Text(ulong* numbers, int count) { string text = ""; for (int i = 0; i < count; i++) text += (i > 0 ? " " : "") + (long)numbers[i]; return text; }
        """;

    private static object? Passes(CompiledProgram program, string kinds, string arguments, string before = "") =>
        Use(
            program,
            $$"""
            ulong* read = stackalloc ulong[32];
            {{before}}
            fixed (byte* kinds = "{{kinds}}\0"u8) return Text(read, Exports.collect(read, kinds{{arguments}}));
            """,
            Read);

    [Fact]
    public void TheyAreTheLastParameterOfTheMethod()
    {
        using var program = Build(Source, Items);
        Assert.Equal("Int32 collect(UInt64* to, Byte* kinds, ReadOnlySpan`1 arguments)", SignatureOf(program, "collect"));
        Assert.Equal("Int32 other(Int32 arguments, ReadOnlySpan`1 arguments_)", SignatureOf(program, "other"));

        // (one method alone: with another that takes a pointer, C# would take the value for it)
        Assert.Single(program.Type("Exports").GetMethods(), static method => method.Name == "collect");
    }

    [Theory]
    [InlineData("i", ", -5", "-5")]
    [InlineData("l", ", -5", "-5")] // (C needs -5L here)
    [InlineData("l", ", 4000000000", "4000000000")]
    [InlineData("il", ", 4000000000u, 4000000000u", "-294967296 4000000000")]
    [InlineData("ll", ", long.MinValue, ulong.MaxValue", "-9223372036854775808 -1")]
    [InlineData("llll", ", (byte)200, (sbyte)-1, (short)-2, (ushort)65535", "200 -1 -2 65535")]
    [InlineData("iil", ", true, false, 'a'", "1 0 97")]
    [InlineData("ll", ", (nint)(-4), (nuint)5", "-4 5")]
    [InlineData("dd", ", 1.5, 1.5f", "4609434218613702656 4609434218613702656")]
    [InlineData("iilll", ", color.NONE, option.URL, option.LAST, tiny.LOW, large.TOP", "-2 10002 4294967295 -3 -1")]
    [InlineData("lll", ", null, 7, null", "0 7 0")]
    [InlineData("iiiiiiiiiii", ", 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11", "1 2 3 4 5 6 7 8 9 10 11")]
    public void ValuesArePassedAsInC(string kinds, string arguments, string expected)
    {
        using var program = Build(Source, Items);
        Assert.Equal(expected, Passes(program, kinds, arguments));
    }

    /// <summary>
    /// A program sets an option back with a null pointer. C# takes <c>null</c> for an array without elements here, not for one argument, and what
    /// was not passed is zero.
    /// </summary>
    [Theory]
    [InlineData(", null")]
    [InlineData(", (void*)null")]
    [InlineData(", default")]
    [InlineData(", 0")]
    [InlineData(", Zero")]
    [InlineData("")]
    public void NullAndNothingAreZero(string arguments)
    {
        // (the first call leaves other numbers where the second has its arguments)
        using var program = Build(Source, Items);
        Assert.Equal(
            "0 0 0 0 0 0 0 0", Passes(program, "llllllll", arguments, "const short Zero = 0; byte none = 0; Exports.collect(read, &none, 1, 2, 3, 4, 5, 6, 7, 8);"));
    }

    [Fact]
    public void PointersOfEveryTypeArePassed()
    {
        using var program = Build(Source, Items);
        Assert.Equal(
            "1 2 3 4 5",
            Passes(program, "lllll", ", bytes, names, stream, any, function", "byte* bytes = (byte*)1; byte** names = (byte**)2; stream* stream = (stream*)3; void* any = (void*)4; var function = (delegate* unmanaged<int, void>)5;"));
    }

    /// <summary>What C passes in 16 bytes, and that is no type of C#: two arguments at an even place, as C aligns it.</summary>
    [Theory]
    [InlineData("qi", ", 1, 2, 3", "1 2 3")]
    [InlineData("iqi", ", 1, 0, 2, 3, 4", "1 2 3 4")]
    public void AValueOf16BytesIsTwoArguments(string kinds, string arguments, string expected)
    {
        using var program = Build(Source, Items);
        Assert.Equal(expected, Passes(program, kinds, arguments));
    }

    [Theory]
    [InlineData("arguments", "var arguments = new VariableArgument[] { 7, 8 };")]
    [InlineData("new System.ReadOnlySpan<VariableArgument>(area, 2)", "long* area = stackalloc long[2]; area[0] = 7; area[1] = 8;")]
    public void AsManyAsAreOnlyKnownWhenItRunsAreASpan(string argument, string before)
    {
        using var program = Build(Source, Items);
        Assert.Equal("7 8", Passes(program, "ll", $", {argument}", before));
    }

    /// <summary>What a program would have to convert first, and does not as easily find out when it runs.</summary>
    [Theory]
    [InlineData("\"text\"", "string")]
    [InlineData("\"text\"u8", "System.ReadOnlySpan<byte>")]
    [InlineData("new int[] { 1 }", "int[]")]
    [InlineData("1m", "decimal")]
    [InlineData("(System.Int128)1", "System.Int128")]
    [InlineData("System.DayOfWeek.Friday", "System.DayOfWeek")]
    public void WhatIsNoValueOfCDoesNotCompile(string argument, string type)
    {
        using var program = Build(Source, Items);
        string error = Assert.Throws<InvalidOperationException>(() => Passes(program, "l", $", {argument}")).Message;
        Assert.Contains($"cannot convert from '{type}' to 'Rilica.Test.Program.VariableArgument'", error);
    }

    [Fact]
    public void TheTypeIsThereOnlyWhereAnExportNeedsIt()
    {
        using var without = Build(Source, Items, static options => options.Untyped.UnionWith(["collect", "other"]));
        Assert.Null(without.Assembly.GetType("Rilica.Test.Program.VariableArgument"));
        Assert.Equal("Int32 collect(Void* , Void* , Void* )", SignatureOf(without, "collect"));

        // (and it has its name, so that a type of C gets another)
        using var program = Build(
            "int f(void *own, ...) { return 0; }",
            """
            "functions": { "f": { "returns": "i32", "parameters": [{ "name": "own", "type": "VariableArgument*" }], "variadic": true } },
            "types": { "VariableArgument": { "kind": "enum", "type": "i32", "members": { "ONE": 1 } } }
            """);
        Assert.Equal("Int32 f(VariableArgument_* own, ReadOnlySpan`1 arguments)", SignatureOf(program, "f"));
        Assert.Equal(0, Use(program, "return Exports.f(null, VariableArgument_.ONE);"));
    }
}
