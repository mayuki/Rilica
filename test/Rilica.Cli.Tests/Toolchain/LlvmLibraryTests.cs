using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>The libLLVM beside the tool, and what the tool says where the system has not all that it needs.</summary>
public sealed class LlvmLibraryTests : IDisposable
{
    private readonly CommandLine _commandLine = new();

    public void Dispose() => _commandLine.Dispose();

    /// <summary>Runs the copy of the tool.</summary>
    private CommandLine.Result RunCopy(params string[] arguments) =>
        _commandLine.Run(CommandLine.Dotnet, [("RILICA_HOME", _commandLine.At("home"))], [Path.Combine("tool", Path.GetFileName(CommandLine.Tool)), .. arguments]);

    /// <summary>Makes a copy of the tool that takes no other libLLVM than the one beside it.</summary>
    /// <param name="isComplete">Whether the system seems to have all that libLLVM needs, which it has on a machine for these tests.</param>
    private void CopyTool(bool isComplete = false)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The libLLVM of other systems needs nothing that is to be installed.");
        Directory.CreateDirectory(_commandLine.At("tool"));
        foreach (string file in Directory.GetFiles(Path.GetDirectoryName(CommandLine.Tool)!))
        {
            string copy = Path.Combine(_commandLine.At("tool"), Path.GetFileName(file));
            if (isComplete || Path.GetFileName(file) != "libLLVM.so")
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
    }

    /// <remarks>It needs libxml2.so.16, which Ubuntu 24.04 and Debian 13 do not have. The tool has one of its own.</remarks>
    [Fact]
    public void IsLoadedWhereThereIsNoLibxml2()
    {
        CopyTool(isComplete: true);
        Assert.True(File.Exists(_commandLine.At("tool/libxml2.so.16")) || RuntimeInformation.OSArchitecture != Architecture.X64);
        File.WriteAllText(_commandLine.At("empty.ll"), "define void @f() { ret void }");
        var result = RunCopy("library", "empty.ll", "--list");
        Assert.Equal((0, ""), (result.ExitCode, result.Error));
    }

    /// <remarks>rustup has macOS look for the libraries of whatever its cargo starts in rustc's directory too, where the LLVM can be of another version.</remarks>
    [Fact]
    public void IsNotTheOneOfRustc()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Elsewhere that of rustc has another name.");
        File.WriteAllText(_commandLine.At("empty.c"), "");
        File.WriteAllText(_commandLine.At("empty.ll"), "define void @f() { ret void }");
        Directory.CreateDirectory(_commandLine.At("rustc"));
        _commandLine.Run("/usr/bin/cc", [], "-dynamiclib", "-o", "rustc/libLLVM.dylib", "empty.c").Succeeded();
        var result = _commandLine.RilicaWith([("DYLD_FALLBACK_LIBRARY_PATH", _commandLine.At("rustc"))], "library", "empty.ll", "--list");
        Assert.Equal((0, ""), (result.ExitCode, result.Error));
    }

    [Fact]
    public void NamesTheLibraryThatIsNotThere()
    {
        CopyTool();
        File.WriteAllText(_commandLine.At("empty.ll"), "define void @f() { ret void }");
        var result = RunCopy("library", "empty.ll", "--list");
        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith("rilica: error: libLLVM cannot be loaded: libz9.so.4: ", result.Error);
        Assert.Contains("apt-get install libz3-4 libedit2 libffi8", result.Error);
        Assert.Single(result.Error.TrimEnd().Split('\n'));
    }

    /// <remarks>A <c>configure</c> script would report a library that is missing instead, because it hides why its test programs do not link.</remarks>
    [Fact]
    public void StopsABuildBeforeItStarts()
    {
        CopyTool();
        string started = _commandLine.At("started");

        // (not `cargo build`, which looks at the version of the machine's rustc before)
        foreach (string[] arguments in (string[][])[["env"], ["env", "touch", started], ["make", $"--eval=$(shell touch {started})"], ["cargo", "--version"]])
        {
            var result = RunCopy(arguments);
            Assert.Equal((1, ""), (result.ExitCode, result.Output));
            Assert.StartsWith($"rilica {arguments[0]}: error: libLLVM cannot be loaded: libz9.so.4: ", result.Error);
            Assert.Contains("apt-get install libz3-4 libedit2 libffi8", result.Error);
            Assert.Single(result.Error.TrimEnd().Split('\n'));
            Assert.False(File.Exists(started));
        }
    }
}
