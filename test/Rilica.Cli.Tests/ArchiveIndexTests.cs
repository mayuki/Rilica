using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Rilica.Linker;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests;

public sealed class ArchiveIndexTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rilica-index-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static byte[] Compile(string code) => Clang.CompileToBitcode(code, Clang.TripleAArch64, []);

    private string Archive(params byte[][] objects)
    {
        string path = Path.Combine(_directory, "libtest.a");
        using var stream = File.Create(path);
        stream.Write("!<arch>\n"u8);
        foreach (byte[] data in objects)
        {
            // File names can repeat. Only the member's position identifies its object.
            stream.Write(Encoding.ASCII.GetBytes($"{"same.o/",-16}{0,-12}{0,-6}{0,-6}{"100644",-8}{data.Length,-10}`\n"));
            stream.Write(data);
            if (data.Length % 2 != 0)
            {
                stream.WriteByte((byte)'\n');
            }
        }

        return path;
    }

    private static LinkRequest Request(string path, bool whole = false)
    {
        var request = new LinkRequest { UseArchiveIndexes = true };
        request.Exports.Add("root");
        request.Inputs.Add(InputSource.Read(path, whole));
        return request;
    }

    [Fact]
    public void OnlySelectedMembersAreParsedEvenWithDuplicateNamesAndBackwardReferences()
    {
        string path = Archive(
            Compile("int leaf(void) { return 7; }"),
            Compile("int unused(void) { return 8; }"),
            Compile("extern int leaf(void); int root(void) { return leaf(); }"));
        ArchiveIndex.Create(path);
        var request = Request(path);
        var inputs = request.Load(NullLogger.Instance);
        var input = Assert.Single(inputs);
        Assert.Empty(input.Modules);
        var index = Assert.IsType<ArchiveIndex>(input.Source.Index);
        Assert.Equal(0, index.LoadedCount);
        Assert.Equal(ProgramTarget.AArch64Linux, InputFiles.TargetOf(inputs));
        var program = request.Link(inputs, NullLogger.Instance);
        Assert.Equal(2, index.LoadedCount);
        Assert.Equal("root", Assert.Single(program.FunctionExports).Name);
        Assert.DoesNotContain(program.Modules, m => m.Functions.Any(f => f.Name == "unused"));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("stale")]
    [InlineData("corrupt")]
    [InlineData("truncated")]
    [InlineData("whole")]
    [InlineData("disabled")]
    [InlineData("skip")]
    [InlineData("lto")]
    public void InapplicableIndexesLeaveTheOrdinaryReaderInCharge(string reason)
    {
        string path = Archive(Compile("int root(void) { return 1; }"));
        string sidecar = path + ".rilica-index";
        if (reason != "absent")
        {
            ArchiveIndex.Create(path);
        }

        if (reason == "stale")
        {
            Archive(Compile("int root(void) { return 2; }"));
        }
        else if (reason == "corrupt")
        {
            byte[] data = File.ReadAllBytes(sidecar);
            data[^1] ^= 1;
            File.WriteAllBytes(sidecar, data);
        }
        else if (reason == "truncated")
        {
            File.WriteAllBytes(sidecar, [1, 2, 3]);
        }

        var request = Request(path, whole: reason == "whole");
        if (reason == "skip")
        {
            request.MachineCode = MachineCodeMode.Skip;
        }
        else if (reason == "lto")
        {
            request.LinkedPasses = "default<O2>";
        }

        request.UseArchiveIndexes = reason != "disabled";
        var inputs = request.Load(NullLogger.Instance);
        var input = Assert.Single(inputs);
        Assert.Null(input.Source.Index);
        Assert.Single(input.Modules);
        Assert.Single(request.Link(inputs, NullLogger.Instance).FunctionExports);
        Assert.Equal(reason != "absent", File.Exists(sidecar));
    }

    [Fact]
    public void AnAddressModelSpecificMemberTakesPriorityOverTheGenericDefinition()
    {
        string path = Archive(
            Compile("int root(void) { return 0; }"),
            Compile("""__asm__(".ident \"rilica.address-model=host\""); int root(void) { return 1; }"""));
        ArchiveIndex.Create(path);
        foreach (var model in new[] { AddressModel.Isolated, AddressModel.Host })
        {
            var request = Request(path);
            request.AddressModel = model;
            var inputs = request.Load(NullLogger.Instance);
            var linked = request.Link(inputs, NullLogger.Instance);
            var provider = Assert.Single(linked.Modules, m => m.Functions.Any(f => f.Name == "root"));
            Assert.Equal(model == AddressModel.Host, provider.ModuleAsm.Contains("rilica.address-model=host", StringComparison.Ordinal));
            Assert.Equal(1, inputs[0].Source.Index!.LoadedCount);
        }
    }

    [Fact]
    public void IndexCommandLeavesTheArchiveAndCompiledAssemblyUnchanged()
    {
        static int Run(params string[] args) => (int)typeof(CompileCommand).Assembly.EntryPoint!.Invoke(null, [args])!;

        string path = Archive(Compile("int root(void) { return 42; }"), Compile("int unused(void) { return 8; }"));
        string output = Path.Combine(_directory, "test.dll");
        byte[] original = File.ReadAllBytes(path);
        Assert.Equal(0, Run("compile", path, "--export", "root", "-o", output));
        byte[] expected = File.ReadAllBytes(output);
        Assert.Equal(0, Run("index", path));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.True(File.Exists(path + ".rilica-index"));
        File.Delete(output);
        Assert.Equal(0, Run("compile", path, "--export", "root", "-o", output));
        Assert.Equal(expected, File.ReadAllBytes(output));
        File.Delete(output);
        Assert.Equal(0, Run("compile", path, "--no-archive-index", "--export", "root", "-o", output));
        Assert.Equal(expected, File.ReadAllBytes(output));
    }

    [Fact]
    public void RejectsAMixedArchiveWithoutWritingAnIndex()
    {
        string path = Archive(Compile("int root(void) { return 0; }"), "not bitcode"u8.ToArray());
        Assert.Throws<LinkException>(() => ArchiveIndex.Create(path));
        Assert.False(File.Exists(path + ".rilica-index"));
    }
}
