using Rilica.Compiler;
using Rilica.IR;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.AArch64.Tests;

/// <summary>Programs of C and of assembly, for the tests of what the one gives the other.</summary>
internal static class MachineCodeProgram
{
    /// <summary>
    /// C whose function <c>check</c> gives the line of the first <c>CHECK</c> that does not hold, or 0.
    /// </summary>
    public const string Head =
        """
        typedef unsigned long long u64;
        typedef unsigned int u32;
        #define CHECK(x) do { if (!(x)) return __LINE__; } while (0)
        #line 1

        """;

    public static TheoryData<AddressModel> Models() => [AddressModel.Isolated, AddressModel.Host];

    public static TheoryData<AddressModel, StateMode> ModelsAndModes() => new()
    {
        { AddressModel.Isolated, StateMode.Static },
        { AddressModel.Isolated, StateMode.Instance },
        { AddressModel.Host, StateMode.Static },
        { AddressModel.Host, StateMode.Instance },
    };

    public static Module Object(string assembly, string name = "test.o") =>
        MachineCodeObject.Read(Clang.Run(assembly, "input.S", ["-march=armv8.2-a+crc+sve"], Clang.TripleAArch64), name);

    public static CompiledProgram Build(
        string assembly, string[] sources, AddressModel model = AddressModel.Isolated, MissingMachineCode missing = MissingMachineCode.Error, WarningLog? log = null, Action<LinkOptions>? link = null,
        StateMode mode = StateMode.Static, Action<CompilerOptions>? compile = null) =>
        Build([Object(assembly), .. sources.Select(static source => Clang.CompileToModule(Head + source, Clang.TripleAArch64, []))], model, missing, log, link, mode, compile);

    public static CompiledProgram Build(
        IEnumerable<Module> modules, AddressModel model = AddressModel.Isolated, MissingMachineCode missing = MissingMachineCode.Error, WarningLog? log = null, Action<LinkOptions>? link = null,
        StateMode mode = StateMode.Static, Action<CompilerOptions>? compile = null) =>
        CompiledProgram.Build(modules, new CompiledProgram.Options
        {
            Log = log,
            Link = options =>
            {
                options.AddressModel = model;
                options.MachineCode = new MachineCodeBinder(missing);
                link?.Invoke(options);
            },
            Compile = options =>
            {
                options.StateMode = mode;
                compile?.Invoke(options);
            },
        });

    /// <param name="further">What else is to be looked at.</param>
    public static void Check(
        string assembly, string source, AddressModel model = AddressModel.Isolated, StateMode mode = StateMode.Static, Action<CompiledProgram>? further = null)
    {
        using var program = Build(assembly, [source], model, mode: mode);
        Assert.Equal(0, program.Call<int>("check"));
        further?.Invoke(program);
    }

    /// <summary>What the compiler says of a program that has something which is not translated.</summary>
    public static CompileException Problems(string assembly, string source) => Assert.Throws<CompileException>(() => Build(assembly, [source]));
}
