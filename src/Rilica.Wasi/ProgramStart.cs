using System.Collections;
using Rilica.Runtime;

namespace Rilica.Wasi;

/// <summary>
/// Runs a program as the process that it is in: <c>rilica compile --executable</c> has the <c>Main</c> of the assembly
/// call this. The program has the arguments, the environment variables and the standard streams of the process, whose
/// current directory is its <c>/</c>, and the process ends with its exit code.
/// </summary>
/// <remarks>
/// A program that is to have another host, or other directories, has a type of its own in the place of this one
/// (<c>rilica compile --main TYPE,ASSEMBLY</c>), with a method <c>Run</c> of the same parameters that calls the one here
/// which takes <c>configure</c>.
/// </remarks>
public static unsafe class ProgramStart
{
    /// <summary>Runs a program in a memory that is made here and grows as far as its addresses reach.</summary>
    /// <param name="arguments">The arguments of the process, without the program's name.</param>
    /// <param name="minimum">The size of the memory that the program is linked to.</param>
    /// <param name="initialize">What puts the program's data into the memory.</param>
    /// <param name="start">The program's <c>_start</c>, which <c>crt1-command.o</c> has.</param>
    /// <returns>The program's exit code (<see cref="WasiHost.Run"/>).</returns>
    /// <remarks>
    /// The program sees no file outside of the current directory: to wasi-libc, whose current directory is always
    /// <c>/</c>, a relative path and one from the root are the same.
    /// </remarks>
    public static int Run(string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<void> start) =>
        Run(arguments, minimum, initialize, start, static host =>
        {
            string directory;
            try
            {
                directory = Environment.CurrentDirectory;
            }
            catch (IOException)
            {
                // The process's directory was removed: the program has no files
                return;
            }

            host.Preopen("/", directory);
        });

    /// <inheritdoc cref="Run(string[], long, delegate*{LinearMemory, void}, delegate*{void})"/>
    /// <param name="configure">
    /// What makes the host another than the process, before the program starts, and opens its directories
    /// (<see cref="WasiHost.Preopen"/>): it has none otherwise.
    /// </param>
    public static int Run(
        string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<void> start, Action<WasiHost> configure) => HostProcess.Run(() =>
    {
        using var memory = LinearMemory.Allocate(minimum);
        memory.Maximum = memory.Capacity;
        initialize(memory);
        using var host = new WasiHost(memory);
        host.Arguments.Add(HostProcess.ProgramName());
        host.Arguments.AddRange(HostProcess.ArgumentsOf(arguments));
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            host.EnvironmentVariables[(string)variable.Key] = (string?)variable.Value ?? "";
        }

        host.EndsWithItsPipe = true;
        configure(host);
        return host.Run(() => start());
    });
}
