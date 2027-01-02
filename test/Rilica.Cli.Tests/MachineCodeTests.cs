using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging.Abstractions;
using Rilica.AArch64;
using Rilica.Compiler;
using Rilica.IR;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

/// <summary>Objects of machine code among the inputs: linked, or left out of the link and told of.</summary>
public sealed class MachineCodeTests : IDisposable
{
    private const string Assembly =
        """
            .globl first
            .type first, %function
        first:
            aese v0.16b, v1.16b
            aesmc v0.16b, v0.16b
            ret
            .globl second
            .type second, %function
        second:
            add x0, x0, x1
            ret
        """;

    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-machine-code-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static byte[] Assemble(string source, string triple = Clang.TripleAArch64) =>
        Clang.Run(source, "input.S", triple == Clang.TripleAArch64 ? ["-march=armv8-a+aes"] : [], triple);

    private static byte[] CProgram => CProgramFor(Clang.TripleAArch64);

    private static byte[] CProgramFor(string triple) => Clang.CompileToBitcode("int f(int v) { return v + 1; }", triple, []);

    /// <summary>Links a program of C with another object, and gives back what the link warns of.</summary>
    private static List<string> WarningsFor(
        byte[] other, bool inArchive = false, MachineCodeMode mode = MachineCodeMode.Lift, string name = "other.o", byte[]? program = null, bool isFirst = false)
    {
        var log = new WarningLog();
        var request = new LinkRequest { ExportAll = true, MachineCode = mode };
        request.Inputs.Add(new InputSource("c.bc", IsArchive: false, WholeArchive: true, [new InputMember("c.bc", program ?? CProgram)]));
        request.Inputs.Insert(isFirst ? 0 : 1, inArchive
            ? new InputSource("lib.a", IsArchive: true, WholeArchive: false, [new InputMember($"lib.a({name})", other)])
            : new InputSource(name, IsArchive: false, WholeArchive: true, [new InputMember(name, other)]));

        var linked = request.Link(log);

        // The link is what it is without it
        Assert.Equal(["f"], linked.Modules.SelectMany(static m => m.Functions).Where(static f => !f.IsDeclaration).Select(static f => f.Name));
        return log.Messages;
    }

    [Fact]
    public void ALinkTellsOfMachineCodeAndGoesOnWithoutIt()
    {
        Assert.Equal(
            ["other.o is an object for AArch64 with 2 functions, and is left out of the link (--machine-code skip)"],
            WarningsFor(Assemble(Assembly), mode: MachineCodeMode.Skip));
        Assert.Equal(
            ["lib.a(other.o) is an object for AArch64 with 1 function, and is left out of the link (--machine-code skip)"],
            WarningsFor(Assemble(".globl one\none: ret"), inArchive: true, MachineCodeMode.Skip));
    }

