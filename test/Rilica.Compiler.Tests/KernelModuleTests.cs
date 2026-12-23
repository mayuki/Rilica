using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Rilica.Compiler.Rulidot;
using Rilica.TestSupport;
using Rulidot.Kernel.Modules;
using Rulidot.Kernel.Modules.Input;

namespace Rilica.Compiler.Tests;

/// <summary>
/// The libraries of C# that are linked into a kernel for Rulidot's host (Rulidot's <c>eng/kernel-modules
/// --module</c>): which hooks they have, and the providers that are made of them. The libraries are compiled here
/// against the tests' stand-in for <c>Rulidot.Kernel.Modules</c>.
/// </summary>
public class KernelModuleTests
{
    private static readonly KernelModuleApi s_api = KernelModuleApi.Read(CSharp.KernelModulesApi, "the stand-in");

    private const string Prelude = """
        using System;
        using Rulidot.Kernel.Modules;

        """;

    private const string GuestInfo = Prelude + """
        namespace Guest;

        public static class Zeta
        {
            [ProcFile("guest_zeta")]
            public static int File(Span<byte> output, long time) => Text.Write(output, "zeta\n");
        }

        public static class Info
        {
            // A method without an attribute is no hook
            public static int Helper(Span<byte> output, long time) => 0;

            [ProcFile("guest_seconds")]
            public static int Seconds(Span<byte> output, long time) => Text.Write(output, $"{time / 1_000_000_000}\n");

            [KernelInit]
            public static int Start(Span<byte> output, long time) => Text.Write(output, "Guest.Info ready");

            public static class Nested
            {
                [ProcFile("guest.nested-file")]
                public static int File(Span<byte> output, long time) => Text.Write(output, "nested\n");
            }
        }

        internal static class Text
        {
            public static int Write(Span<byte> output, string text) => System.Text.Encoding.UTF8.GetBytes(text, output);
        }
        """;

    private const string Second = Prelude + """
        public static class Second
        {
            [KernelInit]
            public static int Start(Span<byte> output, long time) => 0;
        }
        """;

    private const string Keyboard = Prelude + """
        namespace Guest.Devices;

        [KernelInput]
        public sealed class Keyboard : IInputDriver
        {
            public void Configure(InputSetup devices) { }
            public int Change(int mask, int slot, bool open) => open ? 5 : 2;
            public void Interrupt(InputEvents events) { }
        }
        """;

    private static KernelModules Read(params (string Name, string Source)[] libraries) =>
        KernelModules.Read(s_api, [.. libraries.Select(static library => (library.Name + ".dll", CSharp.CompileLibrary(library.Name, library.Source)))]);

    private static string Refused(string source) =>
        Assert.Throws<CompileException>(() => Read(("Wrong", Prelude + source))).Message;

    [Fact]
    public void ReadsWhatALibraryIsWrittenAgainst()
    {
        Assert.Equal("Rulidot.Kernel.Modules", s_api.AssemblyName);
        Assert.Equal(new Version(0, 1, 0, 0), s_api.AssemblyVersion);
        Assert.Equal(ModuleImports.Capacity, s_api.HookCapacity);
        Assert.Equal(InputProvider.SourceHash, s_api.InputSourceHash);

        // An assembly that has none of it is not what libraries are written against
        var error = Assert.Throws<CompileException>(() => KernelModuleApi.Read(File.ReadAllBytes(typeof(KernelModuleTests).Assembly.Location), "this assembly"));
        Assert.Contains("this assembly has no Rulidot.Kernel.Modules.ModuleImports", error.Message);
        Assert.Throws<CompileException>(() => KernelModuleApi.Read([1, 2, 3]));
    }

    [Fact]
    public void NumbersTheHooksByLibraryThenTypeThenDeclaration()
    {
        var modules = Read(("GuestInfo", GuestInfo), ("Second", Second));

        // Rulidot's module linker numbers them so: the libraries in the order given, the types by their full names,
        // the methods as they are declared
        Assert.Equal(
            [
                (0, "guest_seconds", "GuestInfo", "Guest.Info", "Seconds"),
                (1, null, "GuestInfo", "Guest.Info", "Start"),
                (2, "guest.nested-file", "GuestInfo", "Guest.Info+Nested", "File"),
                (3, "guest_zeta", "GuestInfo", "Guest.Zeta", "File"),
                (4, null, "Second", "Second", "Start"),
            ],
            modules.Hooks.Select(static hook => (hook.Number, hook.FileName, hook.Library, hook.TypeName, hook.MethodName)));
        Assert.True(modules.Hooks[1].IsInit);
        Assert.False(modules.Hooks[0].IsInit);
        Assert.Null(modules.InputDriver);
    }

