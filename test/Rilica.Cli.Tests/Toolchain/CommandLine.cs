using System.Diagnostics;
using System.Text;
using Rilica.Cli.Toolchain;
using Rilica.TestSupport;

namespace Rilica.Cli.Tests.Toolchain;

/// <summary>Runs commands in a directory of a test's own: the tool as a process, clang, and what they make.</summary>
/// <remarks>
/// The tool is a process here and no call of its entry point. What it writes to its standard streams is part of what is
/// tested, and tests that run at once share those of their process.
/// </remarks>
public sealed class CommandLine : IDisposable
{
    public const string NoSysroot = "The sysroot of musl is not there (eng/musl/build.sh builds it).";

    public string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("rilica-toolchain-").FullName;

    public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);

    /// <summary>The path of a file of the directory.</summary>
    public string At(string name) => Path.Combine(Directory, name);

    /// <summary>The names of the files of the directory.</summary>
    public string[] Files => [.. System.IO.Directory.GetFiles(Directory).Select(static path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    /// <summary>What runs an assembly.</summary>
    public static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";

    /// <summary>The tool, which is beside the tests.</summary>
    public static string Tool { get; } = typeof(CompileCommand).Assembly.Location;

    /// <summary>What a process ended with, and what it wrote.</summary>
    public sealed record Result(int ExitCode, string Output, string Error)
    {
        /// <summary>The lines of the standard output.</summary>
        public string[] Lines => Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        /// <summary>Fails with what the process wrote where it did not end well.</summary>
        public Result Succeeded()
        {
            Assert.True(ExitCode == 0, $"{ExitCode}\n{Output}\n{Error}");
            return this;
        }
    }

    /// <summary>Runs the tool in the directory, with the sysroot that the tests have.</summary>
    public Result Rilica(params string[] arguments) => RilicaWith([], arguments);

    /// <summary>Runs the tool with variables of the environment; one that is null is not there.</summary>
    public Result RilicaWith((string Name, string? Value)[] environment, params string[] arguments) =>
        Run(Dotnet, [("RILICA_MUSL_SYSROOT", MuslSysroot.Path), ("RILICA_CLANG", Clang.Path), ("RILICA_HOME", At("home")), .. environment], [Tool, .. arguments]);

    /// <summary>Writes a script that can be run.</summary>
    public string Script(string name, string text)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(At(name))!);
        FileSystem.WriteScript(At(name), $"#!/bin/sh\n{text}\n");
        return At(name);
    }

    /// <summary>Runs a command in the directory.</summary>
    public Result Run(string command, (string Name, string? Value)[] environment, params string[] arguments)
    {
        var start = new ProcessStartInfo(command, arguments)
        {
            WorkingDirectory = Directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        process.WaitForExit();
        return new Result(process.ExitCode, output.Result, error.Result);
    }

    /// <summary>
    /// Compiles C for the sysroot as a build does that is told where it is, and returns the object's name. The bitcode is that
    /// of <c>-flto=full</c>.
    /// </summary>
    public string Compile(string name, string source, params string[] options)
    {
        Assert.SkipWhen(MuslSysroot.Path is null, NoSysroot);
        string input = Path.ChangeExtension(name, ".c");
        File.WriteAllText(At(input), source);

        // (clang 18 takes the headers of a GCC for the same processor before the sysroot's, if it finds one)
        Run(Clang.Path!, [], [$"--target={Clang.TripleAArch64}", $"--sysroot={MuslSysroot.Path}", $"--gcc-toolchain={MuslSysroot.Path}", "-flto=full", "-O2", "-c", input, "-o", name, .. options]).Succeeded();
        return name;
    }

    /// <summary>Makes an archive of files of the directory.</summary>
    public string Archive(string name, params string[] members)
    {
        using var stream = File.Create(At(name));
        stream.Write("!<arch>\n"u8);
        foreach (string member in members)
        {
            byte[] data = File.ReadAllBytes(At(member));
            stream.Write(Encoding.ASCII.GetBytes($"{member + "/",-16}{0,-12}{0,-6}{0,-6}{"100644",-8}{data.Length,-10}`\n"));
            stream.Write(data);
            if (data.Length % 2 != 0)
            {
                stream.WriteByte((byte)'\n');
            }
        }

        return name;
    }
}
