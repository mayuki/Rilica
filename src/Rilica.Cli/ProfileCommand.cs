using System.ComponentModel;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using Rilica.Compiler.Profiles;

namespace Rilica.Cli;

/// <summary>
/// <c>rilica profile</c>: runs a command that runs an assembly on .NET, which counts how often each way through its methods is taken, and writes the
/// counts as the profile that Native AOT compiles the assembly by.
/// </summary>
internal static class ProfileCommand
{
    /// <summary>The exit code of a shell for a program that it cannot start.</summary>
    private const int ExitCodeOfNoProgram = 127;

    /// <param name="command">The command and its arguments.</param>
    /// <returns>The exit code of the command, or 1 if there is no profile.</returns>
    public static int Run(string assemblyPath, string profilePath, string[] command)
    {
        var directory = Directory.CreateTempSubdirectory("rilica-profile-");
        try
        {
            byte[] assembly = File.ReadAllBytes(assemblyPath);
            if (!IsAssembly(assembly))
            {
                Console.Error.WriteLine($"rilica: error: {assemblyPath} is no assembly");
                return 1;
            }

            // (the command may take long, and its counts would be lost)
            if (Path.GetDirectoryName(Path.GetFullPath(profilePath)) is { } target && !Directory.Exists(target))
            {
                Console.Error.WriteLine($"rilica: error: cannot write {profilePath}: there is no directory {target}");
                return 1;
            }

            string counts = Path.Combine(directory.FullName, "counts.txt");
            var start = new ProcessStartInfo(command[0], command[1..]) { UseShellExecute = false };
            foreach (var (name, value) in MeasuredProfile.VariablesOf(counts))
            {
                start.Environment[name] = value;
            }

            // Ctrl+C ends a command such as a server, which has it from the terminal as well. Its counts are written then
            ConsoleCancelEventHandler stays = static (_, pressed) => pressed.Cancel = true;
            Console.CancelKeyPress += stays;
            int exitCode;
            try
            {
                using var process = Process.Start(start)!;
                process.WaitForExit();
                exitCode = process.ExitCode;
            }
            finally
            {
                Console.CancelKeyPress -= stays;
            }

            if (!File.Exists(counts))
            {
                Console.Error.WriteLine(
                    $"rilica: error: {command[0]} wrote no counts (exit code {exitCode}). It is to run {Path.GetFileName(assemblyPath)} on .NET, and .NET writes them when the process comes to its end: not when it is killed or crashes");
                return 1;
            }

            using var profile = new MemoryStream();
            int methods;
            using (var reader = new StreamReader(counts))
            {
                methods = MeasuredProfile.Write(assembly, reader, profile);
            }

            if (methods == 0)
            {
                Console.Error.WriteLine(
                    $"rilica: error: no method of {assemblyPath} was counted. Of several processes of .NET the counts are those of the last to end (`dotnet run` is one itself: run the application by `dotnet NAME.dll`), and the assembly that runs is to be this very file. And .NET counts only methods in which there is a choice of ways");
                return 1;
            }

            File.WriteAllBytes(profilePath, profile.ToArray());
            Console.Error.WriteLine($"rilica: {profilePath} has the counts of {methods} methods");
            return exitCode;
        }
        catch (Win32Exception e)
        {
            Console.Error.WriteLine($"rilica: error: cannot run {command[0]}: {e.Message}");
            return ExitCodeOfNoProgram;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"rilica: error: {e.Message}");
            return 1;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static bool IsAssembly(byte[] image)
    {
        try
        {
            using var file = new PEReader(new MemoryStream(image));
            return file.HasMetadata;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }
}