    [Fact]
    public void FindsTheInputDriverOfALibrary()
    {
        var modules = Read(("GuestInfo", GuestInfo), ("Keyboard", Keyboard));
        Assert.Equal(("Keyboard", "Guest.Devices.Keyboard"), (modules.InputDriver!.Library, modules.InputDriver.TypeName));
        Assert.Equal(4, modules.Hooks.Count);

        // A library may be a driver and nothing else
        var alone = Read(("Keyboard", Keyboard));
        Assert.Empty(alone.Hooks);
        Assert.NotNull(alone.InputDriver);
    }

    [Theory]
    [InlineData("public static class C { [KernelInit] public static long Start(Span<byte> output, long time) => 0; }")]
    [InlineData("public static class C { [KernelInit] public static int Start(Span<byte> output, int time) => 0; }")]
    [InlineData("public static class C { [KernelInit] public static int Start(ReadOnlySpan<byte> output, long time) => 0; }")]
    [InlineData("public static class C { [KernelInit] public static int Start(Span<char> output, long time) => 0; }")]
    [InlineData("public static class C { [KernelInit] public static int Start(Span<byte> output, long time, int more) => 0; }")]
    [InlineData("public static class C { [KernelInit] public static int Start(byte[] output, long time) => 0; }")]
    [InlineData("public static class C { [ProcFile(\"file\")] internal static int Start(Span<byte> output, long time) => 0; }")]
    [InlineData("public class C { [ProcFile(\"file\")] public int Start(Span<byte> output, long time) => 0; }")]
    [InlineData("internal static class C { [ProcFile(\"file\")] public static int Start(Span<byte> output, long time) => 0; }")]
    [InlineData("public static class O { private static class C { [KernelInit] public static int Start(Span<byte> output, long time) => 0; } }")]
    [InlineData("public static class C { [KernelInit] public static int Start<T>(Span<byte> output, long time) => 0; }")]
    [InlineData("public static class C<T> { [KernelInit] public static int Start(Span<byte> output, long time) => 0; }")]
    public void AHookIsAPublicStaticMethodOfOneSignatureOnAPublicType(string source)
    {
        string message = Refused(source);
        Assert.Contains("Start", message);
        Assert.Contains("public static int", message);
    }

