using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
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

    /// <summary>The directory, by way of no link, as a process sees it that runs there (on macOS, <c>/var</c> is one).</summary>
    public string Directory { get; } = FileSystem.PathWithoutLinks(System.IO.Directory.CreateTempSubdirectory("rilica-toolchain-").FullName);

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
        // Linux runs no file that some process has open for writing, and a process that another test starts just now has all files
        // of this one for a moment. So another program writes the script
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(At(name))!);
        string written = At($"{Guid.NewGuid():n}");
        FileSystem.WriteScript(written, $"#!/bin/sh\n{text}\n");
        File.Delete(At(name));
        Run("cp", [], written, At(name)).Succeeded();
        File.Delete(written);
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

        using var process = Start(start);
        process.StandardInput.Close();
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        process.WaitForExit();
        return new Result(process.ExitCode, output.Result, error.Result);
    }

    /// <summary>Starts a process, also of a script that this process has just written (see <see cref="Script"/>).</summary>
    private static Process Start(ProcessStartInfo start)
    {
        const int fileIsBusy = 26, tries = 100;
        for (int i = 0; ; i++)
        {
            try
            {
                return Process.Start(start)!;
            }
            catch (Win32Exception e) when (e.NativeErrorCode == fileIsBusy && OperatingSystem.IsLinux() && i < tries)
            {
                Thread.Sleep(10);
            }
        }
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

    /// <summary>The names of the functions that an assembly shows.</summary>
    public string[] ExportsOf(string assembly, string? @namespace = null)
    {
        var context = new AssemblyLoadContext("library", isCollectible: true);
        try
        {
            var type = context.LoadFromStream(new MemoryStream(File.ReadAllBytes(At(assembly))))
                .GetType($"{@namespace ?? Path.GetFileNameWithoutExtension(assembly)}.Exports", throwOnError: true)!;
            return [.. type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(static method => method.Name).Order(StringComparer.Ordinal)];
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>Calls a library as a program of C# does that has nothing but its file, and returns the text that the statements return.</summary>
    /// <param name="statements">The statements, for which the namespace of the library is imported.</param>
    public string Use(string assembly, string statements)
    {
        byte[] library = File.ReadAllBytes(At(assembly));
        byte[] user = CSharp.CompileLibrary(
            "User",
            $$"""
            using System;
            using System.Runtime.InteropServices;
            using {{Path.GetFileNameWithoutExtension(assembly)}};
            public static class User
            {
                public static unsafe string Run()
                {
                    {{statements}}
                }
            }
            """,
            library);
        var context = new AssemblyLoadContext("user", isCollectible: true);
        try
        {
            context.LoadFromStream(new MemoryStream(library));
            return (string)context.LoadFromStream(new MemoryStream(user)).GetType("User")!.GetMethod("Run")!.Invoke(null, null)!;
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    /// Runs <c>rilica ld.lld</c> in this process. The words are those of a line that clang wrote, in which <c>&lt;sysroot></c> and
    /// <c>&lt;dir></c> stand for the directories.
    /// </summary>
    public (int ExitCode, string Output, string Error) Link(string line) => Link(line.Split(' '));

    /// <summary>The same with words that can have spaces, as the path of a clang in <c>Program Files</c>.</summary>
    /// <inheritdoc cref="Link(string)"/>
    public (int ExitCode, string Output, string Error) Link(IEnumerable<string> words)
    {
        Assert.SkipWhen(MuslSysroot.Path is null, NoSysroot);
        var (output, error) = (new StringWriter(), new StringWriter());
        string[] arguments = [.. words.Select(word => word.Replace("<sysroot>", MuslSysroot.Path).Replace("<dir>", Directory))];
        return (GnuLdCommand.Run(arguments, output, error), output.ToString(), error.ToString());
    }

    /// <summary>Links what can be linked, without a word.</summary>
    public void Links(string line) => Assert.Equal((0, "", ""), Link(line));

    /// <summary>The error of a link that fails.</summary>
    public string ErrorOfLink(string line)
    {
        var (exitCode, output, error) = Link(line);
        Assert.Equal((1, ""), (exitCode, output));
        Assert.StartsWith("rilica ld.lld: error: ", error);
        return error["rilica ld.lld: error: ".Length..].TrimEnd();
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
