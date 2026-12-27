using Rilica.IR;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

/// <summary>Objects of machine code among the inputs: nothing is made of them yet, and what they are is told.</summary>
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

    private static byte[] CProgram => Clang.CompileToBitcode("int f(int v) { return v + 1; }", Clang.TripleAArch64, []);

    /// <summary>Links a program of C with another object, and gives back what the link warns of.</summary>
    private static List<string> WarningsFor(byte[] other, bool inArchive = false)
    {
        var log = new WarningLog();
        var request = new LinkRequest { ExportAll = true };
        request.Inputs.Add(new InputSource("c.bc", IsArchive: false, WholeArchive: true, [new InputMember("c.bc", CProgram)]));
        request.Inputs.Add(inArchive
            ? new InputSource("lib.a", IsArchive: true, WholeArchive: false, [new InputMember("lib.a(other.o)", other)])
            : new InputSource("other.o", IsArchive: false, WholeArchive: true, [new InputMember("other.o", other)]));

        var program = request.Link(log);

        // The link is what it is without it
        Assert.Equal(["f"], program.Modules.SelectMany(static m => m.Functions).Where(static f => !f.IsDeclaration).Select(static f => f.Name));
        return log.Messages;
    }

    [Fact]
    public void ALinkTellsOfMachineCodeAndGoesOnWithoutIt()
    {
        Assert.Equal(
            ["other.o is an object for AArch64 with 2 functions, whose machine code is not translated yet, and is left out of the link"],
            WarningsFor(Assemble(Assembly)));
        Assert.Equal(
            ["lib.a(other.o) is an object for AArch64 with 1 function, whose machine code is not translated yet, and is left out of the link"],
            WarningsFor(Assemble(".globl one\none: ret"), inArchive: true));
    }

    [Fact]
    public void ALinkTellsWhatElseItLeavesOut()
    {
        Assert.Equal(["other.o is an object for x86-64, and is left out of the link"], WarningsFor(Assemble("nop", "x86_64-unknown-linux-gnu")));
        Assert.Equal(["other.o is neither LLVM IR nor an object of assembly, and is left out of the link"], WarningsFor([0, 1, 2, 3, 4]));

        string damaged = Assert.Single(WarningsFor(Assemble(Assembly)[..^1]));
        Assert.StartsWith("other.o is an object for AArch64 that cannot be read (", damaged, StringComparison.Ordinal);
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
}
