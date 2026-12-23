using Rilica.Compiler;
using Rilica.Compiler.Rulidot;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

/// <summary>
/// <c>rilica modules</c>, which makes of libraries of C# what links them into a kernel for Rulidot's host, and how
/// <c>rilica compile</c> takes what it made as providers.
/// </summary>
public sealed class ModulesCommandTests : IDisposable
{
    private const string Hooks = """
        using System;
        using Rulidot.Kernel.Modules;

        namespace Guest;

        public static class Info
        {
            [ProcFile("guest_info")]
            public static int File(Span<byte> output, long time) => 0;

            [KernelInit]
            public static int Start(Span<byte> output, long time) => 0;
        }
        """;

    private const string Driver = """
        using Rulidot.Kernel.Modules;

        namespace Guest;

        [KernelInput]
        public sealed class Keyboard : IInputDriver
        {
            public void Configure(InputSetup devices) { }
            public int Change(int mask, int slot, bool open) => 0;
            public void Interrupt(InputEvents events) { }
        }
        """;

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-modules-").FullName;
    private readonly string _api;

    public ModulesCommandTests()
    {
        _api = At("Rulidot.Kernel.Modules.dll");
        File.WriteAllBytes(_api, CSharp.KernelModulesApi);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string At(params string[] names) => Path.Combine([_directory, .. names]);

    private string Library(string name, string source)
    {
        string path = At(name + ".dll");
        File.WriteAllBytes(path, CSharp.CompileLibrary(name, source));
        return path;
    }

    private (int Exit, string Said) Run(string output, params string[] libraries)
    {
        using var said = new StringWriter();
        int exit = ModulesCommand.Run(libraries, _api, output, said);
        return (exit, said.ToString());
    }

    [Fact]
    public void WritesTheProviderOfTheHooksAndTheirListForTheKernel()
    {
        string output = At("made");
        var (exit, said) = Run(output, Library("GuestInfo", Hooks));
        Assert.Equal(0, exit);

        // The provider answers the module of the hooks, and the list is the C that hooks.c is compiled with
        var provider = Assert.Single(ProviderFiles.Read([Path.Combine(output, "Rulidot.Kernel.Hooks.dll"), _api]), static p => p.Module == KernelModules.HooksModule);
        Assert.Equal("Rulidot.Kernel.Generated.Hooks", provider.TypeName);
        string list = File.ReadAllText(Path.Combine(output, "hooks.h"));
        Assert.Contains("FILE(0, \"guest_info\")", list);
        Assert.Contains("INIT(1)", list);

        // No driver, no factory
        Assert.False(File.Exists(Path.Combine(output, "Rulidot.Kernel.InputFactory.dll")));

        // It says what it found, for whoever reads the build's log
        Assert.Contains("/proc/guest_info", said);
        Assert.Contains("Guest.Info.Start", said);
    }

    [Fact]
    public void WritesTheFactoryOfAnInputDriverAndLeavesNothingOfAnEarlierRun()
    {
        string output = At("made");
        Assert.Equal(0, Run(output, Library("GuestInfo", Hooks), Library("Keyboard", Driver)).Exit);
        Assert.True(File.Exists(Path.Combine(output, "Rulidot.Kernel.Hooks.dll")));
        Assert.True(File.Exists(Path.Combine(output, "Rulidot.Kernel.InputFactory.dll")));

        // The same directory for other libraries: what is there afterwards is what these have
        var (exit, said) = Run(output, At("Keyboard.dll"));
        Assert.Equal(0, exit);
        Assert.False(File.Exists(Path.Combine(output, "Rulidot.Kernel.Hooks.dll")));
        Assert.False(File.Exists(Path.Combine(output, "hooks.h")));
        Assert.True(File.Exists(Path.Combine(output, "Rulidot.Kernel.InputFactory.dll")));
        Assert.Contains("Guest.Keyboard", said);
    }

    [Fact]
    public void RefusesWhatCannotBeLinkedAndWritesNothing()
    {
        string output = At("made");
        string nothing = Library("Nothing", "public static class Nothing { }");

        var error = new StringWriter();
        var standard = Console.Error;
        Console.SetError(error);
        try
        {
            Assert.Equal(1, Run(output, nothing).Exit);
            Assert.Contains("Nothing.dll", error.ToString());
            Assert.Equal(1, Run(output, At("missing.dll")).Exit);
            Assert.Equal(2, Run(output).Exit);
        }
        finally
        {
            Console.SetError(standard);
        }

        Assert.False(File.Exists(Path.Combine(output, "Rulidot.Kernel.Hooks.dll")));
    }

    [Fact]
    public void AProviderOpensAClassOfAnAssemblyThatIsGivenOrLiesBesideIt()
    {
        string output = At("made");
        Assert.Equal(0, Run(output, Library("GuestInfo", Hooks)).Exit);
        string hooks = Path.Combine(output, "Rulidot.Kernel.Hooks.dll");

        // Given as a provider's assembly too
        var given = ProviderFiles.Read([hooks, _api]);
        Assert.Equal("Rulidot.Kernel.Modules", given.Single(static p => p.Module == KernelModules.HooksModule).OpenedAssemblyName);

        // Not given, and not beside it
        var missing = Assert.Throws<CompileException>(() => ProviderFiles.Read([hooks]));
        Assert.Contains("Rulidot.Kernel.Modules", missing.Message);

        // Beside it
        File.Copy(_api, Path.Combine(output, "Rulidot.Kernel.Modules.dll"));
        var beside = Assert.Single(ProviderFiles.Read([hooks]));
        Assert.NotNull(beside.OpenedAssemblyHash);
    }

    [Fact]
    public void ALaterProviderAnswersAModuleInPlaceOfAnEarlierOne()
    {
        string output = At("made");
        Assert.Equal(0, Run(output, Library("Keyboard", Driver)).Exit);
        string factory = Path.Combine(output, "Rulidot.Kernel.InputFactory.dll");

        // The modules' assembly has the standard driver's provider; the factory of a library's driver follows it
        var standard = ProviderFiles.Read([_api]);
        Assert.Equal("Rulidot.Kernel.Modules.Input.InputProvider", Assert.Single(standard, static p => p.Module == KernelModules.InputModule).TypeName);

        var replaced = ProviderFiles.Read([_api, factory]);
        Assert.Equal(standard.Count, replaced.Count);
        Assert.Equal("Rulidot.Kernel.Generated.InputFactory", Assert.Single(replaced, static p => p.Module == KernelModules.InputModule).TypeName);

        // An assembly that names no provider at all is a mistake of the command line
        var none = Assert.Throws<CompileException>(() => ProviderFiles.Read([At("Keyboard.dll")]));
        Assert.Contains(ImportProvider.MetadataKey, none.Message);
    }
}
