using System.Text;
using Microsoft.Extensions.Logging;
using Rilica.Compiler.Types;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.Compiler.Tests;

/// <summary>Libraries for the tests that have a description of their headers, which is written by hand.</summary>
internal static class TypedLibrary
{
    private const string Head = """ "schema": 1, "target": "aarch64-unknown-linux-musl", "abi": { "pointer": 8, "long": 8, "charIsSigned": false } """;

    public static TypeDescription Describe(string items) => TypeDescription.Read(Encoding.UTF8.GetBytes($"{{ {Head}, {items} }}"), "lib.types.json");

    public static CompiledProgram Build(
        string source, string? items, Action<CompilerOptions>? compile = null, string triple = Clang.TripleAArch64, AddressModel model = AddressModel.Host, Action<LinkOptions>? link = null) =>
        Build([source], items, compile, triple, model, link);

    public static CompiledProgram Build(
        string[] sources, string? items, Action<CompilerOptions>? compile = null, string triple = Clang.TripleAArch64, AddressModel model = AddressModel.Host,
        Action<LinkOptions>? link = null, string[]? clangOptions = null, ILogger? log = null) =>
        CompiledProgram.Build(sources, new CompiledProgram.Options
        {
            ClangOptions = ["-O1", .. clangOptions ?? []],
            Triple = triple,
            WithRecords = true,
            Log = log,
            Link = options =>
            {
                options.AddressModel = model;
                link?.Invoke(options);
            },
            Compile = options =>
            {
                options.Types = items is null ? null : Describe(items);
                compile?.Invoke(options);
            },
        });

    public static string ErrorOf(string source, string items, Action<CompilerOptions>? compile = null) =>
        Assert.Throws<CompileException>(() => Build(source, items, compile)).Message;

    /// <summary>An export as C# shows it.</summary>
    public static string SignatureOf(CompiledProgram program, string name)
    {
        var method = program.Type("Exports").GetMethod(name)!;
        return $"{method.ReturnType.Name} {name}({string.Join(", ", method.GetParameters().Select(static p => $"{p.ParameterType.Name} {p.Name}"))})";
    }

    public static object? Use(CompiledProgram program, string body, string members = "") =>
        program.LoadUser(
            $$"""
            using Rilica.Test.Program;
            public static unsafe class User
            {
                {{members}}
                public static object Run()
                {
                    {{body}}
                }
            }
            """).GetType("User")!.GetMethod("Run")!.Invoke(null, null);
}