    [Fact]
    public void AMethodIsOneHook()
    {
        string message = Refused("public static class C { [KernelInit, ProcFile(\"file\")] public static int Both(Span<byte> output, long time) => 0; }");
        Assert.Contains("C.Both", message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("1234")]
    [InlineData("a/b")]
    [InlineData("a b")]
    [InlineData("caf\u00e9")]
    public void AFilesNameIsOneThatProcfsAndCTake(string name)
    {
        string message = Refused($"public static class C {{ [ProcFile(\"{name}\")] public static int File(Span<byte> output, long time) => 0; }}");
        Assert.Contains("C.File", message);

        // (and one of 255 characters at most)
        Assert.Contains("C.File", Refused($"public static class C {{ [ProcFile(\"{new string('a', 256)}\")] public static int File(Span<byte> output, long time) => 0; }}"));
        Assert.Single(Read(("Long", Prelude + $"public static class C {{ [ProcFile(\"{new string('a', 255)}\")] public static int File(Span<byte> output, long time) => 0; }}")).Hooks);
    }

    [Fact]
    public void AFilesNameIsGivenOnce()
    {
        const string One = "public static class One { [ProcFile(\"same\")] public static int File(Span<byte> output, long time) => 0; }";
        const string Two = "public static class Two { [ProcFile(\"same\")] public static int File(Span<byte> output, long time) => 0; }";
        Assert.Contains("same", Refused(One + Two));
        var error = Assert.Throws<CompileException>(() => Read(("One", Prelude + One), ("Two", Prelude + Two)));
        Assert.Contains("same", error.Message);
        Assert.Contains("One.File", error.Message);
        Assert.Contains("Two.File", error.Message);
    }

    [Fact]
    public void ALibraryIsGivenOnceAndHasSomethingToLink()
    {
        // The same assembly twice, by whatever file names
        byte[] library = CSharp.CompileLibrary("GuestInfo", GuestInfo);
        var twice = Assert.Throws<CompileException>(() => KernelModules.Read(s_api, [("a.dll", library), ("b.dll", library)]));
        Assert.Contains("GuestInfo", twice.Message);

        // A library without a hook is a mistake of the command line, not a library to merge
        string none = Refused("public static class C { public static int NoHook(Span<byte> output, long time) => 0; }");
        Assert.Contains("Wrong.dll", none);
        Assert.Contains("[KernelInit]", none);

        // What is no assembly
        var error = Assert.Throws<CompileException>(() => KernelModules.Read(s_api, [("text.dll", [1, 2, 3])]));
        Assert.Contains("text.dll", error.Message);
    }

    [Theory]
    [InlineData("[KernelInput] internal sealed class D : IInputDriver { " + Driver + " }")]
    [InlineData("[KernelInput] public abstract class D : IInputDriver { " + Driver + " }")]
    [InlineData("[KernelInput] public sealed class D<T> : IInputDriver { " + Driver + " }")]
    [InlineData("[KernelInput] public sealed class D : IInputDriver { public D(int slot) { } " + Driver + " }")]
    [InlineData("[KernelInput] public sealed class D : IInputDriver { private D() { } " + Driver + " }")]
    [InlineData("[KernelInput] public sealed class D { " + Driver + " }")]
    public void AnInputDriverIsAPublicClassThatCanBeMade(string source)
    {
        string message = Refused(source);
        Assert.Contains("IInputDriver", message);
        Assert.Contains("D", message);
    }

    private const string Driver = "public void Configure(InputSetup devices) { } public int Change(int mask, int slot, bool open) => 0; public void Interrupt(InputEvents events) { }";

    /// <summary>Loads a library and a provider made of it as a host would have them: in one place, by their names.</summary>
    private static Type Load(AssemblyLoadContext context, byte[] library, byte[] provider, string type)
    {
        context.LoadFromStream(new MemoryStream(library));
        return context.LoadFromStream(new MemoryStream(provider)).GetType(type, throwOnError: true)!;
    }

    private static object? Static(Type type, string property) => type.GetProperty(property, BindingFlags.Public | BindingFlags.Static)!.GetValue(null);

    [Fact]
    public unsafe void TheHooksProviderOpensTheLibrariesMethodsByTheirNumbers()
    {
        byte[] library = CSharp.CompileLibrary("GuestInfo", GuestInfo);
        var modules = KernelModules.Read(s_api, [("GuestInfo.dll", library)]);
        byte[] image = Assert.IsType<byte[]>(modules.WriteHooksProvider());
        Assert.Null(modules.WriteInputProvider());

        // As `rilica compile --provider` reads it: it names itself, and opens an object of the modules' assembly
        var provider = Assert.Single(ImportProvider.ReadAll(image, "the provider", RulidotProgram.FileOfLoaded));
        Assert.Equal(KernelModules.HooksModule, provider.Module);
        Assert.Equal("Rulidot.Kernel.Generated.Hooks", provider.TypeName);
        Assert.Equal(KernelModules.HooksAssemblyName, provider.AssemblyName);
        Assert.Equal("Rulidot.Kernel.Modules.ModuleImports", provider.OpenedTypeName);
        Assert.Equal(s_api.AssemblyName, provider.OpenedAssemblyName);
        Assert.NotNull(provider.OpenedAssemblyHash);

        // Without that assembly at hand there is nothing to read the methods from
        var error = Assert.Throws<CompileException>(() => ImportProvider.ReadAll(image, "the provider"));
        Assert.Contains("Rulidot.Kernel.Modules", error.Message);

        // As the host has it: a static class that it asks whether it can run, and whose Open() gives the object
        var context = new AssemblyLoadContext("rilica-hooks-test", isCollectible: true);
        try
        {
            var type = Load(context, library, image, "Rulidot.Kernel.Generated.Hooks");
            Assert.True(type is { IsAbstract: true, IsSealed: true, IsPublic: true });
            Assert.Equal(true, Static(type, "IsSupported"));
            Assert.Equal("", Static(type, "Unsupported"));
            var imports = Assert.IsType<ModuleImports>(type.GetMethod("Open", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes)!.Invoke(null, null));

            // The hooks by their numbers, in a memory as the kernel's
            byte[] memory = new byte[4096];
            fixed (byte* pointer = memory)
            {
                imports.Attach((nint)pointer, (ulong)memory.Length);
                string Invoke(int hook, long time)
                {
                    int count = imports.Invoke(hook, 1024, time);
                    return Encoding.UTF8.GetString(memory.AsSpan(1024, count));
                }

                Assert.Equal("7\n", Invoke(0, 7_500_000_000));
                Assert.Equal("Guest.Info ready", Invoke(1, 0));
                Assert.Equal("nested\n", Invoke(2, 0));
                Assert.Equal("zeta\n", Invoke(3, 0));

                // The names say which are files, and which hooks of the initialization
                imports.Name(2, 2048);
                Assert.Equal("guest.nested-file\0", Encoding.UTF8.GetString(memory.AsSpan(2048, 18)));
            }
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void TheInputProviderOpensTheLibrarysDriver()
    {
        byte[] library = CSharp.CompileLibrary("Keyboard", Keyboard);
        var modules = KernelModules.Read(s_api, [("Keyboard.dll", library)]);
        byte[] image = Assert.IsType<byte[]>(modules.WriteInputProvider());
        Assert.Null(modules.WriteHooksProvider());
        Assert.Null(modules.WriteHookList());

        var provider = Assert.Single(ImportProvider.ReadAll(image, "the provider", RulidotProgram.FileOfLoaded));
        Assert.Equal(KernelModules.InputModule, provider.Module);
        Assert.Equal("Rulidot.Kernel.Generated.InputFactory", provider.TypeName);
        Assert.Equal(KernelModules.InputAssemblyName, provider.AssemblyName);
        Assert.Equal("Rulidot.Kernel.Modules.Input.InputImports", provider.OpenedTypeName);

        var context = new AssemblyLoadContext("rilica-input-test", isCollectible: true);
        try
        {
            var type = Load(context, library, image, "Rulidot.Kernel.Generated.InputFactory");
            Assert.Equal(true, Static(type, "IsSupported"));

            // It says it is of the sources of the standard provider, which the host compares it with
            Assert.Equal(InputProvider.SourceHash, type.GetField("SourceHash")!.GetRawConstantValue());

            var open = type.GetMethod("Open", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes)!;
            var imports = Assert.IsType<InputImports>(open.Invoke(null, null));
            Assert.Equal("Guest.Devices.Keyboard", imports.Driver.GetType().FullName);
            Assert.Equal(5, imports.Change(0, 1, 1));
            Assert.Equal(2, imports.Change(7, 1, 0));

            // Each instance of the kernel has a driver of its own
            Assert.NotSame(imports.Driver, ((InputImports)open.Invoke(null, null)!).Driver);
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void AProviderIsTheSameFileForTheSameLibrariesAndAnotherForOthers()
    {
        byte[] library = CSharp.CompileLibrary("GuestInfo", GuestInfo);
        byte[] first = KernelModules.Read(s_api, [("GuestInfo.dll", library)]).WriteHooksProvider()!;
        Assert.Equal(first, KernelModules.Read(s_api, [("elsewhere/GuestInfo.dll", library)]).WriteHooksProvider()!);

        // The same hooks with other code behind them: the provider says which library it was made of, so that it
        // is another file, and a kernel that is made with it another kernel for its host
        byte[] changed = CSharp.CompileLibrary("GuestInfo", GuestInfo.Replace("zeta\\n", "Zeta\\n", StringComparison.Ordinal));
        Assert.NotEqual(library, changed);
        byte[] second = KernelModules.Read(s_api, [("GuestInfo.dll", changed)]).WriteHooksProvider()!;
        Assert.NotEqual(first, second);
        Assert.NotEqual(
            ImportProvider.ReadAll(first, "the first", RulidotProgram.FileOfLoaded)[0].AssemblyHash,
            ImportProvider.ReadAll(second, "the second", RulidotProgram.FileOfLoaded)[0].AssemblyHash);
    }

    [Fact]
    public void TheListForTheKernelsSideNamesEveryHookWithItsNumber()
    {
        var modules = Read(("GuestInfo", GuestInfo), ("Second", Second));
        string list = Assert.IsType<string>(modules.WriteHookList());

        // What hooks.c is compiled with: the buffer's size, and a macro of the hooks in the order of their numbers
        Assert.Contains($"#define RULIDOT_HOOK_CAPACITY {ModuleImports.Capacity}\n", list);
        string[] lines = list[list.IndexOf("#define RULIDOT_HOOKS(INIT, FILE)", StringComparison.Ordinal)..].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            [
                "#define RULIDOT_HOOKS(INIT, FILE) \\",
                "\tFILE(0, \"guest_seconds\") /* Guest.Info.Seconds */ \\",
                "\tINIT(1) /* Guest.Info.Start */ \\",
                "\tFILE(2, \"guest.nested-file\") /* Guest.Info+Nested.File */ \\",
                "\tFILE(3, \"guest_zeta\") /* Guest.Zeta.File */ \\",
                "\tINIT(4) /* Second.Start */",
            ],
            lines);
    }

    [Fact]
    public void AnInputDriverMayHaveTheInterfaceFromItsBaseAndIsTheOnlyOne()
    {
        var derived = Read(("Derived", Prelude + "public class B : IInputDriver { " + Driver + " } [KernelInput] public sealed class D : B { }"));
        Assert.Equal("D", derived.InputDriver!.TypeName);

        string message = Refused("[KernelInput] public sealed class A : IInputDriver { " + Driver + " } [KernelInput] public sealed class B : IInputDriver { " + Driver + " }");
        Assert.Contains("A", message);
        Assert.Contains("B", message);
    }
}
