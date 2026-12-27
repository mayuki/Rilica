using Rilica.IR;

namespace Rilica.Linker;

/// <summary>
/// The intrinsics of LLVM that are calls of a C library's functions. A compiler makes <c>llvm.sin.f64</c> of a call
/// of <c>sin</c> where the call sets no <c>errno</c>, and a target with no instruction for it (WebAssembly has none
/// for any of these) calls <c>sin</c> again. So does this one: the function is the program's own where it is linked
/// with a C library, and the member of the library that defines it is part of the program for the intrinsic alone.
/// <para>So is the thread pointer, which is a register on AArch64 and a function of musl's here.</para>
/// </summary>
public static class Libcalls
{
    /// <summary>
    /// The function of musl (<c>eng/musl/src/thread</c>) that returns the thread pointer, and makes the calling thread one
    /// of the library's if it is none yet.
    /// </summary>
    public const string ThreadPointer = "__rilica_get_tp";

    private static readonly HashSet<string> s_functions = new(StringComparer.Ordinal)
    {
        "sin", "cos", "tan", "asin", "acos", "atan", "atan2", "sinh", "cosh", "tanh", "exp", "exp2", "exp10", "log", "log2", "log10",
        "pow", "ldexp",
    };

    /// <summary>
    /// The functions of a C library that an intrinsic stands for: the one that it is a call of, or the two whose results
    /// it is a pair of ("llvm.sincos.f64" is "sin" and "cos", which clang makes of <c>sincos</c>).
    /// </summary>
    public static string[] NamesOf(string intrinsic)
    {
        const string Pair = "llvm.sincos.";
        if (intrinsic.StartsWith(Pair, StringComparison.Ordinal))
        {
            string type = intrinsic[Pair.Length..];
            return NameOf("llvm.sin." + type) is { } sine && NameOf("llvm.cos." + type) is { } cosine ? [sine, cosine] : [];
        }

        return NameOf(intrinsic) is { } function ? [function] : [];
    }

    /// <summary>
    /// The function an intrinsic is a call of, or null for an intrinsic that is none: "llvm.pow.f64" is "pow", and as
    /// C names them "llvm.pow.f32" is "powf" and "llvm.pow.f128" is "powl".
    /// </summary>
    public static string? NameOf(string intrinsic)
    {
        // (with the type of the pointer or without it, as the version of LLVM has it)
        if (intrinsic is "llvm.thread.pointer" || intrinsic.StartsWith("llvm.thread.pointer.", StringComparison.Ordinal))
        {
            return ThreadPointer;
        }

        // (The same intrinsic with a rounding mode and exceptions to say calls the same function)
        const string Prefix = "llvm.", Constrained = "llvm.experimental.constrained.";
        if (!intrinsic.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var rest = intrinsic.AsSpan(intrinsic.StartsWith(Constrained, StringComparison.Ordinal) ? Constrained.Length : Prefix.Length);
        int dot = rest.IndexOf('.');
        if (dot < 0)
        {
            return null;
        }

        // The type the function is of comes first of the types in the name ("llvm.ldexp.f64.i32")
        var type = rest[(dot + 1)..];
        int end = type.IndexOf('.');
        type = end < 0 ? type : type[..end];
        string name = rest[..dot].ToString();
        if (!s_functions.Contains(name))
        {
            return null;
        }

        return type switch
        {
            "f64" => name,

            // (a number of 16 bits is a float to them: FunctionLowering.HalfPromotion)
            "f32" or "f16" => name + "f",
            "f128" => name + "l",
            _ => null,
        };
    }

    /// <summary>
    /// The function that inline assembly is a call of, or null for any other: the thread pointer is read by an
    /// instruction too (<c>mrs x0, tpidr_el0</c>).
    /// </summary>
    public static string? NameOf(InlineAsm assembly) =>
        assembly.Statements is [var statement] &&
        statement.Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries) is [var read, "$0" or "${0:x}", var register] &&
        read.Equals("mrs", StringComparison.OrdinalIgnoreCase) && register.Equals("tpidr_el0", StringComparison.OrdinalIgnoreCase) &&
        assembly.Constraints.Split(',') is ["=r" or "=&r", .. var others] && others.All(static constraint => constraint.StartsWith('~'))
            ? ThreadPointer
            : null;
}
