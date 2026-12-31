using System.Text.Json.Nodes;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>What the tool says where the system has not all that libLLVM needs.</summary>
public sealed class LlvmLibraryTests : IDisposable
{
    private readonly CommandLine _commandLine = new();

    public void Dispose() => _commandLine.Dispose();

    [Fact]
    public void NamesTheLibraryThatIsNotThere()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The libLLVM of other systems needs nothing that is to be installed.");
        Directory.CreateDirectory(_commandLine.At("tool"));
        foreach (string file in Directory.GetFiles(Path.GetDirectoryName(CommandLine.Tool)!))
        {
            string copy = Path.Combine(_commandLine.At("tool"), Path.GetFileName(file));
            if (Path.GetFileName(file) != "libLLVM.so")
            {
                File.Copy(file, copy);
                continue;
            }

            // A libLLVM for which a library that it needs is missing, as libz3 is on a system that nobody has prepared
            byte[] library = File.ReadAllBytes(file);
            var needed = library.AsSpan(library.AsSpan().IndexOf("libz3.so.4\0"u8));
            "libz9"u8.CopyTo(needed);
            File.WriteAllBytes(copy, library);
        }

        // (the binding would take an LLVM of the system, of the same version, before the one beside the tool)
        string settings = Path.Combine(_commandLine.At("tool"), "rilica.runtimeconfig.json");
        var configuration = JsonNode.Parse(File.ReadAllText(settings))!;
        configuration["runtimeOptions"]!["configProperties"]!["LLVMSharp.Interop.DisableResolveLibraryHook"] = true;
        File.WriteAllText(settings, configuration.ToJsonString());

        File.WriteAllText(_commandLine.At("empty.ll"), "define void @f() { ret void }");
        var result = _commandLine.Run(CommandLine.Dotnet, [], [Path.Combine("tool", Path.GetFileName(CommandLine.Tool)), "library", "empty.ll", "--list"]);
        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith("rilica: error: libLLVM cannot be loaded: libz9.so.4: ", result.Error);
        Assert.Contains("apt-get install libz3-4", result.Error);
        Assert.Single(result.Error.TrimEnd().Split('\n'));
    }
}
