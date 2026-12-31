using Rilica.Runtime;

namespace Rilica.LinuxSyscalls;

/// <summary>
/// Runs a program as the process that it is in: <c>rilica compile --executable</c> has the <c>Main</c> of the assembly
/// call this. The program has the arguments, the environment variables, the standard streams, the network, the current
/// directory and the files of the process (<see cref="LinuxSyscallHost.FileSystemRoot"/>), and the process ends with its
/// exit code.
/// </summary>
/// <remarks>
/// A program that is to have another host has a type of its own in the place of this one (<c>rilica compile --main
/// TYPE,ASSEMBLY</c>), with a method <c>Run</c> of the same parameters that calls the one here which takes
/// <c>configure</c>.
/// </remarks>
public static unsafe class ProgramStart
{
    /// <summary>Runs a program whose pointers are addresses of the host.</summary>
    /// <param name="arguments">The arguments of the process, without the program's name.</param>
    /// <param name="start">The program's <c>_start_c</c>, which <c>crt1.o</c> has.</param>
    /// <returns>The program's exit code (<see cref="LinuxSyscallHost.Run"/>).</returns>
    public static int Run(string[] arguments, delegate*<void*, void> start) => Run(arguments, start, static _ => { });

    /// <inheritdoc cref="Run(string[], delegate*{void*, void})"/>
    /// <param name="configure">What makes the host another than the process, before the program starts.</param>
    public static int Run(string[] arguments, delegate*<void*, void> start, Action<LinuxSyscallHost> configure) => HostProcess.Run(() =>
    {
        using var host = new LinuxSyscallHost();
        return Run(host, arguments, configure, block => start((void*)block));
    });

    /// <summary>
    /// Runs a program that an application can run as well (<see cref="HostedProgram"/>; <c>rilica compile --executable</c> with
    /// <c>--hosted</c>), and whose data is an object therefore.
    /// </summary>
    /// <param name="arguments">The arguments of the process, without the program's name.</param>
    /// <param name="create">What makes the program's data.</param>
    /// <returns>The program's exit code (<see cref="LinuxSyscallHost.Run"/>).</returns>
    public static int Run(string[] arguments, delegate*<ProgramInstance> create) => HostProcess.Run(() =>
    {
        using var host = new LinuxSyscallHost();
        return Run(host, arguments, static _ => { }, host.CreateInstance(create).Run);
    });

    /// <summary>Runs a program with a memory of its own, which is made here and grows as far as its addresses reach.</summary>
    /// <param name="arguments">The arguments of the process, without the program's name.</param>
    /// <param name="minimum">The size of the memory that the program is linked to.</param>
    /// <param name="initialize">What puts the program's data into the memory.</param>
    /// <param name="start">The program's <c>_start_c</c>, which <c>crt1.o</c> has.</param>
    /// <returns>The program's exit code (<see cref="LinuxSyscallHost.Run"/>).</returns>
    public static int Run(string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<long, void> start) =>
        Run(arguments, minimum, initialize, start, static _ => { });

    /// <inheritdoc cref="Run(string[], long, delegate*{LinearMemory, void}, delegate*{long, void})"/>
    /// <param name="configure">What makes the host another than the process, before the program starts.</param>
    public static int Run(
        string[] arguments, long minimum, delegate*<LinearMemory, void> initialize, delegate*<long, void> start, Action<LinuxSyscallHost> configure) => HostProcess.Run(() =>
    {
        using var memory = LinearMemory.Allocate(minimum);
        memory.Maximum = memory.Capacity;
        initialize(memory);
        using var host = new LinuxSyscallHost(memory);
        return Run(host, arguments, configure, block => start(block));
    });

    private static int Run(LinuxSyscallHost host, string[] arguments, Action<LinuxSyscallHost> configure, Action<long> start)
    {
        host.Arguments.Add(HostProcess.ProgramName());
        host.Arguments.AddRange(HostProcess.ArgumentsOf(arguments));
        host.TakeSurroundings();
        host.IsTheProcess = true;
        host.TakeSignalsOfTheProcess();
        configure(host);
        return host.Run(start);
    }
}