    [Fact]
    public void ALinkTellsWhatElseItLeavesOut()
    {
        Assert.Equal(["other.o is an object for x86-64, and is left out of the link"], WarningsFor(Assemble("nop", "x86_64-unknown-linux-gnu")));
        Assert.Equal(["other.o is neither LLVM IR nor an object of assembly, and is left out of the link"], WarningsFor([0, 1, 2, 3, 4]));

        string damaged = Assert.Single(WarningsFor(Assemble(Assembly)[..^1], mode: MachineCodeMode.Skip));
        Assert.StartsWith("other.o is an object for AArch64 that cannot be read (", damaged, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void MachineCodeIsNothingToAProgramForAnotherProcessor(bool inArchive, bool isFirst)
    {
        string name = inArchive ? "lib.a(other.o)" : "other.o";
        Assert.Equal(
            [$"{name} is an object for AArch64 with 2 functions, and is left out of the link: the program is for {Clang.Triple}"],
            WarningsFor(Assemble(Assembly), inArchive, program: CProgramFor(Clang.Triple), isFirst: isFirst));

        string damaged = Assert.Single(WarningsFor(Assemble(Assembly)[..^1], inArchive, program: CProgramFor(Clang.Triple), isFirst: isFirst));
        Assert.StartsWith($"{name} is an object for AArch64 that cannot be read (", damaged, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/usr/lib/crti.o")]
    [InlineData("crtn.o")]
    [InlineData("crtbeginT.o")]
    [InlineData("crtendS.o")]
    [InlineData("clang_rt.crtbegin-aarch64.o")]
    public void TheCompilersObjectsForAStartInMachineCodeAreLeftOut(string name)
    {
        byte[] start = Assemble(".globl _init\n.section .init,\"ax\",%progbits\n_init: ret\n.section .init_array,\"aw\",%init_array\n.xword _init");
        Assert.Equal(
            [$"{name} is an object for AArch64 with 1 function, and is left out of the link: it is for the start and the end of a program in machine code"],
            WarningsFor(start, name: name));

        // Any other that wants to run at the start does not get what it wants, which is an error
        foreach (string other in (string[])["other.o", "crtbegin_helpers.o", "crtend-of-line.o"])
        {
            var error = Assert.Throws<LinkException>(() => WarningsFor(start, name: other));
            Assert.Contains("the section .init_array: functions that run at the start or the end of the program", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void InspectCountsTheInstructions()
    {
        string path = Path.Combine(_directory, "code.o");
        File.WriteAllBytes(path, Assemble(Assembly));
        var output = new StringWriter { NewLine = "\n" };

        Assert.Equal(0, InspectCommand.Run([path], output));

        string text = output.ToString();
        Assert.Contains("machine code: 1 objects, 2 functions, 5 instructions\n", text, StringComparison.Ordinal);
        Assert.Contains(
            """
            Instructions of machine code (4 kinds):
                      2  RET_64R_branch_reg
                      1  ADD_64_addsub_shift
                      1  AESE_B_cryptoaes
                      1  AESMC_B_cryptoaes

            Features that machine code needs (1 kinds):
                      2  AES
            """,
            text,
            StringComparison.Ordinal);
    }

    private const string Caller = "long added(long, long); long twice(long v) { return added(v, v); }";

    private const string Added = ".globl added\nadded: add x0, x0, x1\nret";

    /// <summary>A function that C calls, and one that is not translated: it asks for the level of its privileges, as only a kernel may.</summary>
    private const string Unfinished =
        """
            .globl added, level
        added:
            add x0, x0, x1
            ret
        level:
            mrs x0, currentel
            ret
        """;

    private string Write(string name, byte[] content)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static byte[] Compile(string source) => Clang.CompileToBitcode(source, Clang.TripleAArch64, []);

    /// <summary>Compiles a request to an assembly, and calls a function of it.</summary>
    private T Run<T>(LinkRequest request, string function, params object[] arguments)
    {
        string path = Path.Combine(_directory, "program.dll");
        Assert.Equal(0, CompileCommand.Run(request, new CompilerOptions { AssemblyName = "program" }, executable: null, path, NullLogger.Instance));

        var context = new AssemblyLoadContext("machine-code", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
            return (T)assembly.GetType("program.Exports")!.GetMethod(function)!.Invoke(null, arguments)!;
        }
        finally
        {
            context.Unload();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnObjectIsLinkedLikeAnyOther(bool inArchive)
    {
        var request = new LinkRequest { AddressModel = AddressModel.Host };
        request.Exports.Add("twice");
        request.Inputs.Add(new InputSource("c.bc", IsArchive: false, WholeArchive: true, [new InputMember("c.bc", Compile(Caller))]));
        var member = new InputMember("added.o", Assemble(Added));
        request.Inputs.Add(new InputSource(inArchive ? "lib.a" : "added.o", IsArchive: inArchive, WholeArchive: !inArchive, [member]));

        Assert.Equal(42L, Run<long>(request, "twice", 21L));
    }

    [Fact]
    public void WhatAnObjectDefinesThatIsLeftOutIsMissing()
    {
        var request = new LinkRequest { MachineCode = MachineCodeMode.Skip };
        request.Exports.Add("twice");
        request.Inputs.Add(new InputSource("c.bc", IsArchive: false, WholeArchive: true, [new InputMember("c.bc", Compile(Caller))]));
        request.Inputs.Add(new InputSource("added.o", IsArchive: false, WholeArchive: true, [new InputMember("added.o", Assemble(Added))]));

        // (a function that nothing defines is one that the host has to give)
        var program = request.Link(NullLogger.Instance);
        Assert.True(program.Modules.SelectMany(static m => m.Functions).Single(static f => f.Name == "added").IsDeclaration);
    }

    [Fact]
    public void ADamagedObjectIsAnErrorWhereItIsLinked()
    {
        var request = new LinkRequest();
        request.Inputs.Add(new InputSource("other.o", IsArchive: false, WholeArchive: true, [new InputMember("other.o", Assemble(Assembly)[..^1])]));

        var error = Assert.Throws<LinkException>(() => request.Link(NullLogger.Instance));
        Assert.StartsWith("other.o cannot be read: ", error.Message, StringComparison.Ordinal);
        Assert.StartsWith("--machine-code skip ", request.AdviceFor(error), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANameThatCHasTooIsAnErrorThatSaysWhatToDo(bool isLinked)
    {
        var request = new LinkRequest { MachineCode = isLinked ? MachineCodeMode.Lift : MachineCodeMode.Skip };
        request.Exports.Add("twice");
        request.Inputs.Add(new InputSource("c.bc", IsArchive: false, WholeArchive: true, [new InputMember("c.bc", Compile("long added(long a, long b) { return a + b; }" + Caller))]));
        request.Inputs.Add(new InputSource("added.o", IsArchive: false, WholeArchive: true, [new InputMember("added.o", Assemble(Added))]));

        var error = Record.Exception(() => request.Link(NullLogger.Instance));
        Assert.Equal(isLinked ? "duplicate symbol: added (in c.bc and in added.o)" : null, error?.Message);
        Assert.Equal(isLinked, error is not null && request.AdviceFor(error) is not null);
    }

    /// <summary>The advice there is where a program cannot be linked with an object, or not compiled.</summary>
    private static string? AdviceFor(string source, byte[] other, string export)
    {
        var request = RequestFor(source, exports: export);
        request.Inputs.Add(new InputSource("other.o", IsArchive: false, WholeArchive: true, [new InputMember("other.o", other)]));
        var error = Assert.ThrowsAny<Exception>(() => Compiler.Compiler.Compile(request.Link(NullLogger.Instance), new CompilerOptions { AssemblyName = "program" }, Stream.Null));
        Assert.True(error is LinkException or CompileException, error.ToString());
        return request.AdviceFor(error);
    }

    [Fact]
    public void AnErrorHasAdviceWhereAllOfItIsOfMachineCode()
    {
        // Relocations in data that are not supported: of a kind that is not, and of an address where there is no room for one
        foreach (string value in (string[])[".reloc ., R_AARCH64_PLT32, added\n.word 0", ".hword table"])
        {
            Assert.StartsWith("--machine-code skip ", AdviceFor(Caller, Assemble($"{Added}\n.data\n.globl table\ntable: {value}"), "twice"), StringComparison.Ordinal);
        }

        // A name that C has twice
        Assert.Null(AdviceFor("int f(void) { return 1; }", Compile("int f(void) { return 2; }"), "f"));

        // A name for the host that is only in an object, without which it is none
        Assert.Null(AdviceFor(Caller, Assemble(Added + "\n.globl other\nother: ret"), "other"));

        // An instruction that is not translated, by itself and with something of C that is not compiled either
        Assert.StartsWith("--machine-code-missing trap ", AdviceFor("long level(void); long f(void) { return level(); }", Assemble(Unfinished), "f"), StringComparison.Ordinal);
        Assert.Null(AdviceFor("long level(void); long f(void) { __asm__(\"no_such_instruction\"); return level(); }", Assemble(Unfinished), "f"));
    }

    [Fact]
    public void ALinkerCommandKeepsWhatIsAskedOfMachineCode()
    {
        string c = Write("c.o", Compile(Caller + " long level(void); long other(void) { return level(); }"));
        string assembly = Write("added.o", Assemble(Unfinished));
        string bundle = Path.Combine(_directory, "linked");

        Assert.Equal(0, LdCommand.Run(["--machine-code-missing", "trap", "--export=twice", "--export=other", "-o", bundle, c, assembly]));
        var request = LinkBundle.Read(bundle);
        Assert.Equal((MachineCodeMode.Lift, MissingMachineCode.Trap), (request.MachineCode, request.MissingMachineCode));
        request.AddressModel = AddressModel.Host;
        Assert.Equal(42L, Run<long>(request, "twice", 21L));

        Assert.Equal(0, LdCommand.Run(["--machine-code", "lift", "--export=twice", "-o", bundle, c, assembly]));
        request = LinkBundle.Read(bundle);
        Assert.Equal((MachineCodeMode.Lift, MissingMachineCode.Error), (request.MachineCode, request.MissingMachineCode));

        Assert.Equal(0, LdCommand.Run(["--machine-code=skip", "--export=twice", "-o", bundle, c, assembly]));
        Assert.Equal(MachineCodeMode.Skip, LinkBundle.Read(bundle).MachineCode);
    }

    [Fact]
    public void ALinkThatSaysNothingOfMachineCodeIsOfAVersionThatLeftItOut()
    {
        string bundle = Path.Combine(_directory, "linked");
        Assert.Equal(0, LdCommand.Run(["--export=f", "-o", bundle, Write("c.o", CProgram)]));

        // (empty lines in the place of the one that says it, as the bundle has the length of what is in it)
        byte[] content = File.ReadAllBytes(bundle);
        int at = content.AsSpan().IndexOf("machine-code lift\n"u8);
        Assert.True(at > 0);
        content.AsSpan(at, "machine-code lift\n".Length).Fill((byte)'\n');
        File.WriteAllBytes(bundle, content);
        Assert.Equal(MachineCodeMode.Skip, LinkBundle.Read(bundle).MachineCode);
    }

    [Theory]
    [InlineData("--machine-code=raise")]
    [InlineData("--machine-code-missing=ignore")]
    public void ALinkerCommandRefusesOtherValues(string option) =>
        Assert.Equal(1, LdCommand.Run([option, "-o", Path.Combine(_directory, "linked"), Write("c.o", CProgram)]));

    [Fact]
    public void WhatIsNotTranslatedIsAnErrorOrATrap()
    {
        LinkRequest Request(MissingMachineCode missing)
        {
            var request = new LinkRequest { MissingMachineCode = missing, AddressModel = AddressModel.Host };
            request.Exports.AddRange(["twice", "other"]);
            request.Inputs.Add(new InputSource("c.bc", IsArchive: false, WholeArchive: true, [new InputMember("c.bc", Compile(Caller + " long level(void); long other(void) { return level(); }"))]));
            request.Inputs.Add(new InputSource("added.o", IsArchive: false, WholeArchive: true, [new InputMember("added.o", Assemble(Unfinished))]));
            return request;
        }

        string path = Path.Combine(_directory, "refused.dll");
        Assert.Equal(1, CompileCommand.Run(Request(MissingMachineCode.Error), new CompilerOptions { AssemblyName = "program" }, executable: null, path, NullLogger.Instance));
        Assert.False(File.Exists(path));

        var refused = Request(MissingMachineCode.Error);
        var program = refused.Link(NullLogger.Instance);
        var error = Assert.Throws<CompileException>(() => Compiler.Compiler.Compile(program, new CompilerOptions { AssemblyName = "program" }, Stream.Null));
        Assert.StartsWith("--machine-code-missing trap ", refused.AdviceFor(error), StringComparison.Ordinal);

        Assert.Equal(42L, Run<long>(Request(MissingMachineCode.Trap), "twice", 21L));
    }

    // ---- Assembly in C ----

    private const string Reversing =
        """
        unsigned long reversed(unsigned long v) { __asm__("rbit %0, %0" : "+r"(v)); return v; }
        int is_zero(int v) { __asm__ goto("cbz %w0, %l1" : : "r"(v) : : zero); return 0; zero: return 1; }
        """;

    private static LinkRequest RequestFor(string source, MachineCodeMode mode = MachineCodeMode.Lift, params string[] exports)
    {
        var request = new LinkRequest { MachineCode = mode, AddressModel = AddressModel.Host };
        request.Exports.AddRange(exports);
        request.Inputs.Add(new InputSource("c.bc", IsArchive: false, WholeArchive: true, [new InputMember("c.bc", Compile(source))]));
        return request;
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("default<O2>", false)]
    [InlineData(null, true)]
    public void InlineAssemblyIsTranslatedInEitherCase(string? linkedPasses, bool withoutObjects)
    {
        LinkRequest Request()
        {
            var request = RequestFor(Reversing, withoutObjects ? MachineCodeMode.Skip : MachineCodeMode.Lift, "reversed", "is_zero");
            request.LinkedPasses = linkedPasses;
            return request;
        }

        Assert.Equal(1L << 62, Run<long>(Request(), "reversed", 2L));
        Assert.Equal(1, Run<int>(Request(), "is_zero", 0));
        Assert.Equal(0, Run<int>(Request(), "is_zero", 5));
    }

    [Fact]
    public void ALinkerCommandLeavesInlineAssemblyForTheCompiler()
    {
        string bundle = Path.Combine(_directory, "linked");
        Assert.Equal(0, LdCommand.Run(["--export=reversed", "-o", bundle, Write("c.o", Compile(Reversing))]));
        var request = LinkBundle.Read(bundle);
        request.AddressModel = AddressModel.Host;
        Assert.Equal(1L << 62, Run<long>(request, "reversed", 2L));
    }

    [Fact]
    public void AssemblyBetweenFunctionsIsLinkedWhereMachineCodeIs()
    {
        const string source = "__asm__(\".globl added\\nadded: add x0, x0, x1\\nret\"); " + Caller;
        Assert.Equal(42L, Run<long>(RequestFor(source, MachineCodeMode.Lift, "twice"), "twice", 21L));

        var program = RequestFor(source, MachineCodeMode.Skip, "twice").Link(NullLogger.Instance);
        Assert.True(program.Modules.SelectMany(static m => m.Functions).Single(static f => f.Name == "added").IsDeclaration);
    }

    [Fact]
    public void VersionsOfALibrarysFunctionsMeanNothing()
    {
        // (as in liblzma: the versions are for the linker that makes a shared library)
        const string source =
            """
            long twice_old(long v) { return v; }
            __asm__(".symver twice_old, twice@LIB_1.0 // the old one; it stays");
            long twice_new(long v) { return v + v; }
            __asm__(".text; .symver twice_new, twice@@LIB_2.0");
            """;
        Assert.Equal(42L, Run<long>(RequestFor(source, exports: "twice_new"), "twice_new", 21L));
    }

    [Theory]
    [InlineData("added")]
    [InlineData("in_c")]
    public void AMemberOfAnArchiveIsItsCAndItsAssembly(string wanted)
    {
        // What nothing asks for by its name is in the program because the rest of its file is
        var request = RequestFor($"void {wanted}(void); void f(void) {{ {wanted}(); }}", MachineCodeMode.Lift, "f");
        byte[] member = Compile(
            """
            __asm__(".globl added\nadded: ret");
            void in_c(void) { }
            """);
        byte[] other = Compile("__asm__(\".globl unused\\nunused: ret\"); void not_used(void) { }");
        request.Inputs.Add(new InputSource("lib.a", IsArchive: true, WholeArchive: false, [new InputMember("lib.a(other.o)", other), new InputMember("lib.a(member.o)", member)]));

        string[] files = [.. request.Link(NullLogger.Instance).Modules.Select(static m => m.Name).Where(static name => name.StartsWith("lib.a", StringComparison.Ordinal))];
        Assert.Equal(["lib.a(member.o)", "lib.a(member.o)"], files);
    }
}
